using System.Windows.Forms.VisualStyles;

namespace NoiseTesting.UI
{
    /// <summary>
    /// A <see cref="CheckedListBox"/> that only toggles when the checkbox itself is clicked.
    ///
    /// The stock control toggles on a click anywhere in the row, so selecting a stage to edit
    /// its settings also enables or disables it — which silently changes the terrain every
    /// time you switch pages. Here, clicking the name selects; only the box toggles.
    /// Space still toggles the selected item.
    /// </summary>
    public sealed class StageListBox : CheckedListBox
    {
        private bool _downOnCheckBox;
        private bool _fromKeyboard;
        private bool _programmatic;

        public StageListBox()
        {
            CheckOnClick = true;
            IntegralHeight = false;
        }

        /// <summary>
        /// Sets check state from code, bypassing the click filter. Rebuilding the list uses
        /// this — otherwise every repopulate would be rejected as "not a checkbox click".
        /// </summary>
        public void SetItemCheckedProgrammatic(int index, bool value)
        {
            _programmatic = true;
            try { SetItemChecked(index, value); }
            finally { _programmatic = false; }
        }

        /// <summary>
        /// Records whether the press landed on the glyph. Which later phase actually performs
        /// the toggle — mouse-up, click, or a reflected notification — is an implementation
        /// detail of the base control, so the decision is taken here and simply consulted
        /// later rather than being recomputed at toggle time.
        /// </summary>
        protected override void OnMouseDown(MouseEventArgs e)
        {
            _downOnCheckBox = e.Button == MouseButtons.Left && IsOverCheckBox(e.Location);
            base.OnMouseDown(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            _fromKeyboard = e.KeyCode == Keys.Space;
            try { base.OnKeyDown(e); }
            finally { _fromKeyboard = false; }
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            _fromKeyboard = e.KeyChar == ' ';
            try { base.OnKeyPress(e); }
            finally { _fromKeyboard = false; }
        }

        protected override void OnItemCheck(ItemCheckEventArgs e)
        {
            if (!_programmatic && !_downOnCheckBox && !_fromKeyboard)
            {
                // Leaving the value untouched and not calling base means the control keeps
                // the old state and no subscriber ever sees a change.
                e.NewValue = e.CurrentValue;
                return;
            }
            base.OnItemCheck(e);
        }

        private bool IsOverCheckBox(Point p)
        {
            int index = IndexFromPoint(p);
            if (index == NoMatches) return false;

            var bounds = GetItemRectangle(index);
            if (!bounds.Contains(p)) return false;

            return p.X <= bounds.Left + CheckBoxHitWidth();
        }

        /// <summary>Width of the glyph area at the left of a row, plus a little slack.</summary>
        private int CheckBoxHitWidth()
        {
            try
            {
                using var g = CreateGraphics();
                return CheckBoxRenderer.GetGlyphSize(g, CheckBoxState.UncheckedNormal).Width + 6;
            }
            catch (Exception)
            {
                // Visual styles unavailable; fall back to the classic 13px glyph, DPI-scaled.
                return (int)(13 * DeviceDpi / 96f) + 6;
            }
        }
    }
}
