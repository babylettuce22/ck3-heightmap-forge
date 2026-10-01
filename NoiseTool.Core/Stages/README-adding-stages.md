# Adding a pipeline stage

Three steps. No WinForms code.

## 1. Subclass `PipelineStage`

```csharp
public sealed class ThermalErosionStage : PipelineStage
{
    public override string DisplayName => "Thermal Erosion";
    public override string Description  => "Collapses slopes past the talus angle.";

    protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
    {
        new FloatParam { Key = "talus", Label = "Talus Angle", Group = "Erosion",
                         Min = 0.001f, Max = 0.05f, Default = 0.01f, Decimals = 4 },
        new IntParam   { Key = "iterations", Label = "Iterations", Group = "Erosion",
                         Min = 1, Max = 500, Default = 60 },
    };

    public override HeightField Process(HeightField? input, StageContext ctx)
    {
        var field = input!.Clone();
        // ...
        return field;
    }
}
```

## 2. Register it

In `Pipeline/StageRegistry.cs`:

```csharp
new("Thermal Erosion", "Erode", () => new ThermalErosionStage()),
```

The `Add ▾` menu groups by category, so the second argument decides which submenu it lands in.

## 3. That's it

`ParameterPanel` builds sliders (`FloatParam`), spinners (`IntParam`), checkboxes
(`BoolParam`), dropdowns (`EnumParam`), seed fields (`SeedParam`) and file pickers
(`FileParam`) from `DefineParams()` automatically, and any change re-runs the preview.

## Depending on something outside the parameters

Every cache in the project keys off `Fingerprint()`, which hashes the parameter values. A
stage that reads anything else — a file on disk being the obvious case — must override it,
because the path can stay identical while the contents change underneath:

```csharp
public override string Fingerprint() => base.Fingerprint() + ";file@" + stamp;
```

Always append to `base.Fingerprint()` rather than replacing it. Skip this and editing the
source image in another program leaves every preview and bake cache serving the old picture,
with nothing on screen to suggest why.

---

## Adding a stage the user can paint into

Implement `IPaintable`. The stage owns its layers, hands them out as channels, samples them in
`Process`, and folds their versions into its fingerprint:

```csharp
public sealed class MyStage : PipelineStage, IPaintable
{
    private PaintLayer? _layer;
    private IReadOnlyList<PaintChannel>? _channels;

    public IReadOnlyList<PaintChannel> Channels
    {
        get { if (_channels is null) EnsureLayers(2048, 1024); return _channels!; }
    }

    public void EnsureLayers(int width, int height)
    {
        if (_layer is null) _layer = new PaintLayer(width, height);
        else _layer.Resample(width, height);

        _channels ??= new[]
        {
            new PaintChannel
            {
                Key = "mask", Label = "My Mask", Layer = _layer,
                Hint = "One line saying what painting here does.",
                Tools = new[] { PaintTool.Raise, PaintTool.Lower, PaintTool.Erase },
            },
        };
    }

    public override string Fingerprint()
        => _channels is null ? base.Fingerprint() : base.Fingerprint() + Painting.Fingerprint(_channels);
}
```

The host builds the brush palette from `Channels` and saves the layers beside the preset. Nothing
in the UI needs touching.

| Rule | Why |
| --- | --- |
| Create layers lazily | A pipeline nobody paints on must allocate nothing. `Channels` is what materialises them, so never touch it from `Process`. |
| Sample by normalised position | `layer.Sample(nx, ny)` reads bilinearly, so one stroke means the same thing at 1024px and at 18432px. |
| Never materialise a layer at export size | Layers live at an authoring resolution — a couple of thousand pixels — and are *read* at whatever size the stage is running. Three channels expanded to 18432×9216 would cost more than the heightmap. |
| Fold versions into `Fingerprint` | A stroke has to invalidate exactly the caches a slider would. `Painting.Fingerprint` is that suffix. |
| Return the input untouched when nothing is painted | Costs nothing and keeps a stage that is merely *present* out of the way. Check `layer.IsEmpty`. |
| Do not move cells across `SeaLevel` | The waterline rule applies to brushes exactly as it does to parameters. `HeightPaintStage` clamps each cell back to the side it started on; only a generator may move the coast, which is why the coast brush lives on `ContinentStage`. |
| Split your caches | Painting re-runs the stage on every stroke. Cache the expensive part that strokes *cannot* affect separately — `ContinentStage` keys its noise-and-morphology mask on the parameters alone and only the override plus the distance transform re-run per stroke. |

