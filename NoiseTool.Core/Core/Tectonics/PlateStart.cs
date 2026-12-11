using System.Globalization;
using System.Text;

namespace NoiseTool.Core.Tectonics
{
    /// <summary>
    /// One seed of a plate in a hand-made start: where it sits (0-1 across the grid each way), its
    /// pull in the Voronoi (bigger takes more ground), its heading in base units (before
    /// <see cref="PlateSimSettings.Speed"/>; 0.25-0.6 is the range a scattered start draws from), the
    /// plate it belongs to (seeds of one plate move as one; a merged plate has several), and whether
    /// that plate is held still.
    /// </summary>
    public sealed record PlateSeed(float X, float Y, float Weight, float Vx, float Vy, int Group, bool Held);

    /// <summary>
    /// A hand-made start for a plate simulation: the plates' seeds and the land painted over the
    /// starting continents. Carried in <see cref="PlateSimSettings.Start"/> as <see cref="Encode"/>'s
    /// string, so settings with equal starts are equal and cached runs stay keyed by them.
    ///
    /// Coordinates are the map's own: a run from a hand-made start keeps the map's seams where they
    /// are (no rolling), so what was placed is where it ends up.
    /// </summary>
    public sealed class PlateStart
    {
        public const int LandW = 128, LandH = 64;

        /// <summary>How far one full stroke of paint moves the craton field.</summary>
        public const float PaintStrength = 0.35f;

        public List<PlateSeed> Seeds { get; } = new();

        /// <summary>Paint over the starting continents, -127 (sink) to 127 (raise), <see cref="LandW"/> x <see cref="LandH"/>.</summary>
        public sbyte[] Land { get; } = new sbyte[LandW * LandH];

        /// <summary>The plates, in order of their first seed: each group once.</summary>
        public IReadOnlyList<int> Groups => Seeds.Select(s => s.Group).Distinct().ToList();

        public PlateStart Clone()
        {
            var copy = new PlateStart();
            copy.Seeds.AddRange(Seeds);
            Array.Copy(Land, copy.Land, Land.Length);
            return copy;
        }

        /// <summary>The paint at a point of the grid (0-1 each way), bilinear and wrapping.</summary>
        public float PaintAt(float u, float v)
        {
            float x = u * LandW - 0.5f, y = v * LandH - 0.5f;
            int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
            float tx = x - x0, ty = y - y0;
            float S(int xx, int yy) => Land[(((yy % LandH) + LandH) % LandH) * LandW + ((xx % LandW) + LandW) % LandW] / 127f;
            return (S(x0, y0) * (1 - tx) + S(x0 + 1, y0) * tx) * (1 - ty) + (S(x0, y0 + 1) * (1 - tx) + S(x0 + 1, y0 + 1) * tx) * ty;
        }

        /// <summary>Paints a soft round stroke: positive raises land, negative sinks it.</summary>
        public void Paint(float u, float v, float radius, float amount)
        {
            int r = (int)MathF.Ceiling(radius * LandH) + 1;
            int cx = (int)(u * LandW), cy = (int)(v * LandH);
            for (int dy = -r; dy <= r; dy++)
                for (int dx = -r; dx <= r; dx++)
                {
                    float d = MathF.Sqrt(dx * dx + dy * dy) / (radius * LandH);
                    if (d >= 1f) continue;
                    int x = ((cx + dx) % LandW + LandW) % LandW, y = ((cy + dy) % LandH + LandH) % LandH;
                    int i = y * LandW + x;
                    Land[i] = (sbyte)Math.Clamp(Land[i] + amount * 127f * (1 - d * d), -127, 127);
                }
        }

        /// <summary>
        /// The text form: seeds as <c>x,y,weight,vx,vy,group,held</c> joined by ';', then '|' and
        /// the paint in base64 (omitted when nothing is painted). Rounded so it is stable.
        /// </summary>
        public string Encode()
        {
            var sb = new StringBuilder("v1|");
            var ci = CultureInfo.InvariantCulture;
            sb.Append(string.Join(";", Seeds.Select(s =>
                string.Join(",", F(s.X), F(s.Y), F(s.Weight), F(s.Vx), F(s.Vy), s.Group.ToString(ci), s.Held ? "1" : "0"))));
            if (Land.Any(b => b != 0))
                sb.Append('|').Append(Convert.ToBase64String((byte[])(Array)Land));
            return sb.ToString();
            string F(float f) => MathF.Round(f, 4).ToString("0.####", ci);
        }

        /// <summary>Reads <see cref="Encode"/>'s text; null for anything it cannot read.</summary>
        public static PlateStart? Decode(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var parts = text.Split('|');
            if (parts.Length < 2 || parts[0] != "v1") return null;
            var start = new PlateStart();
            var ci = CultureInfo.InvariantCulture;
            try
            {
                foreach (var seed in parts[1].Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var f = seed.Split(',');
                    if (f.Length < 7) return null;
                    start.Seeds.Add(new PlateSeed(float.Parse(f[0], ci), float.Parse(f[1], ci), float.Parse(f[2], ci),
                        float.Parse(f[3], ci), float.Parse(f[4], ci), int.Parse(f[5], ci), f[6] == "1"));
                }
                if (parts.Length > 2 && parts[2].Length > 0)
                {
                    var bytes = Convert.FromBase64String(parts[2]);
                    if (bytes.Length == start.Land.Length) Buffer.BlockCopy(bytes, 0, start.Land, 0, bytes.Length);
                }
            }
            catch (FormatException) { return null; }
            return start.Seeds.Count >= 2 ? start : null;
        }
    }
}
