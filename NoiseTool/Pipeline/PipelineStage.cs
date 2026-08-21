using System.Globalization;
using System.Text;
using NoiseTesting.Core;

namespace NoiseTesting.Pipeline
{
    /// <summary>Everything a stage needs to know about the run it is part of.</summary>
    public sealed class StageContext
    {
        public required int Width { get; init; }
        public required int Height { get; init; }

        /// <summary>Height value that counts as the waterline. Maps to CK3's WATERLEVEL define.</summary>
        public required float SeaLevel { get; init; }

        /// <summary>Mixed into each stage's own seed so one master seed reshuffles the whole map.</summary>
        public required int MasterSeed { get; init; }

        /// <summary>
        /// Width divided by height. Stages that sample noise should use this so features
        /// stay round on a 2:1 map instead of being stretched horizontally.
        /// </summary>
        public float Aspect => (float)Width / Height;

        /// <summary>True when this is a fast preview rather than the final full-resolution run.</summary>
        public bool IsPreview { get; init; }

        /// <summary>
        /// Longest edge a preview run should produce. Stages that increase resolution clamp
        /// themselves to this: magnifying a preview costs memory and shows nothing new, since
        /// the result is only going to be scaled back down for display.
        ///
        /// <b>0 means no limit</b> — either because this is an export, or because the user
        /// asked for a full-resolution preview. Always guard the clamp with <c>&gt; 0</c>.
        /// </summary>
        public int PreviewLongEdge { get; init; }

        public CancellationToken Cancellation { get; init; } = CancellationToken.None;

        /// <summary>Free-text progress for long stages, surfaced in the status bar.</summary>
        public IProgress<string>? Status { get; init; }

        public int SeedFor(string salt)
        {
            unchecked
            {
                int h = MasterSeed * 397;
                foreach (char c in salt) h = h * 31 + c;
                return h;
            }
        }
    }

    /// <summary>
    /// One page of the pipeline. Subclass, declare parameters, implement Process — that's a new page.
    /// </summary>
    public abstract class PipelineStage
    {
        private ParamSet? _params;

        public abstract string DisplayName { get; }

        /// <summary>Short line shown above the parameter panel.</summary>
        public virtual string Description => string.Empty;

        /// <summary>
        /// True for stages that create a field from nothing. Generators ignore their input,
        /// so the pipeline doesn't need a field before the first one runs.
        /// </summary>
        public virtual bool IsGenerator => false;

        /// <summary>
        /// True for stages too expensive to re-run on every parameter change, and whose result
        /// is resolution-dependent so a cheap preview-resolution approximation would not be
        /// faithful. Erosion is the case this exists for: eroding a 1024px preview and an
        /// 8192px export produce genuinely different terrain, so the stage runs only at final
        /// resolution, on demand, and the result is cached until something upstream changes.
        /// </summary>
        public virtual bool RequiresBake => false;

        /// <summary>Cached full-resolution output, valid only for <see cref="BakedKey"/>.</summary>
        public HeightField? BakedResult { get; internal set; }

        /// <summary>Pipeline state this bake was produced from. Null when nothing is cached.</summary>
        public string? BakedKey { get; internal set; }

        public void DiscardBake()
        {
            BakedResult = null;
            BakedKey = null;
        }

        /// <summary>
        /// This stage's output from the last preview run, and the pipeline state that produced
        /// it. Unlike <see cref="BakedResult"/> this is cheap, automatic and preview-resolution
        /// only: it exists so that editing a late stage does not recompute the early ones,
        /// which is otherwise the bulk of the work in an interactive session.
        /// </summary>
        public HeightField? PreviewResult { get; internal set; }

        public string? PreviewKey { get; internal set; }

        public void DiscardPreview()
        {
            PreviewResult = null;
            PreviewKey = null;
        }

        public bool Enabled { get; set; } = true;

        public ParamSet Params => _params ??= new ParamSet(DefineParams());

        /// <summary>
        /// Identity of this stage's configuration. Bake keys are built from these, so any
        /// parameter change upstream of a baked stage invalidates its cache automatically.
        ///
        /// Override when a stage depends on something the parameters do not capture — a file on
        /// disk being the case in point, since its path can stay the same while its contents
        /// change. Always append to the base result rather than replacing it.
        /// </summary>
        public virtual string Fingerprint()
        {
            var sb = new StringBuilder(GetType().Name);
            sb.Append(Enabled ? "+" : "-");
            foreach (var d in Params.Definitions)
            {
                sb.Append(';').Append(d.Key).Append('=');
                sb.Append(Convert.ToString(Params.Get(d.Key), CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        protected abstract IEnumerable<StageParam> DefineParams();

        /// <param name="input">Result of the previous stage, or null if this is the first.</param>
        public abstract HeightField Process(HeightField? input, StageContext ctx);

        /// <summary>
        /// Resolution this stage outputs given its input resolution. Override in stages that
        /// resize. The pipeline uses this to work out the export dimensions and to validate
        /// bake caches without having to actually run anything.
        ///
        /// Must agree with what <see cref="Process"/> does at full resolution.
        /// </summary>
        public virtual (int Width, int Height) TransformSize(int width, int height) => (width, height);

        public override string ToString() => DisplayName;
    }
}
