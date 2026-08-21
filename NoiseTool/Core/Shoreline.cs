namespace NoiseTesting.Core
{
    /// <summary>
    /// The shape of the seabed as it leaves the shore.
    ///
    /// This is a rendering problem before it is a terrain problem. CK3 decides what is sea by
    /// comparing the heightmap against WATERLEVEL, but it shades water by <i>depth</i>: a cell
    /// a hundred units under the plane is legally ocean and draws as wet ground, with the
    /// terrain texture reading straight through it. Any profile that lingers near the waterline
    /// therefore produces a broad muddy apron around every landmass — surfaced ground that the
    /// game nevertheless treats as sea, so nothing can be built on it and it does not look like
    /// water either.
    ///
    /// The fix is not a steeper shelf overall; the deep water is fine. It is that the seabed has
    /// to cross the shallow zone <i>fast</i> and then take its time. Hence two segments:
    ///
    ///   * a short <b>shore drop</b> that falls away immediately and flattens as it reaches a
    ///     depth the water shader reads as water;
    ///   * the <b>shelf</b> proper, which carries the rest of the way down to the abyssal floor
    ///     and lands on it smoothly.
    ///
    /// They meet with matching zero gradients, so the join is invisible, and the whole curve
    /// has a finite slope at the coastline — the earlier failure was a power curve whose
    /// gradient was infinite exactly at the waterline, which dropped ~900 units in a single
    /// cell and put a wall of deep water against the beach. Fast is not the same as vertical.
    /// </summary>
    public static class Shoreline
    {
        /// <summary>
        /// How far below the waterline the seabed sits at <paramref name="distance"/> offshore,
        /// as a fraction of the whole waterline-to-floor budget. 0 at the coast, 1 at the
        /// shelf edge.
        ///
        /// All distances are in normalised map-height units, so the profile is the same shape
        /// on a preview and on an export.
        /// </summary>
        public static float DepthFraction(float distance, float dropWidth, float dropDepth, float shelfWidth)
        {
            if (distance <= 0f) return 0f;

            dropWidth = MathF.Max(dropWidth, 1e-6f);
            dropDepth = Math.Clamp(dropDepth, 0.02f, 1f);

            // The shelf has to extend past the drop, or the second segment has no room.
            shelfWidth = MathF.Max(shelfWidth, dropWidth * 1.0001f);

            if (distance <= dropWidth)
            {
                // Ease-out quadratic: steepest at the shore, level where it hands over.
                // Its gradient at the coast is 2 * dropDepth / dropWidth — steep, but finite
                // and directly controllable, which a power curve's is not.
                float a = distance / dropWidth;
                float inv = 1f - a;
                return dropDepth * (1f - inv * inv);
            }

            float b = Math.Clamp((distance - dropWidth) / (shelfWidth - dropWidth), 0f, 1f);
            return dropDepth + (1f - dropDepth) * (b * b * (3f - 2f * b));
        }

        /// <summary>
        /// Seabed height at a given distance offshore, given the waterline and the floor.
        /// </summary>
        public static float Height(
            float distance, float sea, float floor,
            float dropWidth, float dropDepth, float shelfWidth)
            => sea - (sea - floor) * DepthFraction(distance, dropWidth, dropDepth, shelfWidth);
    }
}
