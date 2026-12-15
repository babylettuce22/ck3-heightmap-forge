namespace NoiseTool.Core.Tectonics
{
    /// <summary>The settings a plate simulation runs on. Equal settings and seed give an equal run.</summary>
    public sealed record PlateSimSettings
    {
        /// <summary>Grid width in cells; the grid is twice as wide as it is tall and wraps both ways.</summary>
        public int Width { get; init; } = 512;
        public int Plates { get; init; } = 10;
        public int Steps { get; init; } = 420;
        /// <summary>Share of the grid that starts as continent. Collisions consume some of it.</summary>
        public float Continents { get; init; } = 0.6f;
        /// <summary>Plate speed multiplier: 1 moves plates a quarter to a half a cell per step.</summary>
        public float Speed { get; init; } = 1f;
        /// <summary>How many times the plate carrying the most continent is split in a run.</summary>
        public int Rifts { get; init; } = 3;
        /// <summary>Frequency of the starting cratons: low gives a few great ones, high many small.</summary>
        public float CratonFrequency { get; init; } = 2.2f;
        /// <summary>A starting arrangement for the cratons (see <see cref="CratonLayout"/>).</summary>
        public CratonLayout Layout { get; init; } = CratonLayout.Free;
        /// <summary>Contact, in cell-steps per root of continental area, before two plates weld.</summary>
        public float SutureAfter { get; init; } = 70f;
        public int Seed { get; init; }
        /// <summary>
        /// A hand-made start (<see cref="PlateStart.Encode"/>), or null to scatter the plates from
        /// the seed. With one, <see cref="Plates"/> is ignored (the start has its own) and the land
        /// painted in it is added to the seed's cratons.
        /// </summary>
        public string? Start { get; init; }

        public int Height => Width / 2;
    }

    /// <summary>How the first continents are laid out before the plates move them.</summary>
    public enum CratonLayout { Free, OneMass, TwoMasses, Many }

    /// <summary>The state of a run at one step: enough to draw it, cheap enough to keep many.</summary>
    public sealed record PlateFrame(int Step, int W, int H, byte[] Owner, float[] Crust, float[] Oro,
        IReadOnlyList<(float Vx, float Vy)> Velocities, int EventCount);

    /// <summary>Something that happened in a run, for the window's log.</summary>
    public sealed record PlateEvent(int Step, string Text);

    /// <summary>
    /// A plate-tectonics simulation on a wrapping grid, in the spirit of PlaTec (Viitanen 2012):
    /// rigid plates carry crust across the world, and the crust they bring together decides the relief.
    ///
    /// Crust is one number per cell: above 0 it is continental (its value is thickness, which becomes
    /// elevation), below 0 oceanic (depth, deepening with age). Each step every plate moves by its
    /// velocity, a cell at a time, and where two plates land on the same cell:
    ///
    ///   continent meets continent   one plate of the pair rides over the other and the slice it
    ///                               rides over is stacked onto its crust; the plates drag on each
    ///                               other, and a long collision welds them into one (a suture)
    ///   ocean meets continent       the ocean dives under; magma rises a little way inside the
    ///                               continent and builds a volcanic range there (Andes)
    ///   ocean meets ocean           the denser floor dives; volcanoes rise on the other side and,
    ///                               fed for long enough, break the surface as island arcs that grow
    ///                               into new land (Japan)
    ///
    /// Which plate of a pair rides over the other is decided per pair, never per cell: decided per
    /// cell, two plates interleave and shred into each other along the whole front.
    ///
    /// Cells left empty behind diverging plates become new, shallow sea floor that deepens as it
    /// ages, owned by the plate that moved off them. A few times a run the plate holding the most
    /// continent is rifted in two, so a supercontinent breaks up again. Thick crust spreads and wears
    /// every step and the orogeny record fades, so ranges that stopped growing end up lower than
    /// young ones.
    ///
    /// Deterministic for a seed and settings; the grid size is part of the settings (speeds and
    /// widths are in cells), so a different size is a different world.
    /// </summary>
    public sealed class PlateSim
    {
        public readonly int W, H;
        public readonly PlateSimSettings Settings;
        public readonly int[] Owner;
        public readonly float[] Crust;
        public readonly float[] Age;
        /// <summary>Recent orogeny, fading fast: young ranges are sharp, old ones worn.</summary>
        public readonly float[] Young;
        /// <summary>Collision and arc events, carried with the plate and fading slowly: where ranges are.</summary>
        public readonly float[] Oro;
        public readonly List<Plate> Plates = new();
        public readonly List<PlateEvent> Events = new();
        public int StepsRun { get; private set; }

        public sealed class Plate
        {
            public float Vx, Vy, Ox, Oy;
            public int Area, Continent;
            public bool Merged;
        }

        public const float ContinentInit = 0.18f, OceanRidge = -0.12f, OceanOld = -0.45f;

        private readonly Random _rng;
        private readonly Dictionary<(int, int), int> _contact = new();
        private readonly HashSet<(int, int)> _collided = new();
        private bool _arcIslands;
        private int _continentAtStart;

        /// <summary>
        /// The share of its starting continent a run is held near (arcs and shelves make up what
        /// collisions use). The window's Land dial starts a run with 1.43 times the land asked
        /// for, so this lands it close to the asked share.
        /// </summary>
        public const float KeepShare = 0.7f;

        /// <summary>A hash of a cell and a step for this run's seed, uniform over uint.</summary>
        private uint Hash(int cell, int step)
        {
            unchecked
            {
                uint h = (uint)cell * 0x9E3779B1u ^ (uint)step * 0x85EBCA77u ^ (uint)Settings.Seed * 0xC2B2AE3Du;
                h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12; h *= 0x297A2D39u; h ^= h >> 15;
                return h;
            }
        }

        public PlateSim(PlateSimSettings settings)
        {
            Settings = settings;
            W = Math.Max(16, settings.Width & ~1); H = W / 2;
            int n = W * H;
            Owner = new int[n]; Crust = new float[n]; Age = new float[n]; Young = new float[n]; Oro = new float[n];
            _rng = new Random(settings.Seed);
            Init();
        }

        private int Wrap(int x, int y)
        {
            x %= W; if (x < 0) x += W;
            y %= H; if (y < 0) y += H;
            return y * W + x;
        }

        /// <summary>The land cells (of 24) around a sea cell that touches a straight coast.</summary>
        private const int StraightCoast = 10;

        /// <summary>How many of the 24 cells within two of this one are land.</summary>
        private int LandNear(float[] crust, int x, int y)
        {
            int land = 0;
            for (int dy = -2; dy <= 2; dy++)
                for (int dx = -2; dx <= 2; dx++)
                    if ((dx != 0 || dy != 0) && crust[Wrap(x + dx, y + dy)] > 0) land++;
            return land;
        }

        private void Init()
        {
            var s = Settings;
            int n = W * H;
            var noise = new SimplexNoise(s.Seed + 1);
            var warp = new SimplexNoise(s.Seed + 2);

            var start = PlateStart.Decode(s.Start);

            // Cratons: thresholded periodic noise, biased by the layout asked for and by any land
            // painted in a hand-made start.
            float cx1 = (float)_rng.NextDouble(), cy1 = 0.3f + 0.4f * (float)_rng.NextDouble();
            var field = new float[n];
            Parallel.For(0, H, y =>
            {
                for (int x = 0; x < W; x++)
                {
                    float u = x / (float)W, v = y / (float)H;
                    float f = Periodic(noise, u, v, s.CratonFrequency, 4);
                    f += s.Layout switch
                    {
                        CratonLayout.OneMass => 0.55f * Blob(u, v, cx1, cy1, 0.30f),
                        CratonLayout.TwoMasses => 0.5f * MathF.Max(Blob(u, v, cx1, cy1, 0.2f), Blob(u, v, cx1 + 0.5f, 1f - cy1, 0.2f)),
                        _ => 0f,
                    };
                    if (start is not null) f += PlateStart.PaintStrength * start.PaintAt(u, v);
                    field[y * W + x] = f;
                }
            });
            var sorted = (float[])field.Clone();
            Array.Sort(sorted);
            float cut = sorted[(int)((1 - Math.Clamp(s.Continents, 0.02f, 0.95f)) * (n - 1))];
            for (int i = 0; i < n; i++)
            {
                if (field[i] > cut)
                {
                    Crust[i] = ContinentInit + 0.25f * (field[i] - cut);
                }
                else
                {
                    Age[i] = (float)_rng.NextDouble() * 400f;
                    Crust[i] = OceanDepth(Age[i]);
                }
            }

            // Plates: warped, weighted Voronoi on the torus. Seeds from the hand-made start when there
            // is one (several seeds of one group make one plate), otherwise scattered from the seed.
            var seeds = new List<(float X, float Y, float Wt, int Plate)>();
            if (start is not null)
            {
                var groups = start.Groups.ToList();
                foreach (int g in groups)
                {
                    var root = start.Seeds.First(p => p.Group == g);
                    float vx = root.Held ? 0f : root.Vx * s.Speed, vy = root.Held ? 0f : root.Vy * s.Speed;
                    Plates.Add(new Plate { Vx = vx, Vy = vy });
                }
                foreach (var p in start.Seeds)
                    seeds.Add((Wrap01(p.X), Wrap01(p.Y), p.Weight, groups.IndexOf(p.Group)));
            }
            else
            {
                for (int k = 0; k < Math.Max(2, s.Plates); k++)
                {
                    seeds.Add(((float)_rng.NextDouble(), (float)_rng.NextDouble(), 0.08f * (float)_rng.NextDouble(), k));
                    float ang = (float)(_rng.NextDouble() * Math.PI * 2), sp = (0.25f + 0.35f * (float)_rng.NextDouble()) * s.Speed;
                    Plates.Add(new Plate { Vx = MathF.Cos(ang) * sp, Vy = MathF.Sin(ang) * sp });
                }
            }
            // The start as it was, for a window to arrange: speeds back in base units.
            float speed = MathF.Max(s.Speed, 1e-4f);
            StartUsed = new PlateStart();
            if (start is not null) Array.Copy(start.Land, StartUsed.Land, start.Land.Length);
            var startGroups = start?.Groups.ToList();
            foreach (var sd in seeds)
            {
                var pl = Plates[sd.Plate];
                bool held = start is not null && start.Seeds.Any(p => p.Held && startGroups!.IndexOf(p.Group) == sd.Plate);
                // A held plate keeps its heading for when it is let go again.
                var root = start?.Seeds.FirstOrDefault(p => startGroups!.IndexOf(p.Group) == sd.Plate);
                float vx = held && root is not null ? root.Vx : pl.Vx / speed, vy = held && root is not null ? root.Vy : pl.Vy / speed;
                StartUsed.Seeds.Add(new PlateSeed(sd.X, sd.Y, sd.Wt, vx, vy, sd.Plate, held));
            }
            Parallel.For(0, H, y =>
            {
                for (int x = 0; x < W; x++)
                {
                    float u = x / (float)W, v = y / (float)H;
                    float wu = u + 0.07f * Periodic(warp, u, v, 4f, 3);
                    float wv = v + 0.07f * Periodic(warp, u + 0.37f, v + 0.61f, 4f, 3);
                    int best = 0; float bd = float.MaxValue;
                    for (int k = 0; k < seeds.Count; k++)
                    {
                        float dx = MathF.Abs(wu - seeds[k].X); dx = MathF.Min(dx, 1 - dx);
                        float dy = MathF.Abs(wv - seeds[k].Y); dy = MathF.Min(dy, 1 - dy);
                        float d = MathF.Sqrt(dx * dx * 4 + dy * dy) - seeds[k].Wt;   // x spans twice the distance
                        if (d < bd) { bd = d; best = k; }
                    }
                    Owner[y * W + x] = seeds[best].Plate;
                }
            });
            Count();
            _continentAtStart = Plates.Sum(p => p.Continent);
            Events.Add(new PlateEvent(0, start is not null
                ? $"{Plates.Count} plates set out as arranged, carrying the first continents"
                : $"{Plates.Count} plates set out, carrying the first continents"));
        }

        /// <summary>
        /// The start this run began from, scattered or hand-made, in <see cref="PlateStart"/>'s
        /// terms: what a window opens for arranging. Group numbers are plate indices.
        /// </summary>
        public PlateStart StartUsed { get; private set; } = new();

        private static float Wrap01(float v) => ((v % 1f) + 1f) % 1f;

        /// <summary>A soft round bump on the torus, 1 at its centre.</summary>
        private static float Blob(float u, float v, float cu, float cv, float r)
        {
            float du = MathF.Abs(u - (cu % 1f)); du = MathF.Min(du, 1 - du) * 2f;
            float dv = MathF.Abs(v - cv); dv = MathF.Min(dv, 1 - dv);
            float d = MathF.Sqrt(du * du + dv * dv) / r;
            return d >= 1f ? 0f : (1f - d * d) * (1f - d * d);
        }

        /// <summary>Noise that tiles across both edges: four samples cross-faded.</summary>
        public static float Periodic(SimplexNoise noise, float u, float v, float freq, int octaves)
        {
            float fx = freq * 2f, fy = freq;   // grid is 2:1
            float a = noise.Fbm(u * fx, v * fy, octaves, 2.05f, 0.5f);
            float b = noise.Fbm((u - 1) * fx, v * fy, octaves, 2.05f, 0.5f);
            float c = noise.Fbm(u * fx, (v - 1) * fy, octaves, 2.05f, 0.5f);
            float d = noise.Fbm((u - 1) * fx, (v - 1) * fy, octaves, 2.05f, 0.5f);
            float ab = a * (1 - u) + b * u;
            float cd = c * (1 - u) + d * u;
            return ab * (1 - v) + cd * v;
        }

        public static float OceanDepth(float age) =>
            OceanRidge + (OceanOld - OceanRidge) * MathF.Sqrt(MathF.Min(age, 400f) / 400f);

        private void Count()
        {
            foreach (var p in Plates) { p.Area = 0; p.Continent = 0; }
            for (int i = 0; i < Owner.Length; i++) { var p = Plates[Owner[i]]; p.Area++; if (Crust[i] > 0) p.Continent++; }
        }

        /// <summary>
        /// Which of two plates rides over the other, fixed for the pair: the one carrying more
        /// continent (it is more buoyant overall), then the lower index.
        /// </summary>
        private bool Overrides(int a, int b)
        {
            var pa = Plates[a]; var pb = Plates[b];
            if (pa.Continent != pb.Continent) return pa.Continent > pb.Continent;
            return a < b;
        }

        /// <summary>A snapshot of the run as it stands.</summary>
        public PlateFrame Snapshot() =>
            new(StepsRun, W, H, Owner.Select(o => (byte)Math.Min(o, 255)).ToArray(), (float[])Crust.Clone(), (float[])Oro.Clone(),
                Plates.Select(p => (p.Vx, p.Vy)).ToList(), Events.Count);

        /// <summary>The first step a continent rifts at, when it rifts at all.</summary>
        public const int FirstRift = 110;

        /// <summary>
        /// Whether the plate with most continent rifts at this step. On fixed steps, never on
        /// fractions of the run's length, so a run that goes on longer has the same history up to
        /// where a shorter one stopped: rifts keep coming every <c>380 / Rifts</c> steps for as
        /// long as the run lasts.
        /// </summary>
        public bool RiftsAt(int step)
        {
            if (Settings.Rifts <= 0 || step < FirstRift) return false;
            int every = Math.Max(40, 380 / Settings.Rifts);
            return (step - FirstRift) % every == 0;
        }

        /// <summary>Runs to <see cref="PlateSimSettings.Steps"/>, throwing if cancelled.</summary>
        public void Run(CancellationToken token = default, Action<PlateFrame>? onFrame = null, int frameEvery = 10)
        {
            Advance(Settings.Steps, token, onFrame, frameEvery);
            token.ThrowIfCancellationRequested();
        }

        // Per-step buffers, kept between calls to Advance.
        private int[]? _newOwner;
        private float[]? _newCrust, _newAge, _newYoung, _newOro, _newArc;
        private readonly Dictionary<(int, int), int> _collide = new();

        /// <summary>
        /// Runs on from where the run stands to step <paramref name="toStep"/>, handing
        /// <paramref name="onFrame"/> a snapshot every <paramref name="frameEvery"/> steps and one
        /// at the end. Stops quietly at a step boundary when <paramref name="stop"/> is cancelled,
        /// so a watched run can be paused and taken up again. A run advanced in pieces is
        /// identical, bit for bit, to one run straight to the same step: nothing here depends on
        /// how the steps are split.
        /// </summary>
        public void Advance(int toStep, CancellationToken stop = default, Action<PlateFrame>? onFrame = null, int frameEvery = 10)
        {
            int n = W * H;
            var newOwner = _newOwner ??= new int[n];
            var newCrust = _newCrust ??= new float[n];
            var newAge = _newAge ??= new float[n];
            var newYoung = _newYoung ??= new float[n];
            var newOro = _newOro ??= new float[n];
            var newArc = _newArc ??= new float[n];
            var collide = _collide;

            for (int step = StepsRun; step < toStep; step++)
            {
                if (stop.IsCancellationRequested) break;
                if (RiftsAt(step)) Rift(step);
                if (onFrame is not null && frameEvery > 0 && step % frameEvery == 0) onFrame(Snapshot());

                // Integer shift for each plate this step.
                var sx = new int[Plates.Count]; var sy = new int[Plates.Count];
                for (int k = 0; k < Plates.Count; k++)
                {
                    var p = Plates[k];
                    p.Ox += p.Vx; p.Oy += p.Vy;
                    sx[k] = (int)MathF.Truncate(p.Ox); sy[k] = (int)MathF.Truncate(p.Oy);
                    p.Ox -= sx[k]; p.Oy -= sy[k];
                }

                Array.Fill(newOwner, -1);
                Array.Clear(newArc);
                collide.Clear();

                for (int i = 0; i < n; i++)
                {
                    int k = Owner[i];
                    int x = i % W, y = i / W;
                    int t = Wrap(x + sx[k], y + sy[k]);
                    float c = Crust[i];

                    if (newOwner[t] < 0)
                    {
                        newOwner[t] = k; newCrust[t] = c; newAge[t] = Age[i]; newYoung[t] = Young[i]; newOro[t] = Oro[i];
                        continue;
                    }

                    int k2 = newOwner[t];
                    float c2 = newCrust[t];
                    bool cont = c > 0, cont2 = c2 > 0;

                    if (cont && cont2)
                    {
                        bool keepIncoming = Overrides(k, k2);
                        float over = keepIncoming ? c : c2, under = keepIncoming ? c2 : c;
                        newCrust[t] = over + 0.6f * under;
                        newYoung[t] = MathF.Max(Young[i], newYoung[t]) + 1f;
                        newOro[t] = MathF.Max(Oro[i], newOro[t]) + 1f;
                        if (keepIncoming) { newOwner[t] = k; newAge[t] = Age[i]; }
                        var key = k < k2 ? (k, k2) : (k2, k);
                        collide[key] = collide.GetValueOrDefault(key) + 1;
                    }
                    else
                    {
                        bool incomingSinks = cont == cont2 ? !Overrides(k, k2) : !cont;
                        int sinker = incomingSinks ? k : k2, rider = incomingSinks ? k2 : k;
                        if (!incomingSinks)
                        {
                            newOwner[t] = k; newCrust[t] = c; newAge[t] = Age[i]; newYoung[t] = Young[i]; newOro[t] = Oro[i];
                        }
                        // Volcanoes rise where the slab reaches depth: a little way into the rider, in
                        // the direction the slab moves relative to it.
                        float rx = Plates[sinker].Vx - Plates[rider].Vx, ry = Plates[sinker].Vy - Plates[rider].Vy;
                        float rl = MathF.Sqrt(rx * rx + ry * ry) + 1e-6f;
                        float dist = 4f + 3f * (float)_rng.NextDouble();
                        int a = Wrap(t % W + (int)MathF.Round(rx / rl * dist), t / W + (int)MathF.Round(ry / rl * dist));
                        newArc[a] += 1f;
                    }
                }

                // Gaps behind diverging plates: new sea floor, owned by the plate that moved off.
                for (int pass = 0; pass < 64; pass++)
                {
                    bool any = false;
                    for (int i = 0; i < n; i++)
                    {
                        if (newOwner[i] >= 0) continue;
                        int x = i % W, y = i / W;
                        int a1 = Wrap(x + 1, y), a2 = Wrap(x - 1, y), a3 = Wrap(x, y + 1), a4 = Wrap(x, y - 1);
                        int o = -1, was = Owner[i];
                        if (newOwner[a1] == was || newOwner[a2] == was || newOwner[a3] == was || newOwner[a4] == was) o = was;
                        else if (newOwner[a1] >= 0) o = newOwner[a1];
                        else if (newOwner[a2] >= 0) o = newOwner[a2];
                        else if (newOwner[a3] >= 0) o = newOwner[a3];
                        else if (newOwner[a4] >= 0) o = newOwner[a4];
                        if (o < 0) { any = true; continue; }
                        newOwner[i] = -2 - o;   // tentative, so a hole does not fill from a cell filled this pass
                    }
                    for (int i = 0; i < n; i++)
                        if (newOwner[i] <= -2)
                        {
                            newOwner[i] = -2 - newOwner[i];
                            newAge[i] = 0; newCrust[i] = OceanRidge; newYoung[i] = 0; newOro[i] = 0;
                        }
                    if (!any) break;
                }

                // Arcs build crust; a few cells breaking the surface is worth a line in the log.
                // Collisions use continent up as they stack it into ranges, and on Earth arcs are
                // where new continent grows to make up for it: the further the world has fallen
                // below its starting continent, the faster arcs build, so a long run keeps its land
                // and grows it at the subduction margins. The count is the last step's, so a run
                // taken up again reads the same one.
                int continentNow = 0;
                foreach (var p in Plates) continentNow += p.Continent;
                float keep = KeepShare * _continentAtStart;
                float deficit = keep <= 0 ? 0f : Math.Clamp((keep - continentNow) / keep, 0f, 1f);
                float arcGain = 0.012f * (1f + 10f * deficit);
                int breached = 0;
                for (int i = 0; i < n; i++)
                {
                    if (newArc[i] <= 0) continue;
                    bool wasSea = newCrust[i] <= 0;
                    newCrust[i] += arcGain * newArc[i];
                    newYoung[i] += 0.5f * newArc[i];
                    newOro[i] += 0.7f * newArc[i];
                    if (wasSea && newCrust[i] > 0) breached++;
                }
                if (!_arcIslands && breached > 6)
                {
                    _arcIslands = true;
                    Events.Add(new PlateEvent(step, "Volcanic islands break the surface along a subduction zone"));
                }

                // Shelves: sediment shed off the land builds the coasts out. Only while the world is
                // short of continent, and only on shallow floor touching it, so land stays near its
                // starting share however long the run goes, and grows as coastal plain rather than
                // anywhere out at sea. Chosen by a hash of cell, step and seed, never the random
                // stream, so it cannot shift anything else.
                //
                // Bays and gaps fill before headlands grow: a cell needs as much land around it as a
                // straight coast has. Growing from any touching cell made lace, and as collisions
                // used the solid continents up, an old world became all lace and crumbs.
                //
                // Land standing nearly alone sinks again, however thick: volcanoes a trench has
                // moved away from cool and subside, and would otherwise dot the sea for ever. An arc
                // still being fed builds faster than this takes away.
                if (deficit > 0f)
                {
                    float chance = Math.Min(0.5f, 3f * deficit);
                    uint threshold = (uint)(chance * uint.MaxValue);
                    for (int i = 0; i < n; i++)
                    {
                        float c = newCrust[i];
                        if (c > 0f || c < -0.25f) continue;
                        int x = i % W, y = i / W;
                        if (newCrust[Wrap(x + 1, y)] <= 0 && newCrust[Wrap(x - 1, y)] <= 0
                            && newCrust[Wrap(x, y + 1)] <= 0 && newCrust[Wrap(x, y - 1)] <= 0) continue;
                        if (Hash(i, step) < threshold && LandNear(newCrust, x, y) >= StraightCoast) newCrust[i] = 0.04f;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        if (newCrust[i] <= 0f) continue;
                        int x = i % W, y = i / W;
                        if (newCrust[Wrap(x + 1, y)] > 0 && newCrust[Wrap(x - 1, y)] > 0
                            && newCrust[Wrap(x, y + 1)] > 0 && newCrust[Wrap(x, y - 1)] > 0) continue;
                        if (LandNear(newCrust, x, y) >= StraightCoast) continue;
                        newCrust[i] -= 0.008f;
                        if (newCrust[i] > 0f) continue;
                        newAge[i] = 40f; newCrust[i] = OceanDepth(40f); newYoung[i] = 0; newOro[i] = 0;
                    }
                }

                // Count from newOwner (Owner is still the last step's).
                foreach (var p in Plates) { p.Area = 0; p.Continent = 0; }
                for (int i = 0; i < n; i++) { var p = Plates[newOwner[i]]; p.Area++; if (newCrust[i] > 0) p.Continent++; }

                // Plates in collision drag towards a common motion; a long collision welds them.
                int merge = -1, into = -1;
                foreach (var ((a, b), count) in collide.OrderBy(kv => kv.Key))
                {
                    var pa = Plates[a]; var pb = Plates[b];
                    if (_collided.Add((a, b)))
                        Events.Add(new PlateEvent(step, "Two continents collide; a range starts rising along the seam"));
                    float fa = MathF.Min(0.25f, 0.6f * count / MathF.Sqrt(MathF.Max(pa.Area, 1)));
                    float fb = MathF.Min(0.25f, 0.6f * count / MathF.Sqrt(MathF.Max(pb.Area, 1)));
                    float mvx = (pa.Vx * pa.Area + pb.Vx * pb.Area) / MathF.Max(pa.Area + pb.Area, 1);
                    float mvy = (pa.Vy * pa.Area + pb.Vy * pb.Area) / MathF.Max(pa.Area + pb.Area, 1);
                    pa.Vx += (mvx - pa.Vx) * fa * 0.3f; pa.Vy += (mvy - pa.Vy) * fa * 0.3f;
                    pb.Vx += (mvx - pb.Vx) * fb * 0.3f; pb.Vy += (mvy - pb.Vy) * fb * 0.3f;

                    var pair = (a, b);
                    _contact[pair] = _contact.GetValueOrDefault(pair) + count;
                    float need = Settings.SutureAfter * MathF.Sqrt(MathF.Max(1, Math.Min(pa.Continent, pb.Continent)));
                    if (merge < 0 && _contact[pair] > need)
                    {
                        bool keepA = Overrides(a, b);
                        into = keepA ? a : b; merge = keepA ? b : a;
                    }
                }
                if (merge >= 0)
                {
                    var pi = Plates[into]; var pm = Plates[merge];
                    float total = MathF.Max(pi.Area + pm.Area, 1);
                    pi.Vx = (pi.Vx * pi.Area + pm.Vx * pm.Area) / total;
                    pi.Vy = (pi.Vy * pi.Area + pm.Vy * pm.Area) / total;
                    for (int i = 0; i < n; i++) if (newOwner[i] == merge) newOwner[i] = into;
                    pm.Vx = pm.Vy = 0; pm.Merged = true;
                    foreach (var keyPair in _contact.Keys.Where(kp => kp.Item1 == merge || kp.Item2 == merge).ToList())
                        _contact.Remove(keyPair);
                    Events.Add(new PlateEvent(step, "Two continents weld into one plate; the range between them stops growing and starts to wear"));
                }

                // Lone cells of one plate inside another (left by arcs and fills) join their surroundings.
                for (int i = 0; i < n; i++)
                {
                    int x = i % W, y = i / W, o = newOwner[i];
                    int a1 = newOwner[Wrap(x + 1, y)], a2 = newOwner[Wrap(x - 1, y)], a3 = newOwner[Wrap(x, y + 1)], a4 = newOwner[Wrap(x, y - 1)];
                    if (a1 != o && a2 != o && a3 != o && a4 != o)
                        newOwner[i] = a1 == a2 || a1 == a3 || a1 == a4 ? a1 : a2 == a3 || a2 == a4 ? a2 : a3;
                }

                Array.Copy(newOwner, Owner, n);
                Array.Copy(newCrust, Crust, n);
                Array.Copy(newAge, Age, n);
                Array.Copy(newYoung, Young, n);
                Array.Copy(newOro, Oro, n);

                // Ageing sea floor (by the increment, so arc building it carries stays), fading
                // records, wear on thick crust.
                for (int i = 0; i < n; i++)
                {
                    if (Crust[i] <= 0) { Age[i] += 1f; Crust[i] += OceanDepth(Age[i]) - OceanDepth(Age[i] - 1f); }
                    Young[i] *= 0.985f;
                    Oro[i] *= 0.9985f;
                }
                Relax(0.22f);
                StepsRun = step + 1;
            }
            // No recount here: the counts the next step reads are the ones this step left, so a
            // run taken up again makes the same calls as one that never stopped.
            onFrame?.Invoke(Snapshot());
        }

        /// <summary>What a plate boundary is doing, as <see cref="Forecast"/> reads it.</summary>
        public const byte BoundaryNone = 0, BoundaryCollision = 1, BoundarySubduction = 2, BoundaryArc = 3,
                          BoundaryRift = 4, BoundarySlide = 5;

        /// <summary>
        /// Every boundary cell's kind under the plates' present motion (0 off boundaries): whether
        /// the plates either side close or open across it, and whether continent or ocean meets
        /// there. The same reading the run makes as it goes, so a start can be judged before it
        /// is run. Reads only; safe between Advance calls.
        /// </summary>
        public byte[] Forecast()
        {
            int n = W * H;
            // Each plate's centre (circular mean on the torus): the direction across a boundary.
            var sx = new double[Plates.Count]; var cx = new double[Plates.Count];
            var sy = new double[Plates.Count]; var cy = new double[Plates.Count];
            for (int i = 0; i < n; i++)
            {
                int o = Owner[i];
                double ax = 2 * Math.PI * (i % W) / W, ay = 2 * Math.PI * (i / W) / H;
                sx[o] += Math.Sin(ax); cx[o] += Math.Cos(ax); sy[o] += Math.Sin(ay); cy[o] += Math.Cos(ay);
            }
            var centre = new (float X, float Y)[Plates.Count];
            for (int k = 0; k < Plates.Count; k++)
                centre[k] = ((float)((Math.Atan2(sx[k], cx[k]) / (2 * Math.PI) + 1) % 1 * W),
                             (float)((Math.Atan2(sy[k], cy[k]) / (2 * Math.PI) + 1) % 1 * H));

            var kind = new byte[n];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int i = y * W + x, a = Owner[i];
                    int j = Owner[Wrap(x + 1, y)] != a ? Wrap(x + 1, y) : Owner[Wrap(x, y + 1)] != a ? Wrap(x, y + 1) : -1;
                    if (j < 0) continue;
                    int b = Owner[j];
                    float nx = centre[b].X - centre[a].X, ny = centre[b].Y - centre[a].Y;
                    if (nx > W / 2) nx -= W; if (nx < -W / 2) nx += W;
                    if (ny > H / 2) ny -= H; if (ny < -H / 2) ny += H;
                    float l = MathF.Sqrt(nx * nx + ny * ny) + 1e-6f;
                    nx /= l; ny /= l;
                    float c = (Plates[a].Vx - Plates[b].Vx) * nx + (Plates[a].Vy - Plates[b].Vy) * ny;
                    bool la = Crust[i] > 0, lb = Crust[j] > 0;
                    kind[i] = c > 0.1f ? (la && lb ? BoundaryCollision : la || lb ? BoundarySubduction : BoundaryArc)
                            : c < -0.1f ? BoundaryRift : BoundarySlide;
                }
            return kind;
        }

        /// <summary>How many plates hold any ground now. Reads only; safe between Advance calls.</summary>
        public int PlatesToday()
        {
            var seen = new HashSet<int>();
            foreach (int o in Owner) seen.Add(o);
            return seen.Count;
        }

        /// <summary>
        /// Thick continental crust spreads and wears: excess thickness diffuses to its continental
        /// neighbours and a sliver of it is lost each step. Ocean floor is left alone.
        /// </summary>
        private void Relax(float rate)
        {
            int n = W * H;
            var d = new float[n];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int i = y * W + x;
                    float c = Crust[i];
                    if (c <= 0.3f) continue;
                    for (int k = 0; k < 4; k++)
                    {
                        int j = k switch { 0 => Wrap(x + 1, y), 1 => Wrap(x - 1, y), 2 => Wrap(x, y + 1), _ => Wrap(x, y - 1) };
                        if (Crust[j] <= 0) continue;
                        float flow = (c - Crust[j]) * rate * 0.25f;
                        if (flow > 0) { d[i] -= flow; d[j] += flow; }
                    }
                    d[i] -= (c - 0.3f) * 0.0006f;
                }
            for (int i = 0; i < n; i++) Crust[i] += d[i];
        }

        /// <summary>Splits the plate holding the most continent along a wavy line through its middle.</summary>
        private void Rift(int step)
        {
            int n = W * H;
            Count();
            int target = 0;
            for (int k = 1; k < Plates.Count; k++) if (Plates[k].Continent > Plates[target].Continent) target = k;
            if (Plates[target].Continent == 0 || Plates.Count >= 255) return;

            // Circular mean of the plate's continental cells.
            double cxs = 0, cxc = 0, cys = 0, cyc = 0;
            for (int i = 0; i < n; i++)
            {
                if (Owner[i] != target || Crust[i] <= 0) continue;
                double ax = 2 * Math.PI * (i % W) / W, ay = 2 * Math.PI * (i / W) / H;
                cxs += Math.Sin(ax); cxc += Math.Cos(ax); cys += Math.Sin(ay); cyc += Math.Cos(ay);
            }
            float cx = (float)((Math.Atan2(cxs, cxc) / (2 * Math.PI) + 1) % 1 * W);
            float cy = (float)((Math.Atan2(cys, cyc) / (2 * Math.PI) + 1) % 1 * H);

            float ang = (float)(_rng.NextDouble() * Math.PI);
            float nx = MathF.Cos(ang), ny = MathF.Sin(ang);
            float phase = (float)_rng.NextDouble() * 10f;
            var old = Plates[target];
            float push = 0.35f * Settings.Speed;
            var fresh = new Plate { Vx = old.Vx + nx * push, Vy = old.Vy + ny * push };
            old.Vx -= nx * push * 0.7f; old.Vy -= ny * push * 0.7f;
            Plates.Add(fresh);
            int freshId = Plates.Count - 1;
            for (int i = 0; i < n; i++)
            {
                if (Owner[i] != target) continue;
                float dx = i % W - cx; if (dx > W / 2) dx -= W; if (dx < -W / 2) dx += W;
                float dy = i / W - cy; if (dy > H / 2) dy -= H; if (dy < -H / 2) dy += H;
                float along = -dx * ny + dy * nx;
                float side = dx * nx + dy * ny + 6f * MathF.Sin(along * 0.07f + phase) + 3f * MathF.Sin(along * 0.19f + phase * 2);
                if (side > 0) Owner[i] = freshId;
            }
            Count();
            Events.Add(new PlateEvent(step, "The largest continent rifts apart; a new sea opens between the halves"));
        }
    }
}
