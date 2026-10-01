using System.Globalization;
using System.Text;
using NoiseTool.Core;

namespace NoiseTool.Pipeline
{
    /// <summary>
    /// Output of a pipeline run, plus what the run could not show.
    /// </summary>
    /// <param name="Field">The resulting heightfield.</param>
    /// <param name="SkippedForBake">
    /// Baked stages that were left out because no valid cache existed. A preview containing
    /// these is showing terrain that the export will not match until they are baked.
    /// </param>
    /// <param name="ResumedFrom">Baked stage the run started from, if it short-circuited.</param>
    public sealed record PipelineResult(
        HeightField Field,
        IReadOnlyList<PipelineStage> SkippedForBake,
        PipelineStage? ResumedFrom);

    /// <summary>The ordered list of stages, plus the project-wide settings they all share.</summary>
    public sealed class HeightPipeline
    {
        public List<PipelineStage> Stages { get; } = new();

        /// <summary>
        /// Resolution the pipeline starts at. This is *not* the export size — an Upscale stage
        /// raises the resolution partway through, so the export size is whatever comes out the
        /// end (see <see cref="OutputSize"/>). Keeping the base small is what makes erosion
        /// affordable, since erosion cost scales with cell count.
        /// </summary>
        /// Defaults to exactly half CK3's vanilla 18432x9216, so the default 2x Upscale lands
        /// on vanilla size on the nose. Both axes stay multiples of 32, which CK3 requires.
        public int BaseWidth { get; set; } = 9216;
        public int BaseHeight { get; set; } = 4608;

        /// <summary>
        /// Longest edge used while previewing. Keeps parameter tweaking interactive.
        ///
        /// <b>0 means no limit</b>: the preview then starts at the full base resolution and
        /// Upscale stages run to their real target, so the preview is the export rather than a
        /// stand-in for it. Everything that clamps against this treats any value &lt;= 0 as
        /// unlimited, which is the same path a non-preview run already takes.
        /// </summary>
        public int PreviewLongEdge { get; set; } = 2048;

        public int MasterSeed { get; set; } = 1337;

        /// <summary>
        /// Normalised waterline. Everything at or below this exports as ocean.
        ///
        /// Vanilla CK3 sits the waterline very low — ocean is essentially pure black and sea level
        /// is a dark grey — so the bulk of the 16-bit range is spent on land.
        ///
        /// Defaults to <see cref="Ck3.SeaLevelNormalised"/>, which is exactly the plane the game
        /// reads against, and should be left there. This is *not* a knob for how much land a map
        /// has — moving it does not move the coastline CK3 draws, it only makes this pipeline
        /// disagree with the game about where that coastline is. Change the terrain to change the
        /// land fraction. The previous default, 0.075, exported the plane at 4915 against the
        /// game's 4883, so a band around every coast was ocean here and land there.
        /// </summary>
        public float SeaLevel { get; set; } = Ck3.SeaLevelNormalised;

        public event EventHandler? Changed;

        public void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);

        public void Add(PipelineStage stage)
        {
            stage.Params.Changed += (_, _) => NotifyChanged();
            Stages.Add(stage);
            NotifyChanged();
        }

        public void Remove(PipelineStage stage)
        {
            Stages.Remove(stage);
            NotifyChanged();
        }

        /// <summary>
        /// Swaps in a whole new set of stages, as when loading a preset. Existing bakes are
        /// discarded rather than left attached to stages that are about to be dropped, and
        /// only one change notification is raised for the lot.
        /// </summary>
        public void ReplaceAll(IEnumerable<PipelineStage> stages)
        {
            foreach (var s in Stages) s.DiscardBake();
            Stages.Clear();

            foreach (var s in stages)
            {
                s.Params.Changed += (_, _) => NotifyChanged();
                Stages.Add(s);
            }

            NotifyChanged();
        }

        public void Move(int index, int delta)
        {
            int target = index + delta;
            if (index < 0 || index >= Stages.Count || target < 0 || target >= Stages.Count) return;
            (Stages[index], Stages[target]) = (Stages[target], Stages[index]);
            NotifyChanged();
        }

