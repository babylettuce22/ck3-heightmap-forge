namespace NoiseTool.Pipeline
{
    /// <summary>An axis-aligned pixel rectangle; empty when it has no area.</summary>
    public readonly record struct RectInt(int X, int Y, int Width, int Height)
    {
        public static readonly RectInt Empty = new(0, 0, 0, 0);
        public bool IsEmpty => Width <= 0 || Height <= 0;
        public int Right => X + Width;
        public int Bottom => Y + Height;

        public RectInt Union(RectInt other)
        {
            if (IsEmpty) return other;
            if (other.IsEmpty) return this;
            int x0 = Math.Min(X, other.X), y0 = Math.Min(Y, other.Y);
            int x1 = Math.Max(Right, other.Right), y1 = Math.Max(Bottom, other.Bottom);
            return new RectInt(x0, y0, x1 - x0, y1 - y0);
        }

        public RectInt Intersect(RectInt other)
        {
            int x0 = Math.Max(X, other.X), y0 = Math.Max(Y, other.Y);
            int x1 = Math.Min(Right, other.Right), y1 = Math.Min(Bottom, other.Bottom);
            return x1 <= x0 || y1 <= y0 ? Empty : new RectInt(x0, y0, x1 - x0, y1 - y0);
        }
    }

    /// <summary>How a dab combines with what is already in the layer.</summary>
    public enum PaintOp
    {
        /// <summary>Blend toward a target value by strength × falloff. Repeated dabs converge on it.</summary>
        Toward,

        /// <summary>Add value × falloff. Repeated dabs accumulate, like sculpting.</summary>
        Add,

        /// <summary>
        /// Keep whichever is larger, the layer or value × falloff — the brush's own profile,
        /// stamped rather than blended.
        ///
        /// <see cref="Toward"/> cannot do this. Dabs along a stroke overlap heavily, and each
        /// one drags what it covers a fraction of the way to the target, so after a few passes
        /// everything inside the radius has converged on it and the falloff the brush was
        /// carrying has been flattened out — leaving a mesa with a cliff at exactly the brush
        /// radius, and a hardness control that does nothing. Taking the maximum preserves the
        /// profile exactly, and makes a second pass over the same ground idempotent.
        /// </summary>
        Max,
    }

    /// <summary>
    /// A brush, in normalised map units so the same brush paints the same feature at every
    /// preview size and at export.
    /// </summary>
    /// <param name="Radius">Radius as a fraction of the map's height.</param>
    /// <param name="Hardness">Fraction of the radius at full strength before the edge falls off; 0 = soft, 1 = hard.</param>
    /// <param name="Strength">0..1, scales every dab.</param>
    /// <param name="Spacing">Distance between dabs along a stroke, as a fraction of the radius.</param>
    public sealed record Brush(float Radius = 0.03f, float Hardness = 0.5f, float Strength = 0.6f, float Spacing = 0.2f)
    {
        public static readonly Brush Default = new();

        /// <summary>Weight of a dab at distance <paramref name="t"/> = d / radius: 1 inside the hard core, smoothstep to 0 at the edge.</summary>
        public float Falloff(float t)
        {
            if (t >= 1f) return 0f;
            float hard = Math.Clamp(Hardness, 0f, 0.999f);
            if (t <= hard) return 1f;
            float u = (t - hard) / (1f - hard);
            return 1f - u * u * (3f - 2f * u);
        }
    }

    /// <summary>
    /// A raster the user paints into, sampled by a stage as a function of normalised position.
    ///
    /// Layers live at an <em>authoring</em> resolution chosen for the project and are read
    /// bilinearly at whatever size the stage is running, so a 1024px preview and an 18432px
    /// export see the same strokes — and nothing the size of the export is ever allocated for
    /// them. Values are floats in [-1, 1]; what they mean is the owning channel's business.
    ///
    /// Every edit bumps <see cref="Version"/>, which the owning stage folds into its fingerprint,
    /// so the pipeline's caches invalidate exactly as they would for a slider.
    /// </summary>
    public sealed class PaintLayer
    {
        public int Width { get; private set; }
        public int Height { get; private set; }
        public float[] Data { get; private set; }

        /// <summary>Edit counter. Changes whenever the contents might have.</summary>
        public int Version { get; private set; }

        /// <summary>The value that means "no opinion here"; what a fresh layer is filled with.</summary>
        public float Neutral { get; }

        private bool _touched;

        public PaintLayer(int width, int height, float neutral = 0f)
        {
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            Width = width;
            Height = height;
            Neutral = neutral;
            Data = new float[(long)width * height];
            if (neutral != 0f) Array.Fill(Data, neutral);
        }

        /// <summary>True when nothing has ever been painted, or everything painted was erased back.</summary>
        public bool IsEmpty
        {
            get
            {
                if (!_touched) return true;
                float n = Neutral;
                foreach (float v in Data) if (v != n) return false;
                _touched = false;
                return true;
            }
        }

        public void Bump() => Version++;

        public void Clear()
        {
            Array.Fill(Data, Neutral);
            _touched = false;
            Bump();
        }

        /// <summary>
        /// Bilinear read at a normalised position, clamped at the edges. The hot path of every
        /// paintable stage's Process, so it stays allocation-free and branch-light.
        /// </summary>
        public float Sample(float nx, float ny)
        {
            float fx = nx * Width - 0.5f;
            float fy = ny * Height - 0.5f;

            int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
            float tx = fx - x0, ty = fy - y0;

            int x1 = x0 + 1, y1 = y0 + 1;
            if (x0 < 0) x0 = 0; else if (x0 >= Width) x0 = Width - 1;
            if (x1 < 0) x1 = 0; else if (x1 >= Width) x1 = Width - 1;
            if (y0 < 0) y0 = 0; else if (y0 >= Height) y0 = Height - 1;
            if (y1 < 0) y1 = 0; else if (y1 >= Height) y1 = Height - 1;

            var d = Data;
            float a = d[y0 * Width + x0], b = d[y0 * Width + x1];
            float c = d[y1 * Width + x0], e = d[y1 * Width + x1];
            float top = a + (b - a) * tx;
            float bottom = c + (e - c) * tx;
            return top + (bottom - top) * ty;
        }

        /// <summary>Pixel rectangle a dab at a normalised centre would touch, clipped to the layer.</summary>
        public RectInt DabBounds(float cx, float cy, Brush brush)
        {
            float r = brush.Radius * Height;
            float px = cx * Width, py = cy * Height;
            int x0 = (int)MathF.Floor(px - r) - 1, y0 = (int)MathF.Floor(py - r) - 1;
            int x1 = (int)MathF.Ceiling(px + r) + 1, y1 = (int)MathF.Ceiling(py + r) + 1;
            return new RectInt(x0, y0, x1 - x0, y1 - y0).Intersect(new RectInt(0, 0, Width, Height));
        }

        /// <summary>
        /// One dab. The brush is circular in map space: the layer has the map's aspect, so a
        /// radius expressed in rows is the same number of pixels in both axes.
        /// </summary>
        /// <returns>The pixels touched, for dirty tracking.</returns>
        public RectInt Stamp(float cx, float cy, Brush brush, PaintOp op, float value)
        {
            var bounds = DabBounds(cx, cy, brush);
            if (bounds.IsEmpty) return bounds;

            float r = MathF.Max(brush.Radius * Height, 0.5f);
            float invR = 1f / r;
            float px = cx * Width - 0.5f, py = cy * Height - 0.5f;
            float strength = Math.Clamp(brush.Strength, 0f, 1f);
            var data = Data;
            int w = Width;

            for (int y = bounds.Y; y < bounds.Bottom; y++)
            {
                float dy = y - py;
                int row = y * w;
                for (int x = bounds.X; x < bounds.Right; x++)
                {
                    float dx = x - px;
                    float t = MathF.Sqrt(dx * dx + dy * dy) * invR;
                    if (t >= 1f) continue;

                    float falloff = brush.Falloff(t);
                    float f = falloff * strength;
                    if (f <= 0f) continue;

                    ref float v = ref data[row + x];
                    v = op switch
                    {
                        PaintOp.Toward => v + (value - v) * f,

                        // Deliberately the bare falloff, with no strength in it. Max marks a
                        // region rather than shading one, and a half-strength mark is not half a
                        // region — it is the same region, quietly failing to reach the value the
                        // stage reads as "yes". How tall the result stands is the stage's own
                        // setting; the brush decides where and how wide.
                        PaintOp.Max => MathF.Max(v, value * falloff),

                        _ => v + value * f,
                    };

                    if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                }
            }

            _touched = true;
            return bounds;
        }

        /// <summary>Pixel grid the undo system snapshots in. Small enough that a stroke saves little; large enough to be few.</summary>
        public const int TileSize = 64;

        public int TilesX => (Width + TileSize - 1) / TileSize;
        public int TilesY => (Height + TileSize - 1) / TileSize;

        public RectInt TileRect(int tile)
        {
            int tx = tile % TilesX, ty = tile / TilesX;
            int x = tx * TileSize, y = ty * TileSize;
            return new RectInt(x, y, Math.Min(TileSize, Width - x), Math.Min(TileSize, Height - y));
        }

        public IEnumerable<int> TilesIn(RectInt rect)
        {
            rect = rect.Intersect(new RectInt(0, 0, Width, Height));
            if (rect.IsEmpty) yield break;
            int tx0 = rect.X / TileSize, ty0 = rect.Y / TileSize;
            int tx1 = (rect.Right - 1) / TileSize, ty1 = (rect.Bottom - 1) / TileSize;
            for (int ty = ty0; ty <= ty1; ty++)
                for (int tx = tx0; tx <= tx1; tx++)
                    yield return ty * TilesX + tx;
        }

        public float[] CopyTile(int tile)
        {
            var r = TileRect(tile);
            var copy = new float[r.Width * r.Height];
            for (int y = 0; y < r.Height; y++)
                Array.Copy(Data, (r.Y + y) * Width + r.X, copy, y * r.Width, r.Width);
            return copy;
        }

        /// <summary>Writes a tile back and returns what was there, so undo and redo are the same swap.</summary>
        public float[] SwapTile(int tile, float[] contents)
        {
            var previous = CopyTile(tile);
            var r = TileRect(tile);
            for (int y = 0; y < r.Height; y++)
                Array.Copy(contents, y * r.Width, Data, (r.Y + y) * Width + r.X, r.Width);
            _touched = true;
            return previous;
        }

        /// <summary>
        /// Changes the authoring resolution, resampling what is there. Lossy at any ratio other
        /// than one, which is why it is a deliberate project setting and not something that
        /// follows the base resolution around.
        /// </summary>
        public void Resample(int width, int height)
        {
            if (width == Width && height == Height) return;

            var next = new float[(long)width * height];
            for (int y = 0; y < height; y++)
            {
                float ny = (y + 0.5f) / height;
                for (int x = 0; x < width; x++)
                    next[y * width + x] = Sample((x + 0.5f) / width, ny);
            }

            Width = width;
            Height = height;
            Data = next;
            Bump();
        }

        // ------------------------------------------------------------------ PNG

        /// <summary>
        /// Half the 16-bit range, so -1..1 maps onto 1..65535 with <b>0 landing exactly on 32768</b>.
        ///
        /// The exactness is the point. Encoding as <c>(v + 1) * 32767.5</c> would be the obvious
        /// scaling and puts neutral on a half-integer, which rounds to 32768 and reads back as
        /// 1.5e-5 rather than 0 — so every cell of a reloaded layer carries a whisper of paint.
        /// A rule that thresholds on the painted value then decides a different coastline after a
        /// save and load than before one, which is exactly the kind of difference nobody can see
        /// until it has already been shipped.
        /// </summary>
        private const float Half = 32767f;
        private const int Mid = 32768;

        /// <summary>Writes the layer as a 16-bit greyscale PNG with 0 at mid-grey, so it survives as a picture too.</summary>
        public void Save(string path)
        {
            var pixels = new ushort[Data.Length];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = (ushort)Math.Clamp(MathF.Round(Data[i] * Half) + Mid, 0, 65535);
            Core.Png16.WriteGrayscale(path, Width, Height, pixels);
        }

        /// <summary>Reads a layer written by <see cref="Save"/>, at the size it was saved at.</summary>
        public static PaintLayer Load(string path, float neutral = 0f)
        {
            var layer = new PaintLayer(1, 1, neutral);
            layer.LoadFrom(path);
            return layer;
        }

        /// <summary>
        /// Reads a saved layer into this one, taking the file's size. Used when loading a project:
        /// the stage's channels already hold this instance, so the contents have to arrive here
        /// rather than in a replacement object.
        /// </summary>
        public void LoadFrom(string path)
        {
            var img = Core.Png16.ReadGrayscale(path);

            Width = img.Width;
            Height = img.Height;
            Data = new float[(long)img.Width * img.Height];

            // Png16 hands back 0..1; recover the sample and undo the offset, so a value that was
            // written from an exact multiple of 1/32767 comes back as exactly itself.
            for (int i = 0; i < Data.Length; i++)
                Data[i] = Math.Clamp((MathF.Round(img.Data[i] * 65535f) - Mid) / Half, -1f, 1f);

            _touched = true;
            Bump();
        }
    }
}
