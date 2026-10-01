using System.Globalization;
using System.Text;

namespace NoiseTool.Pipeline
{
    /// <summary>What a brush does. Which of these a channel offers is the channel's to say.</summary>
    public enum PaintTool
    {
        /// <summary>Accumulate positive delta.</summary>
        Raise,
        /// <summary>Accumulate negative delta.</summary>
        Lower,
        /// <summary>Blend toward a blurred copy of the input.</summary>
        Smooth,
        /// <summary>Blend toward a picked height.</summary>
        Flatten,
        /// <summary>Force land.</summary>
        Land,
        /// <summary>Force sea.</summary>
        Sea,
        /// <summary>Return the layer to "no opinion" here.</summary>
        Erase,
    }

    /// <summary>
    /// One thing a stage lets you paint: a layer, the tools that write it, and — for tools that
    /// carry a value, like Flatten's height — an auxiliary layer the value goes in.
    /// </summary>
    public sealed class PaintChannel
    {
        /// <summary>Stable identifier, used in fingerprints and project files. Rename and you orphan saved layers.</summary>
        public required string Key { get; init; }

        public required string Label { get; init; }

        public required PaintLayer Layer { get; init; }

        /// <summary>For Flatten: where the picked height is stored, weighted by <see cref="Layer"/>.</summary>
        public PaintLayer? Aux { get; init; }

        public required IReadOnlyList<PaintTool> Tools { get; init; }

        /// <summary>One line for the tool strip, saying what painting here means.</summary>
        public string Hint { get; init; } = string.Empty;

        /// <summary>
        /// Whether repeated passes build the value up, or a single pass is already the answer.
        ///
        /// Sculpting relief accumulates: you go over a hill again to make it taller, and the
        /// slow rate is what makes that controllable. Marking out a region does not — when the
        /// brush means "a range runs here", one confident stroke has said so, and having to
        /// scrub fourteen times before anything happens is a bug rather than a feel.
        /// </summary>
        public bool Accumulates { get; init; } = true;

        /// <summary>The layer versions, for a stage's fingerprint. Any stroke changes it.</summary>
        public string VersionTag
            => Aux is null ? $"{Key}@{Layer.Version}" : $"{Key}@{Layer.Version}/{Aux.Version}";

        /// <summary>Both layers, for saving, resampling and undo.</summary>
        public IEnumerable<PaintLayer> Layers
        {
            get
            {
                yield return Layer;
                if (Aux is not null) yield return Aux;
            }
        }
    }

    /// <summary>
    /// A stage the user can paint into. The stage owns its layers, declares them as channels,
    /// samples them in <see cref="PipelineStage.Process"/> by normalised position, and folds
    /// their versions into its fingerprint with <see cref="Painting.Fingerprint"/>.
    ///
    /// Layers are created on demand at the project's authoring resolution
    /// (<see cref="EnsureLayers"/>): a stage fresh from a preset has none and behaves as if
    /// every layer were neutral.
    /// </summary>
    public interface IPaintable
    {
        IReadOnlyList<PaintChannel> Channels { get; }

        /// <summary>Creates missing layers at this size, and resamples existing ones to it.</summary>
        void EnsureLayers(int width, int height);
    }

    /// <summary>What one dab writes into one layer.</summary>
    public readonly record struct DabTarget(PaintLayer Layer, PaintOp Op, float Value);

    public static class Painting
    {
        /// <summary>
        /// Suffix for a paintable stage's fingerprint: the version of every layer, so a stroke
        /// invalidates exactly the caches a slider would.
        /// </summary>
        public static string Fingerprint(IReadOnlyList<PaintChannel> channels)
        {
            var sb = new StringBuilder(";paint:");
            foreach (var c in channels) sb.Append(c.VersionTag).Append(',');
            return sb.ToString();
        }