        /// <summary>Base dimensions a preview run starts from, preserving aspect.</summary>
        public (int Width, int Height) PreviewBaseSize()
        {
            if (PreviewLongEdge <= 0 || Math.Max(BaseWidth, BaseHeight) <= PreviewLongEdge)
                return (BaseWidth, BaseHeight);

            float aspect = (float)BaseWidth / BaseHeight;
            int w, h;
            if (aspect >= 1f)
            {
                w = PreviewLongEdge;
                h = Math.Max(1, (int)MathF.Round(PreviewLongEdge / aspect));
            }
            else
            {
                h = PreviewLongEdge;
                w = Math.Max(1, (int)MathF.Round(PreviewLongEdge * aspect));
            }
            return (w, h);
        }

        /// <summary>
        /// Resolution the field has on entry to <paramref name="stage"/>, obtained by walking
        /// the enabled stages from the base size. Returns the base size if the stage is not in
        /// the chain.
        /// </summary>
        public (int Width, int Height) ResolutionEntering(PipelineStage stage)
        {
            int w = BaseWidth, h = BaseHeight;
            foreach (var s in Stages)
            {
                if (!s.Enabled) continue;
                if (ReferenceEquals(s, stage)) return (w, h);
                (w, h) = s.TransformSize(w, h);
            }
            return (BaseWidth, BaseHeight);
        }

        /// <summary>Resolution a stage produces, i.e. what a bake of it should measure.</summary>
        public (int Width, int Height) ResolutionLeaving(PipelineStage stage)
        {
            var (w, h) = ResolutionEntering(stage);
            return stage.TransformSize(w, h);
        }

        /// <summary>Dimensions the export will have, after every enabled stage has resized.</summary>
        public (int Width, int Height) OutputSize()
        {
            int w = BaseWidth, h = BaseHeight;
            foreach (var s in Stages)
            {
                if (!s.Enabled) continue;
                (w, h) = s.TransformSize(w, h);
            }
            return (w, h);
        }

        /// <summary>
        /// State a bake depends on: the final resolution, the project settings, and the
        /// configuration of every enabled stage up to and including <paramref name="stage"/>.
        /// Any change to those produces a different key, so caches invalidate on their own.
        /// </summary>
        public string BakeKey(PipelineStage stage)
        {
            var sb = new StringBuilder();
            AppendBakeHeader(sb);

            bool reached = false;
            foreach (var s in Stages)
            {
                if (!s.Enabled) continue;
                AppendStage(sb, s, isPreview: false);
                if (ReferenceEquals(s, stage)) { reached = true; break; }
            }

            // A disabled or detached stage has no meaningful position in the chain.
            return reached ? sb.ToString() : $"<unreachable:{stage.GetHashCode()}>";
        }

        public bool IsBakeValid(PipelineStage stage)
        {
            if (stage.BakedResult is null || stage.BakedKey != BakeKey(stage)) return false;
            var (w, h) = ResolutionLeaving(stage);
            return stage.BakedResult.Width == w && stage.BakedResult.Height == h;
        }

        /// <summary>Stages that need baking before an export would match what is on screen.</summary>
        public IReadOnlyList<PipelineStage> StaleBakes() =>
            Stages.Where(s => s.Enabled && s.RequiresBake && !IsBakeValid(s)).ToList();

        public void DiscardAllBakes()
        {
            foreach (var s in Stages) s.DiscardBake();
        }

        public void DiscardAllPreviews()
        {
            foreach (var s in Stages) s.DiscardPreview();
        }

        /// <summary>
        /// Largest preview output worth memoising, in cells. Caching is there to make slider
        /// drags cheap, and at 16 MP a cached field is already 64 MB per stage; a
        /// full-resolution preview of a CK3-sized map would be 680 MB each and the memory
        /// would cost more than the recomputation saves.
        /// </summary>
        private const long MaxPreviewCacheCells = 16_000_000;

        /// <summary>
        /// Identity of the field leaving <paramref name="index"/> on a preview run: the preview
        /// dimensions, the project settings, and every enabled stage up to that point.
        ///
        /// Baked stages contribute whether they were actually applied, not just their
        /// parameters. A preview that skipped an unbaked erosion pass and one that resumed from
        /// a fresh bake of it have identical stage parameters and completely different output,
        /// so without that marker the first would be served from cache in place of the second.
        /// </summary>
        private string PreviewSignature(List<PipelineStage> active, int index, int width, int height)
            => Signature(active, index + 1, isPreview: true, width, height);

