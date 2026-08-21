namespace NoiseTool.UI
{
    /// <summary>
    /// The few colours the shared controls pick themselves. A host with its own theme sets
    /// these once at startup so the parameter editor blends into it instead of looking bolted on.
    /// </summary>
    public static class UiStyle
    {
        /// <summary>Secondary text: stage descriptions, the "select a stage" hint.</summary>
        public static Color DimText { get; set; } = SystemColors.GrayText;

        /// <summary>The small upper-case parameter group captions.</summary>
        public static Color GroupHeader { get; set; } = Color.FromArgb(90, 110, 150);
    }
}
