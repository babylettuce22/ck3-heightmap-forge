using NoiseTool.Core;

namespace NoiseTool.Stages
{
    /// <summary>
    /// Noise shaping shared by the terrain stages. Nothing here knows about heightfields or
    /// parameters — these are the sampling primitives the stages are built out of.
    /// </summary>
    internal static class TerrainNoise
    {
        /// <summary>
        /// fBm where every octave is displaced by its own warp lookup.
        ///
        /// The displacement is applied in the octave's local coordinate space, so a warp
        /// strength of 0.4 always means "shifted by 0.4 of this octave's wavelength" whether
        /// that octave describes a continent or a headland. A single pre-warp of the input
        /// coordinate instead shifts fine octaves by many wavelengths, which shears them into
        /// the parallel streaks that give procedural terrain its combed, unnatural look.
        /// </summary>
        public static float WarpedFbm(
            SimplexNoise noise, SimplexNoise warpX, SimplexNoise warpY,
            float x, float y,
            int octaves, float lacunarity, float gain,
            float warpAmount, float warpRelFreq, int warpOctaves)
        {
            float sum = 0f, amp = 1f, norm = 0f;
            float fx = x, fy = y;

            for (int o = 0; o < octaves; o++)
            {
                float px = fx, py = fy;

                if (warpAmount > 0f)
                {
                    float wx = fx * warpRelFreq;
                    float wy = fy * warpRelFreq;
                    float dx = warpOctaves > 1
                        ? warpX.Fbm(wx, wy, warpOctaves, 2.03f, 0.5f)
                        : warpX.Sample(wx, wy);
                    float dy = warpOctaves > 1
                        ? warpY.Fbm(wx + 5.2f, wy + 1.3f, warpOctaves, 2.03f, 0.5f)
                        : warpY.Sample(wx + 5.2f, wy + 1.3f);
                    px += dx * warpAmount;
                    py += dy * warpAmount;
                }

                sum += noise.Sample(px, py) * amp;
                norm += amp;

                amp *= gain;
                fx = fx * lacunarity + 137.13f;
                fy = fy * lacunarity + 91.71f;
            }

            return norm > 0f ? sum / norm : 0f;
        }

        /// <summary>
        /// Ridged multifractal with per-octave domain warping. Output is roughly 0..1 with
        /// crests at 1. Warping each octave in its own coordinate space keeps crest lines
        /// curved without shearing the fine detail into parallel streaks.
        /// </summary>
        public static float WarpedRidged(
            SimplexNoise noise, SimplexNoise warpX, SimplexNoise warpY,
            float x, float y, int octaves, float lacunarity, float gain,
            float warpAmount, float warpRelFreq)
        {
            float sum = 0f, amp = 1f, norm = 0f, fx = x, fy = y;

            for (int o = 0; o < octaves; o++)
            {
                float px = fx, py = fy;
                if (warpAmount > 0f)
                {
                    px += warpX.Sample(fx * warpRelFreq, fy * warpRelFreq) * warpAmount;
                    py += warpY.Sample(fx * warpRelFreq + 5.2f, fy * warpRelFreq + 1.3f) * warpAmount;
                }

                float v = 1f - MathF.Abs(noise.Sample(px, py));
                v *= v;

                sum += v * amp;
                norm += amp;

                amp *= gain;
                fx = fx * lacunarity + 137.13f;
                fy = fy * lacunarity + 91.71f;
            }

            return norm > 0f ? Math.Clamp(sum / norm, 0f, 1f) : 0f;
        }

        /// <summary>0 in the map interior, ramping smoothly to 1 at the selected borders.</summary>
        public static float EdgeFalloff(float nx, float ny, int mode, float margin)
        {
            margin = MathF.Max(margin, 1e-4f);
            float dx = MathF.Min(nx, 1f - nx);
            float dy = MathF.Min(ny, 1f - ny);

            float d = mode switch
            {
                1 => MathF.Min(dx, dy),  // all sides
                2 => dx,                 // left / right
                3 => dy,                 // top / bottom
                _ => 1f,
            };

            if (d >= margin) return 0f;
            float t = 1f - d / margin;
            return t * t * (3f - 2f * t);
        }

        /// <summary>
        /// Fraction of its height above the waterline that land always keeps, however much a
        /// stage wants to remove.
        /// </summary>
        private const float KeepAboveWater = 0.35f;

        /// <summary>
        /// Lowest value a stage may push a piece of land to, given where that land started.
        ///
        /// Stages that lower ground — a basin term, the trough half of a hill field — meet a
        /// problem near the shore they never meet inland: there is almost no headroom. The
        /// coast ramps up from the waterline over a short distance, so a cell a few steps in
        /// may sit only a few hundred 16-bit units above sea. Subtracting a flat amount drives
        /// it under, a clamp at the waterline catches it, and what comes out is a band of
        /// dead-level ground ringing every landmass: a dark rim biting into the coast on the
        /// heightmap, and terrain that ends in a step into the sea in game.
        ///
        /// Capping the removal at a fraction of what the cell holds above the waterline fixes
        /// that without touching the interior — inland the cap sits far below anything a stage
        /// subtracts, so nothing changes, while near the shore the ramp is compressed instead
        /// of flattened. The result stays monotonic in the input height, which is precisely
        /// what keeps the coast a ramp rather than a plateau at sea level.
        /// </summary>
        public static float LandFloor(float height, float sea)
        {
            float above = height - sea;
            if (above <= 0f) return height;
            return sea + MathF.Max(above * KeepAboveWater, 1f / 65535f);
        }

        /// <summary>
        /// <see cref="LandFloor"/> reflected: the highest value a stage may raise a piece of
        /// seabed to, given how deep that seabed started.
        ///
        /// The failure it prevents is the same one upside down. A stage that lifts the floor —
        /// the crest half of a zero-mean field, a deposition pass — meets no headroom in the
        /// shallows, so a flat clamp at the waterline turns the first cells offshore into a
        /// dead-level shelf hard against the beach. That is exactly the apron CK3 draws as wet
        /// ground with the terrain texture showing through. Capping the lift at a share of the
        /// cell's existing depth keeps the profile monotonic, so the shore drop stays a drop.
        /// </summary>
        public static float SeabedCeiling(float height, float sea)
        {
            float below = sea - height;
            if (below <= 0f) return height;
            return sea - MathF.Max(below * KeepAboveWater, 1f / 65535f);
        }

        /// <summary>
        /// A cap that rounds off instead of cutting: heights below <c>ceiling - knee</c> pass
        /// through, and above it they approach <paramref name="ceiling"/> exponentially without
        /// reaching it. Continuous in value and slope, and monotonic, so a crest pushed well past
        /// the cap still stands a little above one that only just met it.
        ///
        /// A hard clamp turns every overshooting crest into a dead-level summit at exactly the
        /// ceiling, and on a heightmap those read as snowfields with no shading at all.
        /// </summary>
        public static float SoftCeiling(float v, float ceiling, float knee)
        {
            float start = ceiling - knee;
            if (v <= start) return v;
            return start + knee * (1f - MathF.Exp(-(v - start) / knee));
        }

        public static float Smoothstep(float edge0, float edge1, float v)
        {
            float t = Math.Clamp((v - edge0) / MathF.Max(edge1 - edge0, 1e-6f), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        /// <summary>Smoothstep of a ratio that is already meant to run 0..1.</summary>
        public static float SmoothRamp(float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return t * t * (3f - 2f * t);
        }
    }
}