        /// <summary>
        /// The key a run of this kind files a result under — <see cref="PreviewSignature"/>'s form
        /// for a preview, <see cref="BakeKey"/>'s otherwise — over the first
        /// <paramref name="count"/> stages of <paramref name="active"/>. Read live: it describes
        /// the settings as they stand at the moment of the call.
        /// </summary>
        private string Signature(List<PipelineStage> active, int count, bool isPreview, int width, int height)
        {
            var sb = new StringBuilder();
            if (isPreview) AppendPreviewHeader(sb, width, height);
            else AppendBakeHeader(sb);

            for (int i = 0; i < count; i++) AppendStage(sb, active[i], isPreview);
            return sb.ToString();
        }

        private void AppendBakeHeader(StringBuilder sb)
            => sb.Append(BaseWidth).Append('x').Append(BaseHeight)
                 .Append("|seed=").Append(MasterSeed)
                 .Append("|sea=").Append(SeaLevel.ToString("R", CultureInfo.InvariantCulture));

        private void AppendPreviewHeader(StringBuilder sb, int width, int height)
            => sb.Append(width).Append('x').Append(height)
                 .Append("|seed=").Append(MasterSeed)
                 .Append("|sea=").Append(SeaLevel.ToString("R", CultureInfo.InvariantCulture))
                 // Not redundant with the base size: this is what Upscale stages clamp themselves
                 // against, so the same chain from the same base lands at a different resolution
                 // depending on it.
                 .Append("|budget=").Append(PreviewLongEdge);

        private void AppendStage(StringBuilder sb, PipelineStage s, bool isPreview)
        {
            sb.Append('|').Append(s.Fingerprint());
            if (isPreview && s.RequiresBake) sb.Append(IsBakeValid(s) ? "#baked" : "#skipped");
        }

        /// <summary>
        /// The key for what stage <paramref name="index"/> is about to produce, given
        /// <paramref name="inHand"/> — the key of the field it will be handed — or null when that
        /// field no longer matches the settings of the stages above it.
        ///
        /// Taken before the stage runs, never after. The UI edits settings while a run is on a
        /// worker thread, and a key read once the stage has finished files its output under
        /// whatever the user moved to in the meantime; the next run then takes that entry as
        /// current and shows — or, for a bake, exports — a result for settings no longer on
        /// screen. The stages above need the same care: one edited after it ran has left every
        /// result below it built from the old value, so from there on nothing is cached.
        /// </summary>
        private string? Extend(string? inHand, List<PipelineStage> active, int index, bool isPreview, int width, int height)
        {
            if (inHand is null) return null;

            string above = Signature(active, index, isPreview, width, height);
            if (above != inHand) return null;

            var sb = new StringBuilder(above);
            AppendStage(sb, active[index], isPreview);
            return sb.ToString();
        }