        /// <summary>
        /// How a tool on a channel turns into layer writes. The rate for Raise/Lower is per dab
        /// at full strength, so a stroke at default spacing accumulates at a sculpting pace.
        /// </summary>
        /// <param name="value">Tool-specific: the picked height for Flatten; ignored otherwise.</param>
        public static IReadOnlyList<DabTarget> Plan(PaintChannel channel, PaintTool tool, float value)
        {
            const float rate = 0.08f;
            var layer = channel.Layer;

            return tool switch
            {
                PaintTool.Raise => channel.Accumulates
                    ? [new DabTarget(layer, PaintOp.Add, rate)]
                    : [new DabTarget(layer, PaintOp.Max, 1f)],
                PaintTool.Lower => channel.Accumulates
                    ? [new DabTarget(layer, PaintOp.Add, -rate)]
                    : [new DabTarget(layer, PaintOp.Toward, -1f)],
                PaintTool.Smooth => [new DabTarget(layer, PaintOp.Toward, 1f)],
                PaintTool.Flatten when channel.Aux is { } aux =>
                    [new DabTarget(layer, PaintOp.Toward, 1f), new DabTarget(aux, PaintOp.Toward, value)],
                PaintTool.Flatten => [new DabTarget(layer, PaintOp.Toward, 1f)],
                PaintTool.Land => [new DabTarget(layer, PaintOp.Toward, 1f)],
                PaintTool.Sea => [new DabTarget(layer, PaintOp.Toward, -1f)],
                PaintTool.Erase => [new DabTarget(layer, PaintOp.Toward, layer.Neutral)],
                _ => [],
            };
        }

        /// <summary>
        /// Separable box blur run twice (≈ Gaussian), used by Smooth. Radius in pixels; the
        /// field is not modified.
        /// </summary>
        public static float[] Blur(float[] data, int width, int height, float radiusPx, CancellationToken token)
        {
            int r = Math.Max(1, (int)MathF.Round(radiusPx));
            var a = (float[])data.Clone();
            var b = new float[data.Length];

            for (int pass = 0; pass < 2; pass++)
            {
                token.ThrowIfCancellationRequested();
                BlurX(a, b, width, height, r);
                BlurY(b, a, width, height, r);
            }
            return a;
        }

        private static void BlurX(float[] src, float[] dst, int w, int h, int r)
        {
            float inv = 1f / (2 * r + 1);
            Parallel.For(0, h, y =>
            {
                int row = y * w;
                float sum = 0f;
                for (int x = -r; x <= r; x++) sum += src[row + Math.Clamp(x, 0, w - 1)];
                for (int x = 0; x < w; x++)
                {
                    dst[row + x] = sum * inv;
                    sum += src[row + Math.Min(x + r + 1, w - 1)] - src[row + Math.Max(x - r, 0)];
                }
            });
        }

        private static void BlurY(float[] src, float[] dst, int w, int h, int r)
        {
            float inv = 1f / (2 * r + 1);
            Parallel.For(0, w, x =>
            {
                float sum = 0f;
                for (int y = -r; y <= r; y++) sum += src[Math.Clamp(y, 0, h - 1) * w + x];
                for (int y = 0; y < h; y++)
                {
                    dst[y * w + x] = sum * inv;
                    sum += src[Math.Min(y + r + 1, h - 1) * w + x] - src[Math.Max(y - r, 0) * w + x];
                }
            });
        }
    }

    /// <summary>
    /// One stroke in progress: dabs spaced along the pointer's path, written into the tool's
    /// target layers, with the pixels it is about to touch saved tile by tile the first time
    /// each tile is reached — so undo costs what the stroke covered and nothing more.
    /// </summary>
    public sealed class PaintStroke
    {
        private readonly IReadOnlyList<DabTarget> _targets;
        private readonly Dictionary<PaintLayer, Dictionary<int, float[]>> _saved = new();
        private readonly Brush _brush;
        private float _lastX, _lastY;
        private float _carry;
        private bool _started;

        public PaintStroke(IReadOnlyList<DabTarget> targets, Brush brush)
        {
            _targets = targets;
            _brush = brush;
        }

        public bool IsEmpty => _saved.Count == 0;

        /// <summary>Pixels touched so far, in the first target layer's coordinates.</summary>
        public RectInt Dirty { get; private set; } = RectInt.Empty;

        public void Begin(float nx, float ny)
        {
            _lastX = nx;
            _lastY = ny;
            _carry = 0f;
            _started = true;
            Dab(nx, ny);
        }

