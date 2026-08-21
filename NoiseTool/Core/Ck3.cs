namespace NoiseTesting.Core
{
    /// <summary>
    /// The fixed values CK3 reads a heightmap against.
    ///
    /// None of these are ours to choose. The waterline in particular is a property of the game,
    /// not of the map: the province partition, the coastline snapping and the sea-floor shelf are
    /// all derived against it downstream, so a heightmap whose sea level sits anywhere else has a
    /// coastline that disagrees with the one the game draws.
    /// </summary>
    public static class Ck3
    {
        /// <summary>
        /// CK3's water plane on the documented 0-255 scale, from
        /// <c>WATERLEVEL = 3 ### 0.06 in 0-1, 19 in 0-255</c> in common/defines/00_defines.txt.
        ///
        /// The two halves of that comment disagree — 0.06 x 255 is 15.3, not 19 — and 19 is the
        /// one that holds, verified against vanilla's own heightmap.png.
        /// </summary>
        public const int WaterLevel255 = 19;

        /// <summary>
        /// One whole 0-255 step in 16-bit terms. 255 * 257 == 65535 exactly, so a 0-255 value
        /// converts to 16-bit with no rounding at all.
        /// </summary>
        public const int Step255 = 257;

        /// <summary>The water plane in the 16-bit scale the PNG is actually written in.</summary>
        public const int WaterLevel16 = WaterLevel255 * Step255;   // 4883

        /// <summary>
        /// The water plane on this pipeline's normalised 0..1 scale.
        ///
        /// Written as the division rather than as a decimal so it is exact by construction:
        /// 19/255 is 0.074509803921..., and any literal short enough to type lands on the wrong
        /// side of <see cref="WaterLevel16"/> once multiplied back up by 65535.
        /// </summary>
        public const float SeaLevelNormalised = (float)WaterLevel255 / 255f;

        /// <summary>Lowest value that still counts as land: one 0-255 step above the plane.</summary>
        public const int FirstLandStep16 = WaterLevel16 + Step255;   // 5140

        /// <summary>Whether a normalised height would export as land rather than sea.</summary>
        public static bool IsLand(float normalised)
            => (int)MathF.Round(normalised * 65535f) > WaterLevel16;
    }
}
