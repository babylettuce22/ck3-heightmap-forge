using NoiseTool.Core;
using NoiseTool.Pipeline;
using NoiseTool.Stages;
using NoiseTool.UI;

namespace NoiseTool
{
    public sealed class MainForm : Form
    {
        private readonly HeightPipeline _pipeline = new();

        private readonly StageListBox _stageList = new();
        private readonly ParameterPanel _paramPanel = new();
        private readonly PreviewControl _preview = new();

        private readonly ToolStripComboBox _renderMode = new();
        private readonly ToolStripComboBox _previewRes = new();
        private readonly ToolStripButton _autoUpdate = new();
        private readonly ToolStripStatusLabel _status = new();
        private readonly ToolStripProgressBar _progress = new();

        private readonly NumericUpDown _baseWidth = new();
        private readonly NumericUpDown _baseHeight = new();
        private readonly ComboBox _resPreset = new();
        private readonly NumericUpDown _masterSeed = new();
        private readonly NumericUpDown _seaLevel = new();
        private readonly Label _resInfo = new();

        private readonly Button _bake = new();

        // Debounce is adaptive: see AdaptDebounce. Starts pessimistic and settles on whatever
        // the pipeline actually costs.
        private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 160 };
        private CancellationTokenSource? _previewCts;
        private CancellationTokenSource? _redrawCts;
        private HeightField? _lastField;
        private bool _loading = true;
        private bool _baking;
        private string _bakeSignature = "";

        // Base resolution the pipeline starts at, not the export size. An Upscale stage
        // multiplies up to the CK3 target — 2048x1024 with a 9x upscale reaches vanilla's
        // 18432x9216, and 2048x1024 with 4x reaches 8192x4096.
        private static readonly (string Label, int W, int H)[] Presets =
        {
            ("2048 x 1024  (fast erosion)", 2048, 1024),
            ("1024 x 512  (very fast)", 1024, 512),
            ("3072 x 1536", 3072, 1536),
            ("4096 x 2048", 4096, 2048),
            ("2048 x 2048  (square)", 2048, 2048),
            ("4608 x 2304  (quarter vanilla, 4x -> vanilla)", 4608, 2304),
            ("9216 x 4608  (half vanilla, 2x -> vanilla)", 9216, 4608),
            ("8192 x 4096  (no upscale)", 8192, 4096),
            ("18432 x 9216  (CK3 vanilla, no upscale)", 18432, 9216),
            ("Custom", 0, 0),
        };

        /// <summary>
        /// Longest edge the preview generates at. 0 means no limit — the preview runs the
        /// pipeline at exactly the size the export would, Upscale stages included, so what is
        /// on screen is the export rather than a scaled-down stand-in for it.
        /// </summary>
        private static readonly (string Label, int LongEdge)[] PreviewSizes =
        {
            ("512 px", 512),
            ("768 px", 768),
            ("1024 px", 1024),
            ("1536 px", 1536),
            ("2048 px", 2048),
            ("3072 px", 3072),
            ("4096 px", 4096),
            ("6144 px", 6144),
            ("8192 px", 8192),
            ("Full", 0),
        };

        public MainForm()
        {
            Text = "CK3 Heightmap Forge";
            ClientSize = new Size(1420, 860);
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(1000, 640);
            Font = new Font("Segoe UI", 9f);

            BuildUi();

            // Stage defaults throughout match the vanilla-size preset that produced good output,
            // so the app opens on a known-good map rather than on untuned starting values.
            _pipeline.Add(new ContinentStage());
            // Base Relief sits directly on the generator's plateau, underneath everything else,
            // so the ground the mountain and hill passes leave alone still has a surface.
            _pipeline.Add(new BaseReliefStage());
            _pipeline.Add(new RidgeStage());
            _pipeline.Add(new HillStage());
            _pipeline.Add(new ContrastStage());

            // Hydraulic Erosion is deliberately not in the default pipeline for the prerelease.
            // It still works and is still available from Add > Erode, but its results need more
            // tuning before it is something a new user should meet first. When it returns it
            // belongs here, before Upscale, so it runs at base resolution.
            //_pipeline.Add(new HydraulicErosionStage());

            // Coastal Depth is likewise not in the default pipeline: the preset this is drawn
            // from does not use it. Add > Terrain still has it, and it is worth adding back if
            // CK3's shallow water reads wrong around the coasts.
            //_pipeline.Add(new ShorelineStage());

            _pipeline.Add(new UpscaleStage());
            _pipeline.Changed += (_, _) => QueuePreview();

            _debounce.Tick += (_, _) => { _debounce.Stop(); _ = RunPreviewAsync(); };
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            // CheckedListBox silently drops check state for items added before its handle
            // exists, which would leave every stage looking disabled. Populate it here.
            RefreshStageList();
            if (_stageList.Items.Count > 0) _stageList.SelectedIndex = 0;

            _loading = false;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _debounce.Stop();
            _ = RunPreviewAsync();
        }