        /// <summary>Extends the stroke to a new pointer position, dabbing at brush spacing along the way.</summary>
        public void MoveTo(float nx, float ny)
        {
            if (!_started) { Begin(nx, ny); return; }

            // Distance in the same units the radius uses (fractions of map height): a step in
            // normalised X spans aspect times more map than the same step in Y, and without the
            // correction horizontal strokes would lay dabs twice as far apart on a 2:1 map.
            var first = _targets[0].Layer;
            float aspect = (float)first.Width / first.Height;

            float dx = nx - _lastX, dy = ny - _lastY;
            float length = MathF.Sqrt(dx * dx * aspect * aspect + dy * dy);
            float step = MathF.Max(_brush.Radius * _brush.Spacing, 1e-4f);

            if (length <= 0f) return;

            float travelled = _carry;
            while (travelled + step <= length)
            {
                travelled += step;
                float t = travelled / length;
                Dab(_lastX + dx * t, _lastY + dy * t);
            }

            _carry = length - travelled;   // leftover under one step, carried into the next segment
            _lastX = nx;
            _lastY = ny;
        }

        private void Dab(float nx, float ny)
        {
            foreach (var (layer, op, value) in _targets)
            {
                var bounds = layer.DabBounds(nx, ny, _brush);
                if (bounds.IsEmpty) continue;

                if (!_saved.TryGetValue(layer, out var tiles))
                    _saved[layer] = tiles = new Dictionary<int, float[]>();

                foreach (int tile in layer.TilesIn(bounds))
                    if (!tiles.ContainsKey(tile)) tiles[tile] = layer.CopyTile(tile);

                var touched = layer.Stamp(nx, ny, _brush, op, value);
                if (ReferenceEquals(layer, _targets[0].Layer)) Dirty = Dirty.Union(touched);
            }
        }

        /// <summary>Finishes the stroke: bumps every layer written and hands back the undo record.</summary>
        public StrokeRecord End()
        {
            foreach (var layer in _saved.Keys) layer.Bump();
            return new StrokeRecord(_saved);
        }
    }

    /// <summary>
    /// The pixels one stroke replaced, per layer and tile. Undo swaps them back in and keeps
    /// what was there, so redo is the same swap again.
    /// </summary>
    public sealed class StrokeRecord
    {
        private readonly Dictionary<PaintLayer, Dictionary<int, float[]>> _tiles;

        internal StrokeRecord(Dictionary<PaintLayer, Dictionary<int, float[]>> tiles) => _tiles = tiles;

        public long Bytes => _tiles.Values.Sum(t => t.Values.Sum(a => (long)a.Length * sizeof(float)));

        public IEnumerable<PaintLayer> Layers => _tiles.Keys;

        public void Swap()
        {
            foreach (var (layer, tiles) in _tiles)
            {
                foreach (int tile in tiles.Keys.ToList())
                    tiles[tile] = layer.SwapTile(tile, tiles[tile]);
                layer.Bump();
            }
        }
    }

    /// <summary>Stroke-level undo and redo with a memory budget; oldest strokes fall off the far end.</summary>
    public sealed class UndoStack
    {
        private readonly List<StrokeRecord> _undo = new();
        private readonly List<StrokeRecord> _redo = new();

        public long BudgetBytes { get; init; } = 256L * 1024 * 1024;

        public bool CanUndo => _undo.Count > 0;
        public bool CanRedo => _redo.Count > 0;
        public int Count => _undo.Count;

        public void Push(StrokeRecord record)
        {
            _redo.Clear();
            _undo.Add(record);

            long total = _undo.Sum(r => r.Bytes);
            while (total > BudgetBytes && _undo.Count > 1)
            {
                total -= _undo[0].Bytes;
                _undo.RemoveAt(0);
            }
        }

        /// <returns>The layers that changed, so the caller can refresh what shows them.</returns>
        public IReadOnlyList<PaintLayer> Undo()
        {
            if (_undo.Count == 0) return [];
            var record = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
            record.Swap();
            _redo.Add(record);
            return record.Layers.ToList();
        }

        public IReadOnlyList<PaintLayer> Redo()
        {
            if (_redo.Count == 0) return [];
            var record = _redo[^1];
            _redo.RemoveAt(_redo.Count - 1);
            record.Swap();
            _undo.Add(record);
            return record.Layers.ToList();
        }

        public void Clear()
        {
            _undo.Clear();
            _redo.Clear();
        }
    }
}