Layers are stored as 16-bit greyscale PNGs in a `<preset-name>.layers` folder beside the preset,
one per channel, with 0 at mid-grey. They are ordinary images on purpose: a mask you can open in an
image editor is one you can repair by hand.

---

## Presets

Stages serialise themselves — nothing to write. A preset stores the stage's **CLR type name**
and each parameter's **`Key`**, so:

- Renaming a class or a `Key` orphans that entry in existing presets. The load still succeeds
  and warns; the affected setting falls back to its default.
- Renaming a `Label`, reordering parameters, or adding new ones is always safe.
- Narrowing a `Min`/`Max` is safe: old values are clamped on load, with a warning.
- Reordering an `EnumParam`'s `Options` changes what old indices mean. Presets may store the
  option *name* instead, which survives reordering, but files written before the change still
  hold indices.

## Contract every stage must honour

| Rule | Why |
| --- | --- |
| Values stay in `[0, 1]` | `1.0` maps to 65535 on export. Call `field.Clamp01()` if unsure. |
| `ctx.SeaLevel` is the waterline | Below it is ocean. Do not erode the seabed as if it were land. |
| Sample in normalised space (`x / width`) | A 1024px preview and an 8192px export must be the same map. Sampling in pixel space breaks that. |
| Multiply x by `ctx.Aspect` | Otherwise features stretch horizontally on a 2:1 map. |
| Check `ctx.Cancellation` in long loops | The preview cancels and restarts on every slider drag. |
| Use `ctx.SeedFor("name")` | Keeps the stage deterministic and tied to the master seed. |
| Never leave land sitting on `ctx.SeaLevel` | At that exact value 16-bit rounding decides whether a pixel is land, so the game's coastline stops agreeing with yours. Clamp land to one quantisation step above. |
| Never leave a step at the waterline | The seabed has to *leave* sea level with a shallow gradient and reach depth over a distance, not in a cell. CK3 renders a hard drop as a wall of deep water hard against the beach. See below. |
| Only the generator decides the coastline | A later stage may reshape land as much as it likes but must not move a cell across `SeaLevel` in either direction. Clamp. |

## The shoreline must taper

This is worth stating separately because it is easy to get wrong in a way that looks fine in
the preview and terrible in game.

`ContinentStage` drives the seabed from distance to the coast, and the shape of that curve is
the whole issue. A plain power curve `t^p` with `p < 1` — which is the natural way to write
"drops away fast near shore, flattens in the deep" — puts its *steepest section at t = 0*, so
the first cell of ocean falls off a cliff. Measured on the old defaults that first step was
**898 of 65535** in a single cell, with the shelf reaching full depth a few cells later.

The fix is to smoothstep the biased distance, `smoothstep(t^p)`, which is level at both ends
and does its descending in the middle. Same shelf width, same final depth, first step down to
**114**. The exponent then only chooses where along the shelf the steep part sits.

`Shelf Profile` is floored at **0.5** for a reason: the gradient of `smoothstep(t^p)` at the
shore goes as `t^(2p-1)`, so at `p > 0.5` it leaves the waterline flat, at `p = 0.5` it leaves
at a finite angle, and below that the vertical face comes back. That bound is what makes the
graceful coast a property of the stage rather than of the settings.

`scratchpad`-style check: walk the mean seabed height outwards by whole cells from the coast
and look at the first differences. Any large number at cell 0 is a cliff.
| Honour `ctx.IsPreview` | Cheapen the work when it will not be visible at preview resolution. |

## Resolution flows through the pipeline