        // ---------------------------------------------------------------- UI

        private void BuildUi()
        {
            var toolbar = BuildToolbar();
            var statusBar = BuildStatusBar();

            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                SplitterDistance = 372,
                FixedPanel = FixedPanel.Panel1,
                SplitterWidth = 6,
            };

            split.Panel1.Controls.Add(BuildLeftColumn());
            split.Panel2.Controls.Add(_preview);
            _preview.Dock = DockStyle.Fill;

            Controls.Add(split);
            Controls.Add(toolbar);
            Controls.Add(statusBar);

            // SplitterDistance has to be applied after the control has a size.
            split.HandleCreated += (_, _) => split.SplitterDistance = 372;
        }

        private ToolStrip BuildToolbar()
        {
            var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, ImageScalingSize = new Size(16, 16) };

            var generate = new ToolStripButton("Generate Preview") { DisplayStyle = ToolStripItemDisplayStyle.Text };
            generate.Click += (_, _) => { _debounce.Stop(); _ = RunPreviewAsync(); };

            _autoUpdate.Text = "Auto";
            _autoUpdate.DisplayStyle = ToolStripItemDisplayStyle.Text;
            _autoUpdate.CheckOnClick = true;
            _autoUpdate.Checked = true;
            _autoUpdate.ToolTipText = "Regenerate the preview automatically when settings change.";

            _renderMode.DropDownStyle = ComboBoxStyle.DropDownList;
            _renderMode.Items.AddRange(new object[] { "Hypsometric + Relief", "Raw Greyscale (as exported)", "Land / Sea Mask" });
            _renderMode.SelectedIndex = 0;
            _renderMode.Width = 180;
            _renderMode.SelectedIndexChanged += (_, _) => RedrawPreview();

            _previewRes.DropDownStyle = ComboBoxStyle.DropDownList;
            _previewRes.Items.AddRange(PreviewSizes.Select(p => (object)p.Label).ToArray());
            _previewRes.SelectedIndex = Array.FindIndex(PreviewSizes, p => p.LongEdge == _pipeline.PreviewLongEdge);
            _previewRes.Width = 96;
            _previewRes.ToolTipText =
                "Longest edge the preview is generated at. 'Full' removes the limit entirely: "
                + "the preview then runs the pipeline exactly as the export does, including "
                + "Upscale stages, and is slow to match.";
            _previewRes.SelectedIndexChanged += (_, _) =>
            {
                _pipeline.PreviewLongEdge = PreviewSizes[_previewRes.SelectedIndex].LongEdge;
                QueuePreview();
            };

            var export = new ToolStripButton("Export heightmap.png…") { DisplayStyle = ToolStripItemDisplayStyle.Text };
            export.Click += (_, _) => _ = ExportAsync();

            var fit = new ToolStripButton("Fit") { DisplayStyle = ToolStripItemDisplayStyle.Text };
            fit.Click += (_, _) => _preview.ZoomToFit();

            var savePreset = new ToolStripButton("Save Preset…") { DisplayStyle = ToolStripItemDisplayStyle.Text };
            savePreset.ToolTipText = "Write the whole pipeline — stages, settings and project resolution — to JSON.";
            savePreset.Click += (_, _) => SavePreset();

            var loadPreset = new ToolStripButton("Load Preset…") { DisplayStyle = ToolStripItemDisplayStyle.Text };
            loadPreset.ToolTipText = "Replace the current pipeline with one from a JSON preset.";
            loadPreset.Click += (_, _) => LoadPreset();

            bar.Items.AddRange(new ToolStripItem[]
            {
                generate, _autoUpdate, new ToolStripSeparator(),
                new ToolStripLabel("View:"), _renderMode,
                new ToolStripLabel("Preview:"), _previewRes,
                fit, new ToolStripSeparator(),
                loadPreset, savePreset, new ToolStripSeparator(),
                export,
            });
            return bar;
        }

        private StatusStrip BuildStatusBar()
        {
            var strip = new StatusStrip();
            _status.Text = "Ready";
            _status.Spring = true;
            _status.TextAlign = ContentAlignment.MiddleLeft;
            _progress.Visible = false;
            _progress.Style = ProgressBarStyle.Marquee;
            strip.Items.AddRange(new ToolStripItem[] { _status, _progress });
            return strip;
        }

        private Control BuildLeftColumn()
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Padding = new Padding(6, 6, 4, 6),
            };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 196f));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            layout.Controls.Add(BuildProjectBox());
            layout.Controls.Add(BuildStageBox());

            var paramBox = new GroupBox { Text = "Stage Settings", Dock = DockStyle.Fill, Padding = new Padding(4, 4, 4, 4) };
            _paramPanel.Dock = DockStyle.Fill;
            paramBox.Controls.Add(_paramPanel);
            layout.Controls.Add(paramBox);

            return layout;
        }

        private Control BuildProjectBox()
        {
            var box = new GroupBox { Text = "Project", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 4, 8, 8) };

            var t = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 2,
                GrowStyle = TableLayoutPanelGrowStyle.AddRows,
            };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42f));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58f));

            _resPreset.DropDownStyle = ComboBoxStyle.DropDownList;
            _resPreset.Dock = DockStyle.Fill;
            foreach (var p in Presets) _resPreset.Items.Add(p.Label);

            ConfigureSpin(_baseWidth, 256, 32768, _pipeline.BaseWidth, 64);
            ConfigureSpin(_baseHeight, 256, 32768, _pipeline.BaseHeight, 64);

            // Select the preset that matches the pipeline rather than assuming index 0 —
            // otherwise the dropdown names one resolution while the export uses another.
            int initial = Array.FindIndex(Presets, p => p.W == _pipeline.BaseWidth && p.H == _pipeline.BaseHeight);
            _resPreset.SelectedIndex = initial >= 0 ? initial : Presets.Length - 1;

            _resPreset.SelectedIndexChanged += (_, _) =>
            {
                var p = Presets[_resPreset.SelectedIndex];
                if (p.W == 0) return;
                _loading = true;
                _baseWidth.Value = p.W;
                _baseHeight.Value = p.H;
                _loading = false;
                ApplyProjectSettings();
            };

            _baseWidth.ValueChanged += (_, _) => { MarkCustom(); ApplyProjectSettings(); };
            _baseHeight.ValueChanged += (_, _) => { MarkCustom(); ApplyProjectSettings(); };

            ConfigureSpin(_masterSeed, int.MinValue, int.MaxValue, _pipeline.MasterSeed, 1);
            _masterSeed.ValueChanged += (_, _) => ApplyProjectSettings();

            _seaLevel.Dock = DockStyle.Fill;

            // Six places, because CK3's plane is 19/255 = 0.074510 and four places rounds it to
            // 0.0745, which exports at 4882 — one unit *below* the plane, putting the waterline
            // itself on the ocean side of the game's test.
            _seaLevel.DecimalPlaces = 6;
            _seaLevel.Minimum = 0.005m;
            _seaLevel.Maximum = 0.95m;
            _seaLevel.Increment = 0.0025m;
            _seaLevel.Value = decimal.Round((decimal)_pipeline.SeaLevel, 6);
            _seaLevel.ValueChanged += (_, _) => ApplyProjectSettings();

            var dice = new Button { Text = "\U0001F3B2", Width = 32, Dock = DockStyle.Right, FlatStyle = FlatStyle.System };
            dice.Click += (_, _) => _masterSeed.Value = Random.Shared.Next(int.MinValue, int.MaxValue);
            var seedHost = new Panel { Height = 26, Dock = DockStyle.Fill };
            _masterSeed.Dock = DockStyle.Fill;
            seedHost.Controls.Add(_masterSeed);
            seedHost.Controls.Add(dice);

            AddRow(t, "Preset", _resPreset);
            AddRow(t, "Base Width", _baseWidth);
            AddRow(t, "Base Height", _baseHeight);
            AddRow(t, "Master Seed", seedHost);
            AddRow(t, "Sea Level", _seaLevel);

            _resInfo.AutoSize = true;
            _resInfo.MaximumSize = new Size(330, 0);
            _resInfo.ForeColor = SystemColors.GrayText;
            _resInfo.Margin = new Padding(4, 6, 2, 0);
            t.Controls.Add(_resInfo);
            t.SetColumnSpan(_resInfo, 2);

            box.Controls.Add(t);
            UpdateResInfo();
            return box;
        }

        private Control BuildStageBox()
        {
            var box = new GroupBox { Text = "Pipeline", Dock = DockStyle.Fill, Padding = new Padding(6, 4, 6, 6) };

            _stageList.Dock = DockStyle.Fill;
            _stageList.SelectedIndexChanged += (_, _) =>
            {
                _paramPanel.Bind(SelectedStage());
                UpdateBakeButton();
            };
            _stageList.ItemCheck += (s, e) =>
            {
                if (_loading) return;
                BeginInvoke(() =>
                {
                    if (e.Index >= 0 && e.Index < _pipeline.Stages.Count)
                        _pipeline.Stages[e.Index].Enabled = e.NewValue == CheckState.Checked;
                    _pipeline.NotifyChanged();
                });
            };

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 32, FlowDirection = FlowDirection.LeftToRight };

            var add = new Button { Text = "Add ▾", Width = 74, FlatStyle = FlatStyle.System };
            add.Click += (_, _) => ShowAddMenu(add);

            var remove = new Button { Text = "Remove", Width = 70, FlatStyle = FlatStyle.System };
            remove.Click += (_, _) =>
            {
                if (SelectedStage() is { } s) { _pipeline.Remove(s); RefreshStageList(); }
            };

            var up = new Button { Text = "▲", Width = 34, FlatStyle = FlatStyle.System };
            up.Click += (_, _) => MoveSelected(-1);

            var down = new Button { Text = "▼", Width = 34, FlatStyle = FlatStyle.System };
            down.Click += (_, _) => MoveSelected(1);

            var reset = new Button { Text = "Defaults", Width = 70, FlatStyle = FlatStyle.System };
            reset.Click += (_, _) =>
            {
                if (SelectedStage() is { } s) { s.Params.ResetToDefaults(); _paramPanel.Bind(s); }
            };

            _bake.Text = "Bake";
            _bake.Width = 60;
            _bake.FlatStyle = FlatStyle.System;
            _bake.Visible = false;
            _bake.Click += (_, _) => _ = BakeSelectedAsync();

            buttons.Controls.AddRange(new Control[] { add, remove, up, down, reset, _bake });

            box.Controls.Add(_stageList);
            box.Controls.Add(buttons);
            return box;
        }

        /// <summary>
        /// Bake is only meaningful for final-resolution stages, so it stays hidden otherwise.
        /// </summary>
        private void UpdateBakeButton()
        {
            var stage = SelectedStage();
            bool applies = stage is { RequiresBake: true, Enabled: true };
            _bake.Visible = applies;
            if (!applies) return;

            bool valid = _pipeline.IsBakeValid(stage!);
            _bake.Text = valid ? "Re-bake" : "Bake";
            _bake.Enabled = !_baking;
        }

        private static void ConfigureSpin(NumericUpDown n, decimal min, decimal max, decimal value, decimal step)
        {
            n.Dock = DockStyle.Fill;
            n.Minimum = min;
            n.Maximum = max;
            n.Increment = step;
            n.Value = value;
            n.ThousandsSeparator = true;
        }

        private static void AddRow(TableLayoutPanel t, string label, Control editor)
        {
            t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(2, 7, 4, 4) });
            editor.Margin = new Padding(2, 3, 2, 3);
            t.Controls.Add(editor);
        }

        private void ShowAddMenu(Control anchor)
        {
            var menu = new ContextMenuStrip();
            foreach (var group in StageRegistry.All.GroupBy(d => d.Category))
            {
                var parent = new ToolStripMenuItem(group.Key);
                foreach (var desc in group)
                {
                    var item = new ToolStripMenuItem(desc.Name);
                    var captured = desc;
                    item.Click += (_, _) => { _pipeline.Add(captured.Create()); RefreshStageList(); _stageList.SelectedIndex = _stageList.Items.Count - 1; };
                    parent.DropDownItems.Add(item);
                }
                menu.Items.Add(parent);
            }
            menu.Show(anchor, new Point(0, anchor.Height));
        }

        private void MoveSelected(int delta)
        {
            int i = _stageList.SelectedIndex;
            if (i < 0) return;
            _pipeline.Move(i, delta);
            RefreshStageList();
            _stageList.SelectedIndex = Math.Clamp(i + delta, 0, _stageList.Items.Count - 1);
        }

        private PipelineStage? SelectedStage()
        {
            int i = _stageList.SelectedIndex;
            return i >= 0 && i < _pipeline.Stages.Count ? _pipeline.Stages[i] : null;
        }

        private void RefreshStageList()
        {
            bool wasLoading = _loading;
            _loading = true;
            int keep = _stageList.SelectedIndex;

            _stageList.Items.Clear();
            for (int i = 0; i < _pipeline.Stages.Count; i++)
            {
                var s = _pipeline.Stages[i];
                string tag = !s.RequiresBake ? ""
                    : _pipeline.IsBakeValid(s) ? "   [baked]"
                    : "   [not baked]";
                _stageList.Items.Add($"{i + 1}.  {s.DisplayName}{tag}");
                _stageList.SetItemCheckedProgrammatic(i, s.Enabled);
            }

            if (_stageList.Items.Count > 0)
                _stageList.SelectedIndex = Math.Clamp(keep, 0, _stageList.Items.Count - 1);

            _loading = wasLoading;
            _paramPanel.Bind(SelectedStage());
        }

        /// <summary>
        /// Refreshes the [baked] / [not baked] markers, but only when they actually changed.
        /// A full rebuild rebinds the parameter panel, which would steal focus from whatever
        /// the user is dragging — and this runs after every preview.
        /// </summary>
        private void SyncBakeIndicators()
        {
            string signature = string.Concat(_pipeline.Stages.Select(
                s => s.RequiresBake ? (_pipeline.IsBakeValid(s) ? "1" : "0") : "-"));

            if (signature != _bakeSignature)
            {
                _bakeSignature = signature;
                RefreshStageList();
            }
            UpdateBakeButton();
        }

        // ------------------------------------------------------------ Presets

        private string? _presetPath;

        private void SavePreset()
        {
            using var dlg = new SaveFileDialog
            {
                Title = "Save pipeline preset",
                Filter = PresetIO.FileFilter,
                FileName = Path.GetFileName(_presetPath) ?? "heightmap-preset.json",
                InitialDirectory = SafeDirectory(_presetPath),
                OverwritePrompt = true,
                DefaultExt = "json",
                AddExtension = true,
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            try
            {
                PresetIO.Save(_pipeline, dlg.FileName);
                _presetPath = dlg.FileName;
                SetBusy(false, $"Saved preset to {Path.GetFileName(dlg.FileName)}"
                             + $"  ·  {_pipeline.Stages.Count} stage(s)");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, ex.Message, "Could not save preset",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void LoadPreset()
        {
            using var dlg = new OpenFileDialog
            {
                Title = "Load pipeline preset",
                Filter = PresetIO.FileFilter,
                InitialDirectory = SafeDirectory(_presetPath),
                CheckFileExists = true,
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            PresetLoadResult result;
            try
            {
                // Load throws before touching the pipeline if the file is unusable, so a
                // failed load leaves the current work exactly as it was.
                result = PresetIO.Load(_pipeline, dlg.FileName);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException
                                          or UnauthorizedAccessException or NotSupportedException)
            {
                MessageBox.Show(this, ex.Message, "Could not load preset",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _presetPath = dlg.FileName;
            SyncControlsFromPipeline();

            string summary = $"Loaded {result.StagesLoaded} stage(s) from {Path.GetFileName(dlg.FileName)}";
            if (result.StagesSkipped > 0) summary += $"  ·  {result.StagesSkipped} skipped";
            if (result.Warnings.Count > 0) summary += $"  ·  {result.Warnings.Count} warning(s)";
            SetBusy(false, summary);

            if (result.Warnings.Count > 0)
            {
                MessageBox.Show(this,
                    "The preset loaded, with some adjustments:\n\n  • "
                        + string.Join("\n  • ", result.Warnings.Take(15))
                        + (result.Warnings.Count > 15
                            ? $"\n  … and {result.Warnings.Count - 15} more"
                            : ""),
                    "Preset loaded with warnings", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            _debounce.Stop();
            _ = RunPreviewAsync();
        }

        private static string SafeDirectory(string? path)
        {
            try
            {
                string? dir = path is null ? null : Path.GetDirectoryName(path);
                return Directory.Exists(dir) ? dir! : "";
            }
            catch (ArgumentException)
            {
                return "";
            }
        }

        /// <summary>
        /// Pushes pipeline state back into the project controls after a load. Guarded by
        /// <c>_loading</c> so the spinners' change events do not write stale values straight
        /// back over what was just read.
        /// </summary>
        private void SyncControlsFromPipeline()
        {
            _loading = true;
            try
            {
                _baseWidth.Value = Math.Clamp(_pipeline.BaseWidth, (int)_baseWidth.Minimum, (int)_baseWidth.Maximum);
                _baseHeight.Value = Math.Clamp(_pipeline.BaseHeight, (int)_baseHeight.Minimum, (int)_baseHeight.Maximum);
                _masterSeed.Value = _pipeline.MasterSeed;
                _seaLevel.Value = Math.Clamp(decimal.Round((decimal)_pipeline.SeaLevel, 6),
                                             _seaLevel.Minimum, _seaLevel.Maximum);

                int preset = Array.FindIndex(Presets,
                    p => p.W == _pipeline.BaseWidth && p.H == _pipeline.BaseHeight);
                _resPreset.SelectedIndex = preset >= 0 ? preset : Presets.Length - 1;

                int previewIdx = Array.FindIndex(PreviewSizes, p => p.LongEdge == _pipeline.PreviewLongEdge);
                if (previewIdx >= 0) _previewRes.SelectedIndex = previewIdx;
            }
            finally
            {
                _loading = false;
            }

            RefreshStageList();
            if (_stageList.Items.Count > 0) _stageList.SelectedIndex = 0;
            UpdateResInfo();
        }

        private void MarkCustom()
        {
            if (_loading) return;
            int w = (int)_baseWidth.Value, h = (int)_baseHeight.Value;
            int match = Array.FindIndex(Presets, p => p.W == w && p.H == h);
            _resPreset.SelectedIndex = match >= 0 ? match : Presets.Length - 1;
        }

        private void ApplyProjectSettings()
        {
            if (_loading) return;
            _pipeline.BaseWidth = (int)_baseWidth.Value;
            _pipeline.BaseHeight = (int)_baseHeight.Value;
            _pipeline.MasterSeed = (int)_masterSeed.Value;
            _pipeline.SeaLevel = (float)_seaLevel.Value;
            UpdateResInfo();
            QueuePreview();
        }

        private void UpdateResInfo()
        {
            int bw = (int)_baseWidth.Value, bh = (int)_baseHeight.Value;
            var (ow, oh) = _pipeline.OutputSize();
            var (pw, ph) = _pipeline.PreviewBaseSize();
            int waterLevel = (int)Math.Round((float)_seaLevel.Value * 65535f);

            // The divisibility rule applies to what CK3 actually loads, which is the export
            // size after every Upscale stage — not the base the pipeline started from.
            string warn = (ow % 32 != 0 || oh % 32 != 0)
                ? "\nWarning: export size should be a multiple of 32 on both axes — CK3 packs the heightmap in 32 px tiles."
                : "";

            string chain = (ow == bw && oh == bh)
                ? "No Upscale stage — exports at base resolution."
                : $"Upscaled {(double)ow / bw:0.##}x to {ow} x {oh}";

            _resInfo.Text =
                $"Base {bw} x {bh} ({(double)bw * bh / 1e6:0.0} MP)\n" +
                $"{chain}\n" +
                $"Export {(double)ow * oh / 1e6:0.0} MP  ·  16-bit PNG ≈ {(double)ow * oh * 2 / 1_048_576.0:0} MB raw\n" +
                $"Preview base {pw} x {ph}\n" +
                $"Sea level = {waterLevel} of 65535 (set WATERLEVEL to match){warn}";
        }

        // ------------------------------------------------------------ Preview

        /// <summary>
        /// Matches the debounce to what a preview actually costs right now.
        ///
        /// A fixed delay is wrong at both ends. Held at 260 ms it was the largest single
        /// component of the latency of a cheap edit — the pipeline answered in 60 ms and the
        /// timer sat on the result for four times that. Dropped to something small it would
        /// queue a fresh full-resolution run on every pixel of a slider drag.
        ///
        /// Waiting about half of the last run's cost means a drag spends roughly a third of its
        /// time waiting to coalesce and the rest generating, whatever the resolution is.
        /// </summary>
        private void AdaptDebounce(long lastRunMs)
        {
            int target = (int)Math.Clamp(lastRunMs / 2, 35, 500);
            if (Math.Abs(target - _debounce.Interval) > 8) _debounce.Interval = target;
        }

        private void QueuePreview()
        {
            if (_loading) return;
            UpdateResInfo();
            if (!_autoUpdate.Checked) return;
            _debounce.Stop();
            _debounce.Start();
        }

        private async Task RunPreviewAsync()
        {
            _previewCts?.Cancel();
            var cts = new CancellationTokenSource();
            _previewCts = cts;

            var (w, h) = _pipeline.PreviewBaseSize();
            SetBusy(true, $"Generating {w} x {h}…");
            var sw = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                var result = await Task.Run(() => _pipeline.Run(w, h, isPreview: true, cts.Token), cts.Token);
                if (cts.IsCancellationRequested) return;

                var field = result.Field;
                _lastField = field;
                var bmp = await Task.Run(() => HeightRenderer.Render(field, _pipeline.SeaLevel, CurrentRenderMode()), cts.Token);
                if (cts.IsCancellationRequested) { bmp.Dispose(); return; }

                float land = field.FractionAbove(_pipeline.SeaLevel) * 100f;
                string note = "";

                // Worth saying out loud: at full resolution the preview stops being an
                // approximation of the export and becomes it, baked stages aside.
                var (ow, oh) = _pipeline.OutputSize();
                if (field.Width == ow && field.Height == oh && result.SkippedForBake.Count == 0)
                    note += "  ·  export resolution — this is what will be written";

                if (result.ResumedFrom is not null)
                    note += $"  ·  from baked {result.ResumedFrom.DisplayName}";
                if (result.SkippedForBake.Count > 0)
                    note += "  ·  NOT SHOWN: " + string.Join(", ", result.SkippedForBake.Select(s => s.DisplayName))
                          + " — press Bake";

                // The banner has to be set before handing the bitmap over: the setter
                // repaints, and a stale caption on a fresh image is exactly the kind of
                // mismatch this warning exists to prevent.
                _preview.StatusText = result.SkippedForBake.Count > 0
                    ? "PREVIEW INCOMPLETE — export will not match"
                    : "";
                _preview.Image = bmp;

                SetBusy(false, $"Preview {w} x {h} in {sw.ElapsedMilliseconds} ms  ·  land {land:0.0}%{note}");
                AdaptDebounce(sw.ElapsedMilliseconds);
                SyncBakeIndicators();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer request.
            }
            catch (Exception ex)
            {
                SetBusy(false, "Error: " + ex.Message);
                MessageBox.Show(this, ex.ToString(), "Generation failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (ReferenceEquals(_previewCts, cts)) _previewCts = null;
                cts.Dispose();
            }
        }

        /// <summary>
        /// Re-renders the field already in hand, without regenerating it — a view-mode change.
        ///
        /// Off the UI thread because it no longer costs milliseconds: at a full-resolution
        /// preview this is 170 million pixels, and rendering it inline froze the window for
        /// several seconds every time the View dropdown moved.
        /// </summary>
        private async void RedrawPreview()
        {
            var field = _lastField;
            if (field is null) return;

            var mode = CurrentRenderMode();
            float sea = _pipeline.SeaLevel;

            _redrawCts?.Cancel();
            var cts = new CancellationTokenSource();
            _redrawCts = cts;

            string previous = _status.Text ?? "";
            try
            {
                if ((long)field.Width * field.Height > 4_000_000)
                    SetBusy(true, $"Rendering {field.Width} x {field.Height}…");

                var bmp = await Task.Run(() => HeightRenderer.Render(field, sea, mode), cts.Token);

                if (cts.IsCancellationRequested) { bmp.Dispose(); return; }
                _preview.Image = bmp;
                SetBusy(false, previous);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer view change.
            }
            finally
            {
                if (ReferenceEquals(_redrawCts, cts)) _redrawCts = null;
                cts.Dispose();
            }
        }

        private RenderMode CurrentRenderMode() => _renderMode.SelectedIndex switch
        {
            1 => RenderMode.Greyscale,
            2 => RenderMode.LandSeaMask,
            _ => RenderMode.Hypsometric,
        };

        private void SetBusy(bool busy, string message)
        {
            _status.Text = message;
            _progress.Visible = busy;
            Cursor = busy ? Cursors.AppStarting : Cursors.Default;
        }

        // --------------------------------------------------------------- Bake

        /// <summary>
        /// Computes the selected stage at final resolution and caches it. This is the slow,
        /// deliberate path: baked stages are resolution-dependent, so they are never
        /// approximated at preview size.
        /// </summary>
        private async Task BakeSelectedAsync()
        {
            if (_baking || SelectedStage() is not { RequiresBake: true } stage) return;

            // A bake reads pipeline state on a worker thread; don't let a preview run
            // concurrently and mutate caches underneath it.
            _previewCts?.Cancel();
            _debounce.Stop();

            _baking = true;
            _bake.Enabled = false;

            // A baked stage runs at whatever resolution the chain has reached by that point,
            // which is the base size unless an Upscale stage sits ahead of it.
            var (w, h) = _pipeline.ResolutionLeaving(stage);
            var cts = new CancellationTokenSource();
            var progress = new Progress<string>(s => SetBusy(true, $"Baking {stage.DisplayName} at {w} x {h} — {s}"));
            var sw = System.Diagnostics.Stopwatch.StartNew();

            SetBusy(true, $"Baking {stage.DisplayName} at {w} x {h}…");

            try
            {
                await Task.Run(() => _pipeline.Bake(stage, cts.Token, progress), cts.Token);
                SetBusy(false, $"Baked {stage.DisplayName} at {w} x {h} in {sw.Elapsed.TotalSeconds:0.0} s");
            }
            catch (OperationCanceledException)
            {
                SetBusy(false, "Bake cancelled.");
            }
            catch (Exception ex)
            {
                stage.DiscardBake();
                SetBusy(false, "Bake failed: " + ex.Message);
                MessageBox.Show(this, ex.ToString(), "Bake failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _baking = false;
                cts.Dispose();
                _bakeSignature = "";       // force the markers to redraw
                SyncBakeIndicators();
            }

            _debounce.Stop();
            await RunPreviewAsync();
        }

        // ------------------------------------------------------------- Export

        private async Task ExportAsync()
        {
            using var dlg = new SaveFileDialog
            {
                Title = "Export CK3 heightmap",
                Filter = "PNG image (*.png)|*.png",
                FileName = "heightmap.png",
                OverwritePrompt = true,
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            string path = dlg.FileName;
            int bw = _pipeline.BaseWidth, bh = _pipeline.BaseHeight;
            var (ow, oh) = _pipeline.OutputSize();

            // Export runs the full chain, so any stale bake is computed here rather than
            // silently omitted. Say so up front — it is the slow path.
            var stale = _pipeline.StaleBakes();
            if (stale.Count > 0)
            {
                var answer = MessageBox.Show(this,
                    "These stages are not baked and will be computed now:\n\n" +
                    string.Join("\n", stale.Select(s =>
                    {
                        var (sw2, sh2) = _pipeline.ResolutionLeaving(s);
                        return $"  • {s.DisplayName}  ({sw2} x {sh2})";
                    })) +
                    "\n\nThis may take a while. Continue?",
                    "Bake required", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
                if (answer != DialogResult.OK) return;
            }

            SetBusy(true, $"Rendering {bw} x {bh} → {ow} x {oh}…");
            var sw = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                var progress = new Progress<string>(s => SetBusy(true, $"Exporting → {ow} x {oh} — {s}"));

                // The written size comes from the field itself, not from OutputSize(): a
                // stage could resize in a way TransformSize did not predict, and writing a
                // mismatched header would produce a corrupt PNG rather than a wrong one.
                var (aw, ah) = await Task.Run(() =>
                {
                    var result = _pipeline.Run(bw, bh, isPreview: false, CancellationToken.None, status: progress);
                    var f = result.Field;
                    Png16.WriteGrayscale(path, f.Width, f.Height, f.ToUInt16());
                    return (f.Width, f.Height);
                });

                long bytes = new FileInfo(path).Length;
                SetBusy(false, $"Exported {aw} x {ah} in {sw.Elapsed.TotalSeconds:0.0} s  ·  {bytes / 1_048_576.0:0.0} MB");
                MessageBox.Show(this,
                    $"Wrote 16-bit greyscale PNG:\n{path}\n\n" +
                    $"{aw} x {ah}  (base {bw} x {bh})\n" +
                    $"Set original_heightmap_size to {{ {aw} {ah} }}\n" +
                    $"WORLD_EXTENTS_X = {aw - 1}, WORLD_EXTENTS_Z = {ah - 1}\n" +
                    WaterlineNote(),
                    "Export complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
                SyncBakeIndicators();
            }
            catch (Exception ex)
            {
                SetBusy(false, "Export failed: " + ex.Message);
                MessageBox.Show(this, ex.ToString(), "Export failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// What the exported waterline actually landed on, against the one CK3 reads.
        ///
        /// This used to tell the user to set WATERLEVEL to match the pipeline, which is backwards:
        /// the game's plane is fixed, and everything downstream — the province partition, the
        /// coastline snap, the sea-floor shelf — is derived against it. It is the heightmap that
        /// has to agree, so the export says whether it does.
        /// </summary>
        private string WaterlineNote()
        {
            int exported = (int)Math.Round(_pipeline.SeaLevel * 65535f);
            if (exported == Ck3.WaterLevel16)
                return $"Waterline {exported} / 65535 — matches CK3 ({Ck3.WaterLevel255}/255).";

            return $"WARNING: waterline exported at {exported} / 65535, but CK3 reads " +
                   $"{Ck3.WaterLevel16} ({Ck3.WaterLevel255}/255).\n" +
                   $"Coastlines will sit {Math.Abs(exported - Ck3.WaterLevel16)} raw units off. " +
                   $"Set Sea Level to {Ck3.SeaLevelNormalised:0.000000}.";
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _previewCts?.Cancel();
            base.OnFormClosed(e);
        }
    }
}