        /// <summary>
        /// Runs the enabled stages in order.
        ///
        /// Live stages sample in normalised space, so a preview run and a full-resolution run
        /// produce the same map at different detail. Baked stages are the exception: they run
        /// only at final resolution, and a preview either resumes from their cached output or
        /// skips them and reports them in <see cref="PipelineResult.SkippedForBake"/>.
        /// </summary>
        /// <param name="stopAfter">Run no further than this stage. Used when baking.</param>
        public PipelineResult Run(
            int baseWidth, int baseHeight, bool isPreview, CancellationToken token,
            PipelineStage? stopAfter = null, IProgress<string>? status = null)
        {
            var active = Stages.Where(s => s.Enabled).ToList();
            if (stopAfter is not null)
            {
                int stop = active.IndexOf(stopAfter);
                if (stop >= 0) active = active.Take(stop + 1).ToList();
            }

            HeightField? field = null;
            var skipped = new List<PipelineStage>();
            PipelineStage? resumedFrom = null;
            int start = 0;

            // The key of the field in hand: what it was computed from, in the form this run files
            // its caches under, built up a stage at a time from each stage's settings as they stood
            // when it ran. Null once one of those has been edited since — see Extend.
            string? inHand = Signature(active, 0, isPreview, baseWidth, baseHeight);

            // Either kind of cache already encodes everything upstream of it, so the preview can
            // start there and skip regenerating the whole chain. Walking from the end takes
            // whichever valid cache sits latest, which is always the one that saves most.
            if (isPreview)
            {
                for (int i = active.Count - 1; i >= 0; i--)
                {
                    var cached = active[i];
                    if (cached.PreviewResult is not null
                        && cached.PreviewKey == PreviewSignature(active, i, baseWidth, baseHeight))
                    {
                        // Handed out as a copy: downstream stages are free to modify what they
                        // are given, and this one has to stay pristine for the next run.
                        field = cached.PreviewResult.Clone();
                        start = i + 1;
                        inHand = cached.PreviewKey;

                        // The cache encodes the upstream stages' *output*, including the fact
                        // that any unbaked ones contributed nothing. They still have to be
                        // reported, or skipping past them would quietly retract the warning
                        // that the export will not match what is on screen.
                        for (int j = 0; j <= i; j++)
                            if (active[j].RequiresBake && !IsBakeValid(active[j]))
                                skipped.Add(active[j]);

                        break;
                    }

                    if (!active[i].RequiresBake || !IsBakeValid(active[i])) continue;

                    // The bake is at full base-derived resolution; bring it down to the same
                    // scale the rest of this preview run is working at.
                    var baked = active[i].BakedResult!;
                    double scale = (double)baseWidth / BaseWidth;
                    int tw = Math.Max(1, (int)Math.Round(baked.Width * scale));
                    int th = Math.Max(1, (int)Math.Round(baked.Height * scale));

                    int longEdge = Math.Max(tw, th);
                    if (PreviewLongEdge > 0 && longEdge > PreviewLongEdge)
                    {
                        double clamp = (double)PreviewLongEdge / longEdge;
                        tw = Math.Max(1, (int)Math.Round(tw * clamp));
                        th = Math.Max(1, (int)Math.Round(th * clamp));
                    }

                    field = baked.Resample(tw, th);
                    resumedFrom = active[i];
                    start = i + 1;
                    inHand = Signature(active, i + 1, isPreview, baseWidth, baseHeight);
                    break;
                }
            }

            for (int i = start; i < active.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var stage = active[i];
                string? key = Extend(inHand, active, i, isPreview, baseWidth, baseHeight);

                if (field is null && !stage.IsGenerator)
                {
                    inHand = key;
                    continue; // Nothing to modify yet — skip until a generator has run.
                }

                if (stage.RequiresBake)
                {
                    if (IsBakeValid(stage) && !isPreview)
                    {
                        status?.Report($"[{i + 1}/{active.Count}] {stage.DisplayName} (cached)");
                        field = stage.BakedResult!.Clone();

                        // A valid bake is current by definition, whatever happened above it.
                        inHand = stage.BakedKey;
                        continue;
                    }

                    if (isPreview)
                    {
                        // Too expensive to run live, and a preview-resolution approximation
                        // would not match the export. Leave it out and say so.
                        skipped.Add(stage);
                        inHand = key;
                        continue;
                    }
                }

                status?.Report($"[{i + 1}/{active.Count}] {stage.DisplayName}");

                // Resolution is whatever the previous stage produced, not a global — an
                // Upscale stage partway through changes it for everything downstream.
                var ctx = new StageContext
                {
                    Width = field?.Width ?? baseWidth,
                    Height = field?.Height ?? baseHeight,
                    SeaLevel = SeaLevel,
                    MasterSeed = MasterSeed,
                    IsPreview = isPreview,
                    PreviewLongEdge = isPreview ? PreviewLongEdge : 0,
                    Cancellation = token,
                    Status = status,
                };

                field = stage.Process(field, ctx);
                inHand = key;

                // Filed under the key taken before the stage ran, and not at all when there is
                // none: see Extend.
                if (key is not null && stage.RequiresBake && !isPreview
                    && baseWidth == BaseWidth && baseHeight == BaseHeight)
                {
                    stage.BakedResult = field.Clone();
                    stage.BakedKey = key;
                }

                bool fits = (long)field.Width * field.Height <= MaxPreviewCacheCells;
                if (isPreview && fits && key is not null)
                {
                    // A private copy, for the same reason the resume path hands out one.
                    stage.PreviewResult = field.Clone();
                    stage.PreviewKey = key;
                }
                else if (isPreview && !fits)
                {
                    stage.DiscardPreview();
                }
            }

            if (field is null)
            {
                field = new HeightField(baseWidth, baseHeight);
                field.Fill(SeaLevel * 0.5f);
            }

            return new PipelineResult(field, skipped, resumedFrom);
        }

        /// <summary>
        /// Computes <paramref name="stage"/> at final resolution and caches it, running any
        /// upstream stages needed to get there.
        /// </summary>
        public void Bake(PipelineStage stage, CancellationToken token, IProgress<string>? status = null)
        {
            if (!stage.Enabled || !Stages.Contains(stage)) return;
            Run(BaseWidth, BaseHeight, isPreview: false, token, stopAfter: stage, status: status);
        }
    }
}