The project has a **base resolution**, not a final one. The pipeline starts there and an
`Upscale` stage raises it partway through, so the export size is whatever comes out the end
— `HeightPipeline.OutputSize()`.

The point is that erosion cost scales with cell count. Eroding 2048×1024 and then upscaling
4× to 8192×4096 is roughly 16× cheaper than eroding at 8192×4096, and the drainage structure
survives magnification well.

A stage that changes resolution must override `TransformSize` to match what `Process` does:

```csharp
public override (int Width, int Height) TransformSize(int width, int height)
    => (width * 4, height * 4);
```

The pipeline uses it to compute export dimensions and validate bake caches without running
anything. `ctx.Width` / `ctx.Height` are the *input* dimensions for that stage, which is the
base size only until the first upscale.

Two things to know:

- **Upscaling adds no detail.** It makes existing terrain bigger and smoother. Put a detail
  or second erosion pass after it to restore fine structure at the new scale.
- **It shifts the coastline slightly.** Interpolating across the waterline moved land from
  45.00% to 44.70% in testing. If exact land fraction matters, check it after upscaling.

Previews clamp upscales to `ctx.PreviewLongEdge` — magnifying a preview only to scale it
back down for display costs memory and shows nothing new.

**`ctx.PreviewLongEdge == 0` means no limit.** Always guard the clamp with `> 0`. Zero arrives
two ways: an export run, and the toolbar's `Preview: Full`, which drops the budget so the
preview runs the pipeline at exactly the size the export does. At that setting the preview
stops being an approximation and is bit-identical to the exported field, so the status bar
says so. It is correspondingly slow — a full-resolution preview *is* an export, and at CK3
vanilla size it also builds a 648 MB display bitmap.

Baked stages are still skipped in a full-resolution preview: auto-running erosion on every
slider drag would be unusable no matter what the resolution is. The two compose properly
though — once a stage is baked, a full preview resumes from the cache at full resolution
without resampling it, so `Bake` then `Preview: Full` shows the real eroded terrain.

## Keeping previews interactive

Three caches sit between a slider moving and a picture appearing. They are transparent — every
one is keyed so that a stale hit is impossible — but a new stage has to hold up its end.

