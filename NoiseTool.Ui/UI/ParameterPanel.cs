using NoiseTool.Pipeline;

namespace NoiseTool.UI
{
    /// <summary>
    /// Builds an editor UI from a stage's declared parameters.
    /// No stage ever has to write WinForms code to get controls.
    /// </summary>
    public sealed class ParameterPanel : Panel
    {
        private readonly ToolTip _tips = new() { AutoPopDelay = 15000, InitialDelay = 400 };
        private ParamSet? _params;
        private bool _suppress;

        public ParameterPanel()
        {
            AutoScroll = true;
            Padding = Pad(8, 6, 8, 12);
        }

        // Sizes below are written for 96 DPI. The host runs DPI-aware, so fonts grow on a scaled
        // display while a bare pixel count would not, and the text would clip; these scale them.
        private int S(int logical) => (int)Math.Round(logical * DeviceDpi / 96.0);

        private Padding Pad(int left, int top, int right, int bottom) => new(S(left), S(top), S(right), S(bottom));

        public void Bind(PipelineStage? stage)
        {
            // Building the controls sets their initial values; don't let that write
            // back into the ParamSet and kick off a regeneration.
            _suppress = true;
            try { BindCore(stage); }
            finally { _suppress = false; }
        }

        private void BindCore(PipelineStage? stage)
        {
            SuspendLayout();
            Controls.Clear();
            _params = stage?.Params;

            if (stage is null)
            {
                Controls.Add(new Label
                {
                    Text = "Select a stage to edit its settings.",
                    ForeColor = UiStyle.DimText,
                    AutoSize = true,
                    Location = new Point(S(10), S(10)),
                });
                ResumeLayout();
                return;
            }

            var table = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                GrowStyle = TableLayoutPanelGrowStyle.AddRows,
                Padding = new Padding(0, 0, SystemInformation.VerticalScrollBarWidth + S(4), 0),
            };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42f));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58f));

            if (!string.IsNullOrEmpty(stage.Description))
            {
                var desc = new Label
                {
                    Text = stage.Description,
                    ForeColor = UiStyle.DimText,
                    AutoSize = true,
                    MaximumSize = new Size(S(320), 0),
                    Margin = Pad(2, 2, 2, 10),
                };
                table.Controls.Add(desc);
                table.SetColumnSpan(desc, 2);
            }

            string? currentGroup = null;
            foreach (var def in stage.Params.Definitions)
            {
                if (def.Group != currentGroup)
                {
                    currentGroup = def.Group;
                    var header = new Label
                    {
                        Text = currentGroup.ToUpperInvariant(),
                        Font = new Font(Font.FontFamily, 7.5f, FontStyle.Bold),
                        ForeColor = UiStyle.GroupHeader,
                        AutoSize = true,
                        Margin = Pad(2, 12, 2, 2),
                    };
                    table.Controls.Add(header);
                    table.SetColumnSpan(header, 2);
                }

                var label = new Label
                {
                    Text = def.Label,
                    AutoSize = true,
                    Anchor = AnchorStyles.Left,
                    Margin = Pad(4, 7, 4, 4),
                };
                if (!string.IsNullOrEmpty(def.Tooltip)) _tips.SetToolTip(label, def.Tooltip);

                Control editor = BuildEditor(def);
                editor.Margin = Pad(2, 3, 2, 3);
                if (!string.IsNullOrEmpty(def.Tooltip)) _tips.SetToolTip(editor, def.Tooltip);

                table.Controls.Add(label);
                table.Controls.Add(editor);
            }

            Controls.Add(table);
            ResumeLayout();
        }

        private Control BuildEditor(StageParam def) => def switch
        {
            FloatParam f => BuildFloat(f, _params!.GetFloat(f.Key)),
            IntParam i => BuildInt(i, _params!.GetInt(i.Key)),
            BoolParam b => BuildBool(b, _params!.GetBool(b.Key)),
            EnumParam e => BuildEnum(e, _params!.GetInt(e.Key)),
            SeedParam s => BuildSeed(s, _params!.GetInt(s.Key)),
            FileParam f => BuildFile(f, _params!.GetString(f.Key)),
            _ => new Label { Text = "(unsupported)" },
        };

        private Control BuildFile(FileParam def, string current)
        {
            var host = new Panel { Height = S(26), Dock = DockStyle.Fill };

            var browse = new Button
            {
                Text = "…",
                Dock = DockStyle.Right,
                Width = S(30),
                FlatStyle = FlatStyle.System,
            };

            var box = new TextBox { Dock = DockStyle.Fill, Text = current };

            // Committing on every keystroke would kick off a load per character typed.
            box.Leave += (_, _) => Commit(def.Key, box.Text.Trim());
            box.KeyDown += (_, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                Commit(def.Key, box.Text.Trim());
                e.SuppressKeyPress = true;
            };

            browse.Click += (_, _) =>
            {
                using var dlg = new OpenFileDialog { Filter = def.Filter, CheckFileExists = true };
                if (!string.IsNullOrWhiteSpace(box.Text))
                {
                    try { dlg.InitialDirectory = Path.GetDirectoryName(box.Text); } catch { /* bad path */ }
                }
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                box.Text = dlg.FileName;
                Commit(def.Key, dlg.FileName);
            };

            _tips.SetToolTip(browse, "Browse…");
            host.Controls.Add(box);
            host.Controls.Add(browse);
            return host;
        }

        private Control BuildFloat(FloatParam def, float current)
        {
            const int Ticks = 1000;
            var host = new Panel { Height = S(26), Dock = DockStyle.Fill, AutoSize = false };
            current = Math.Clamp(current, def.Min, def.Max);

            var num = new NumericUpDown
            {
                Dock = DockStyle.Right,
                Width = S(68),
                DecimalPlaces = def.Decimals,
                Minimum = (decimal)def.Min,
                Maximum = (decimal)def.Max,
                Increment = (decimal)Math.Max((def.Max - def.Min) / 100f, MathF.Pow(10, -def.Decimals)),
                Value = (decimal)current,
            };

            var slider = new TrackBar
            {
                Dock = DockStyle.Fill,
                Minimum = 0,
                Maximum = Ticks,
                TickStyle = TickStyle.None,
                Value = ToTick(current),
            };

            int ToTick(float v) => Math.Clamp((int)MathF.Round((v - def.Min) / (def.Max - def.Min) * Ticks), 0, Ticks);
            float FromTick(int t) => def.Min + (def.Max - def.Min) * t / Ticks;

            bool inner = false;
            slider.ValueChanged += (_, _) =>
            {
                if (inner) return;
                inner = true;
                float v = FromTick(slider.Value);
                num.Value = (decimal)Math.Clamp(v, def.Min, def.Max);
                Commit(def.Key, v);
                inner = false;
            };
            num.ValueChanged += (_, _) =>
            {
                if (inner) return;
                inner = true;
                float v = (float)num.Value;
                slider.Value = ToTick(v);
                Commit(def.Key, v);
                inner = false;
            };

            host.Controls.Add(slider);
            host.Controls.Add(num);
            return host;
        }

        private Control BuildInt(IntParam def, int current)
        {
            var num = new NumericUpDown
            {
                Dock = DockStyle.Left,
                Width = S(68),
                Minimum = def.Min,
                Maximum = def.Max,
                Value = Math.Clamp(current, def.Min, def.Max),
            };
            num.ValueChanged += (_, _) => Commit(def.Key, (int)num.Value);

            var host = new Panel { Height = S(26), Dock = DockStyle.Fill };
            host.Controls.Add(num);
            return host;
        }

        private Control BuildBool(BoolParam def, bool current)
        {
            var box = new CheckBox
            {
                Checked = current,
                AutoSize = true,
                Text = string.Empty,
            };
            box.CheckedChanged += (_, _) => Commit(def.Key, box.Checked);
            return box;
        }

        private Control BuildEnum(EnumParam def, int current)
        {
            var combo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Dock = DockStyle.Fill,
            };
            combo.Items.AddRange(def.Options);
            combo.SelectedIndex = Math.Clamp(current, 0, def.Options.Length - 1);
            combo.SelectedIndexChanged += (_, _) => Commit(def.Key, combo.SelectedIndex);

            var host = new Panel { Height = S(26), Dock = DockStyle.Fill };
            host.Controls.Add(combo);
            return host;
        }

        private Control BuildSeed(SeedParam def, int current)
        {
            var host = new Panel { Height = S(26), Dock = DockStyle.Fill };

            var dice = new Button
            {
                Text = "\U0001F3B2",
                Dock = DockStyle.Right,
                Width = S(32),
                FlatStyle = FlatStyle.System,
            };

            var num = new NumericUpDown
            {
                Dock = DockStyle.Fill,
                Minimum = int.MinValue,
                Maximum = int.MaxValue,
                Value = current,
            };

            num.ValueChanged += (_, _) => Commit(def.Key, (int)num.Value);
            dice.Click += (_, _) => num.Value = Random.Shared.Next(int.MinValue, int.MaxValue);

            _tips.SetToolTip(dice, "Randomise");
            host.Controls.Add(num);
            host.Controls.Add(dice);
            return host;
        }

        private void Commit(string key, object value)
        {
            if (_suppress || _params is null) return;
            _params.Set(key, value);
        }
    }
}