| Cache | Scope | Invalidated by |
| --- | --- | --- |
| `PipelineStage.PreviewResult` | One preview-resolution field per stage | Any change to that stage or anything upstream, the preview size, the preview budget, or an upstream bake appearing/disappearing |
| Stage-internal (e.g. `ContinentStage`'s coastline) | The expensive intermediate inside one stage | Every parameter of that stage *except* ones known not to affect the intermediate |
| `PipelineStage.BakedResult` | Full-resolution output of a `RequiresBake` stage | See above |

**Rules a stage must follow for these to be safe:**

- **Never modify the field you are given.** `Process` receives `input`; return a new field or a
  `Clone()`. The pipeline hands out copies of cached fields, but stage-internal caches rely on
  this directly.
- **Never mutate a cached array after publishing it.** Build it, publish the reference, treat it
  as frozen. A bake and a cancelled preview can be inside the same stage object at once, and
  read-only sharing is the whole of the synchronisation.
- **Key intra-stage caches by exclusion, not inclusion** — hash every parameter *except* a named
  set that provably does not affect the cached thing. Then a parameter added later invalidates
  the cache by default, and forgetting to update the list costs a slow preview rather than a
  wrong map.

**Do not sort a field to find one value.** `Selection.Quantile` / `NthSmallest` answer order
statistics in linear time; `Array.Sort` on 2.1M floats costs 250 ms against 20 ms, and this runs
on every preview. `HeightField.Percentile` already routes through it.

Rendering is not the bottleneck and hasn't been since `HeightRenderer` was parallelised — it is
about 2 ms at preview size and under 45 ms at 8 MP. Noise generation and the distance transforms
are where the time goes.

## Expensive stages: `RequiresBake`

Most stages sample in normalised space, so a preview and an export are the same map at
different detail. **Erosion is not like that** — eroding a 1024px preview and an 8192px
export produce genuinely different terrain, so tuning against a downscaled approximation
would mean the export never matches what you approved.

Such stages override `RequiresBake => true`. They then run **only at final resolution, on
demand**, and the result is cached:

```csharp
public override bool RequiresBake => true;
```

What the framework does with that:

| Situation | Behaviour |
| --- | --- |
| Preview, no valid cache | Stage is skipped. It appears in `PipelineResult.SkippedForBake` and the preview shows a `PREVIEW INCOMPLETE` banner. |
| Preview, valid cache | The run **starts** from the cached output, downsampled. Everything upstream is skipped entirely, so previews stay fast. |
| Export, valid cache | Cache is used directly. |
| Export, no valid cache | Stage is computed at final resolution and cached. The user is warned first that it will be slow. |

Caches invalidate themselves. `HeightPipeline.BakeKey` hashes the final resolution, master
seed, sea level, and the `Fingerprint()` of every enabled stage up to and including the
baked one — so changing any upstream parameter marks it `[not baked]` automatically.

Baked output is held at full resolution: about 0.13 GB per stage at 8192×4096, or
0.63 GB at 18432×9216.

### Units inside the erosion stage

`HydraulicErosionStage` works in **relief units**, not the pipeline's 0..1 range — it
multiplies by `Relief Scale` on upload and divides on readback. A CK3 height budget puts a
whole continent inside about 0.4 of the 0..1 range, so raw cell-to-cell gradients are near
zero and the simulation barely moves.

Two consequences, both of which cost real debugging time to find:

- **Terrain-like quantities scale with relief; water-like ones do not.** `Talus Angle` is a
  slope in relief units and must be comparable to actual cell-to-cell slopes (~0.05–0.3 at
  the default). `Depth Damping` is an absolute water depth, roughly
  `Rainfall × Time Step / Evaporation`. Scaling the latter by relief silently damps all
  erosion to nothing.
- **Erosion is gated on discharge, not water depth.** Depth is a bad discriminator: water is
  thinnest on the steep ground where valleys should cut and pools in the flats where they
  should not. Gating on it produces a uniform comb of one-cell grooves instead of a drainage
  hierarchy. `Channel Threshold` sets the discharge below which water cuts nothing and
  instead drops its sediment — which is also what fills valley floors flat.
- **Pick thresholds from measured magnitudes, not intuition.** Set
  `HydraulicErosionStage.DiagnosticsSink` to get discharge and depth percentiles after a run.
  On a typical map discharge runs p50 0.12 / p90 0.66 / p99 1.64 while depth is p50 0.007 —
  two orders of magnitude apart, so a threshold guessed for one is inert for the other.
- **Never clamp protected land to `seaLevel` itself.** River beds then sit exactly on
  `WATERLEVEL`, where whether a pixel reads as land is a coin flip. Clamp to `coastFloor`,
  one 16-bit quantisation step above.

## Where the pipeline starts: a flat continent map

The default first stage is **Continents**, and it answers one question only — *where is land*.
Its output is a hard land/sea mask turned into three flat levels: an abyssal floor, a
continental shelf, and a plateau every land cell sits on at exactly the same height. There is
no fractal relief in it anywhere.

That split is deliberate. When the generator also supplies the height:

- every later stage inherits relief it did not ask for and cannot remove;
- mountains land on hills that exist for no geological reason;
- erosion spends its budget carving artefacts of the coastline generator.

**Base Noise (fractal relief)** is the older one-pass generator and is still registered. Reach
for it when you *want* terrain to inherit the continent noise — it needs no distance transform,
and the rolling plains it produces already give water somewhere to run before any mountain
stage exists. Continents leaves that job to the stages after it.

Do not confuse it with **Base Relief**, which is under `Terrain`, not `Generate`. Base Noise
*replaces* the generator and decides the coastline; Base Relief runs after one and only textures
the ground it was handed.

Practical consequences of starting flat:

| | |
| --- | --- |
| Land fraction is exact | Settled by percentile threshold on the mask, before any height exists, so it cannot drift when you retune the elevation profile. Cleanup then moves it by a fraction of a percent. |
| Speckle has to go | Thresholded fBm always leaves single-cell islands and pinholes. A height curve used to hide them; a flat plateau does not. `Minimum Feature Size` opens then closes the mask to delete them. |
| `Follow Terrain` stops working | Every land cell is the same height, so elevation cannot discriminate. `RidgeStage` grew a `Follow Inland` control for this — see below. |
| Ground nothing selects stays literally flat | Ridges raises the belts it picks and Hills fills the flats it finds, and what neither claims keeps the plateau value exactly. `BaseReliefStage` exists for that residue. |

### Base Relief is the ground layer, not a second hill pass

`BaseReliefStage` runs directly after the generator, underneath everything else, and adds
broad zero-mean undulation to **all** land unconditionally at a fraction of `HillStage`'s
amplitude. The two are easy to confuse and the difference is the whole point:

| | `HillStage` | `BaseReliefStage` |
| --- | --- | --- |
| Where | Only flat ground, gated on local slope, varied by region | Everywhere, no gate |
| Amplitude | `0.12` default — a landform | `0.025` default — the absence of flatness |
| Reads as | Downs and river country | Nothing in particular, which is correct |

Measured on the default pipeline at 2048×1024, the plateau puts **86.2% of land cells on one
identical 16-bit value**; with Base Relief in front of Ridges that falls to **0.08%**, land
fraction is unchanged to three decimals, and no cell crosses the waterline in either
direction. Land slope p50 goes 0.00 → 0.75, well under the `Slope Limit` of 4, so the hill
pass still applies everywhere it did before.

Two things it must not do, both handled in the stage:

- **Rumple the coast.** The coastal ramp spends the whole land range over a few thousandths
  of the map, so uniform relief on it wrecks the taper `ContinentStage` built. `Shore Fade`
  scales amplitude by height above the waterline, which costs no distance transform and is
  inert inland — on a flat plateau every interior cell is equally far above sea. The measured
  ring-by-ring coastal profile moves by under 40 of 65535.
- **Move a cell across `SeaLevel`.** A zero-mean field pushes shallow land under and lifts
  shallow seabed out. `TerrainNoise.LandFloor` caps the descent and `TerrainNoise.SeabedCeiling`
  — its mirror image, added for this — caps the lift, so each side compresses near the
  waterline instead of clamping flat against it.

## Starting from an existing heightmap

**Import Heightmap** is the other generator: it reads an image off disk and hands it to the
rest of the pipeline as an ordinary heightfield, so everything downstream applies to it. Put
Ridges after it to raise mountains on a hand-drawn continent, or erosion to cut drainage into
a real-world DEM.

Two things about it are worth knowing.

**16-bit PNG is read by our own decoder.** GDI+ will open one and hand back 8 bits, which
quantises a heightmap to 256 levels and terraces every gentle slope in it — the same reason
`Png16` exists for writing. `Png16.ReadGrayscale` covers greyscale, RGB, palette and the alpha
variants at every bit depth, but not Adam7 interlacing, which it rejects with a clear message.
Other formats go through GDI+, which is fine because they are 8-bit anyway. Use `Smoothing` to
dissolve the terracing an 8-bit source arrives with.

**The vertical datum is the real work.** A heightmap only means anything relative to its own
waterline, and every stage here measures against `ctx.SeaLevel` to decide what is land, what
may be eroded, and where mountains can grow. An image whose sea sits at 0.5 — or at 0, which
is what most terrain exporters produce — imports as a map that is entirely land or entirely
ocean while looking perfectly correct on screen. `Align Waterline` rebases the source onto the
project's waterline and scales the two sides of it **separately**, which is what keeps the
coastline exactly where the source put it: a single linear map cannot both land the coast on
`SeaLevel` and use the height budget sensibly, because CK3 spends about a twentieth of the
range below the waterline and almost every other source spends far more.

## The shallows are a rendering problem

CK3 decides what is sea by comparing against WATERLEVEL, but it *shades* water by depth. Seabed
a hundred units under the plane is legally ocean and draws as wet ground, terrain texture
showing straight through — a muddy apron ringing every landmass that is neither usable land nor
recognisable water.

So the seabed has to cross the shallow zone **fast** and only then take its time. `Core/Shoreline.cs`
is that profile, in two segments: a short **shore drop** that falls away immediately and levels
off once it is properly underwater, then the **shelf** carrying the rest of the way to the
abyssal floor. They meet with matching zero gradients, so the join is invisible.

Two mistakes are easy here and both have been made in this file's history:

- **A power curve like `t^0.6` has an infinite gradient at the waterline.** It drops ~900 of
  65535 in the first cell and puts a wall of deep water against the beach. Fast is not vertical
  — the shore drop's gradient at the coast is `2 * depth / width`, steep but finite and
  directly controllable.
- **Smoothstep across the whole shelf has the opposite failure.** It leaves the seabed *level*
  at the waterline, so it lingers a few hundred units down for a long way out, which is the
  muddy apron itself. Being smooth at the coastline is not the goal; being smooth while getting
  out of the shallows quickly is.

Judge a change here by measuring the **apron**, not by the curve's shape: what fraction of sea
sits within one 0-255 step (257 of 65535) of the plane. Under a percent is fine; several
percent shows up in game. Note that per-cell steps are not the metric — the profile is defined
in normalised units, so at 1024px the whole drop lands in two cells and a large step there is
correct. The property to check is that the step *shrinks with resolution*, which is what
separates a steep curve from a discontinuity.

**Coastal Depth** (`ShorelineStage`) enforces the same profile on anything that reintroduces
shallows — an imported heightmap authored for another renderer, or hydraulic erosion, which
deposits its sediment wherever the water slows down. It only ever pushes the seabed *down*, and
only where it is too shallow for its distance offshore, so existing trenches survive untouched
and the coastline it is given is the coastline it returns.

## Distance to the coast

`Core/DistanceField.cs` is an exact Euclidean distance transform (Felzenszwalb &
Huttenlocher's separable lower-envelope method): linear in cell count, and independent of how
far the distances reach. That last property is why it is not a chamfer mask — the useful
signal here spans the hundreds of cells between a continental interior and its shore, which is
exactly the range an approximation drifts over.

`DistanceField.ToCoast(field, seaLevel)` is the form stages should use. It returns **normalised**
units, where 1.0 is the map height, positive on land and negative at sea, so a 1024px preview
and an 8192px export give the same coastal plain rather than the same number of pixels.

Two things about it that cost debugging time:

- **It measures to the boundary, not to the nearest opposite cell.** The raw transform puts
  the nearest opposite cell at distance 1, so nothing ever reads 0 and the coastline falls in
  the half-cell gap. `Signed` subtracts half a cell from each side to put the zero there.
  Without that, thresholding at ±r erodes r rings but dilates only r−1, and every cleanup pass
  silently eats a ring off every coast.
- **Erode and dilate must break ties oppositely** — dilate `>=`, erode `>`. With both strict, a
  radius of 7.5 on a square grid, where a distance of exactly 8.0 is achievable, grows 7 rings
  and shrinks back 8.

**Do not drive smooth, otherwise-flat terrain from it directly.** A distance field has creases
along the medial axis of the coastline, and anything that inherits them shows straight-edged
facets the moment hillshading touches it. This is why `RidgeStage` gates *uplift* on inland
distance but never `Basin Depth`: on uplift the creases hide inside the ridge noise, whereas on
flat plains they would be the only thing shaping the surface.

## Height budget

CK3 spends very little of the 16-bit range below the waterline. The defaults reflect this:

- sea level `0.075` → 4915 / 65535 (a dark grey)
- deep ocean → `0.0` (pure black)
- base noise peaks at `0.45`, leaving headroom for mountain and detail passes

Set `WATERLEVEL` in `common/defines/00_defines.txt` to match the sea level shown in the
Project panel.
