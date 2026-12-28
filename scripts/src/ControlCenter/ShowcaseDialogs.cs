using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // Dialog for adding a Showcase Device Wall card (quick-import live Windows audio devices OR manual desk setup item).
    internal sealed class AddShowcaseDeviceDialog : ThemedDialog {
        sealed class AudioImportChoice {
            internal string DisplayName;
            internal string EndpointId;
            internal string SecondaryEndpointId;
            internal string Role; // "output", "input", "combo"
            internal string Kind; // "mic", "speaker", "headset"
            internal string StateLabel;
            internal bool AlreadyAdded;
        }

        readonly ThemePalette palette;
        readonly bool dark;
        readonly float uiScale;
        readonly AudioReading audio;
        readonly AudioBindings existingPref;
        readonly List<AudioImportChoice> audioChoices = new List<AudioImportChoice>();
        readonly List<AudioDeviceChoice> renderEndpoints = new List<AudioDeviceChoice>();
        readonly List<AudioDeviceChoice> captureEndpoints = new List<AudioDeviceChoice>();

        readonly Panel hardwareModePanel;
        readonly Panel audioModePanel;
        readonly Panel manualModePanel;
        readonly ControlCenterSegments modeSegments;
        readonly Panel hardwareListHost;
        readonly Panel audioListHost;
        readonly ControlCenterButton hwSelectAllBtn;
        readonly List<LocalHardwareChoice> hardwareChoices = new List<LocalHardwareChoice>();
        readonly HashSet<int> selectedHardwareIndices = new HashSet<int>();
        readonly ControlCenterTextBox nameBox;
        readonly ControlCenterTextBox subtitleBox;
        readonly ControlCenterButton kindBtn;
        readonly ControlCenterButton audioBindBtn;
        readonly List<string> audioBindLabels = new List<string>();
        readonly ControlCenterToggle traySyncToggle;
        readonly Label traySyncHint;
        readonly Label statusLabel;
        readonly ThemedButton pickImageBtn;
        readonly ThemedButton addBtn;
        readonly Font modeBoldFont;

        int activeMode; // 0 = hardware quick import, 1 = audio quick import, 2 = manual
        int selectedAudioIndex = -1;
        int selectedKindIndex;
        int selectedAudioBindIndex;
        bool openImagePickerAfter;

        internal ShowcaseDeviceEntry ResultEntry { get; private set; }
        internal List<ShowcaseDeviceEntry> ResultEntries { get; private set; }
        internal bool PickImageAfterAdd { get { return openImagePickerAfter; } }

        internal AddShowcaseDeviceDialog(ThemePalette palette, bool dark, float uiScale, AudioReading audio, AudioBindings existingPref)
            : base(dark) {
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.uiScale = 1f;
            this.audio = audio;
            this.existingPref = existingPref ?? new AudioBindings();
            ResultEntries = new List<ShowcaseDeviceEntry>();

            Text = "添加设备墙展示卡";
            Name = "AddShowcaseDeviceDialog";
            ClientSize = new Size(560, 520);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;

            BuildHardwareChoices();
            BuildAudioChoices();

            Color cardSurface = dark
                ? ThemePalette.Blend(Theme.Card, Color.White, 10)
                : ThemePalette.Blend(this.palette.WindowBackground, Color.White, 150);
            var bodyFont = Font;

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Margin = Padding.Empty, BackColor = Theme.Card };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // mode switch
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // mode content
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // tray sync row (AutoSize avoids DPI ScaleControl double-offset)
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // validation status
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // buttons

            bool hasUnaddedHw = false;
            for (int i = 0; i < hardwareChoices.Count; i++) {
                if (!hardwareChoices[i].AlreadyAdded) { hasUnaddedHw = true; break; }
            }
            bool hasUnaddedAudio = false;
            for (int i = 0; i < audioChoices.Count; i++) {
                if (!audioChoices[i].AlreadyAdded) { hasUnaddedAudio = true; break; }
            }
            if (hasUnaddedHw) activeMode = 0;
            else if (hasUnaddedAudio) activeMode = 1;
            else if (hardwareChoices.Count > 0) activeMode = 0;
            else if (audioChoices.Count > 0) activeMode = 1;
            else activeMode = 2;

            // Mode segments (same surface as dialog Theme.Card to eliminate patchwork bands)
            var segWrap = new Panel { Dock = DockStyle.Fill, Height = 38, Margin = new Padding(0, 0, 0, 8), BackColor = Theme.Card };
            modeBoldFont = new Font(bodyFont.FontFamily, bodyFont.Size, FontStyle.Bold, bodyFont.Unit);
            modeSegments = new ControlCenterSegments(
                new[] { "本机硬件快导", "本机音频快导", "手动添加设备" },
                activeMode,
                delegate(int idx) {
                    activeMode = idx;
                    SyncModePanels();
                },
                this.palette,
                bodyFont,
                modeBoldFont,
                this.uiScale);
            modeSegments.Name = "ShowcaseAddModeSegments";
            modeSegments.Location = new Point(0, 2);
            segWrap.Controls.Add(modeSegments);

            // Content container (hosts hardware, audio, and manual panels stacked)
            var contentHost = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 10), BackColor = Theme.Card };

            // Panel 0: Hardware quick import (read-only monitors / GPUs / CPU)
            hardwareModePanel = new Panel { Name = "ShowcaseHardwareImportPanel", Dock = DockStyle.Fill, BackColor = Theme.Card, Padding = new Padding(2) };
            hardwareModePanel.Paint += delegate(object sender, PaintEventArgs e) {
                e.Graphics.Clear(Theme.Card);
                float sc = ControlCenterTokens.ScaleFor(hardwareModePanel, 1f);
                var st = e.Graphics.Save();
                e.Graphics.ScaleTransform(sc, sc);
                try {
                    float lw = hardwareModePanel.Width / sc, lh = hardwareModePanel.Height / sc;
                    var r = new RectangleF(1f, 1f, Math.Max(4f, lw - 2f), Math.Max(4f, lh - 2f));
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    CompactRenderer.Fill(e.Graphics, r, cardSurface, 10f);
                    using (var p = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 10f))
                    using (var pen = new Pen(this.palette.Border, 1f)) e.Graphics.DrawPath(pen, p);
                } finally { e.Graphics.Restore(st); }
            };
            var hwHead = new TableLayoutPanel {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = cardSurface,
                Padding = new Padding(12, 8, 10, 6),
                Margin = Padding.Empty
            };
            hwHead.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            hwHead.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var hwHint = Caption("勾选要加入设备墙的显示器、显卡或处理器（纯只读识别）：", false, true, false);
            hwHint.BackColor = cardSurface;
            hwHint.Dock = DockStyle.Fill;
            hwHint.TextAlign = ContentAlignment.MiddleLeft;
            hwHint.Margin = new Padding(0, 0, 8, 0);
            hwSelectAllBtn = new ControlCenterButton("全选未添加", this.palette, dark, bodyFont, ControlCenterButtonVariant.Secondary, null, this.uiScale) {
                Name = "ShowcaseHardwareSelectAllBtn",
                AutoSize = true,
                Enabled = hasUnaddedHw,
                Margin = Padding.Empty
            };
            hwSelectAllBtn.Click += delegate {
                for (int i = 0; i < hardwareChoices.Count; i++) {
                    if (!hardwareChoices[i].AlreadyAdded) selectedHardwareIndices.Add(i);
                }
                statusLabel.Visible = false;
                SyncTrayToggleEnabled();
                hardwareListHost.Invalidate(true);
            };
            hwHead.Controls.Add(hwHint, 0, 0);
            hwHead.Controls.Add(hwSelectAllBtn, 1, 0);
            hardwareListHost = new BufferedPanel {
                Name = "ShowcaseHardwareListHost",
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = cardSurface,
                Padding = new Padding(8, 2, 8, 8)
            };
            DialogScrollbars.Track(hardwareListHost, Theme);
            PopulateHardwareList(cardSurface);
            hardwareModePanel.Controls.Add(hardwareListHost);
            hardwareModePanel.Controls.Add(hwHead);

            // Panel 1: Audio quick import
            audioModePanel = new Panel { Name = "ShowcaseAudioImportPanel", Dock = DockStyle.Fill, BackColor = Theme.Card, Padding = new Padding(2) };
            audioModePanel.Paint += delegate(object sender, PaintEventArgs e) {
                e.Graphics.Clear(Theme.Card);
                float sc = ControlCenterTokens.ScaleFor(audioModePanel, 1f);
                var st = e.Graphics.Save();
                e.Graphics.ScaleTransform(sc, sc);
                try {
                    float lw = audioModePanel.Width / sc, lh = audioModePanel.Height / sc;
                    var r = new RectangleF(1f, 1f, Math.Max(4f, lw - 2f), Math.Max(4f, lh - 2f));
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    CompactRenderer.Fill(e.Graphics, r, cardSurface, 10f);
                    using (var p = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 10f))
                    using (var pen = new Pen(this.palette.Border, 1f)) e.Graphics.DrawPath(pen, p);
                } finally { e.Graphics.Restore(st); }
            };
            var audioHint = Caption("选择独立麦克风、音箱或 USB 耳机，加入后可在设备墙一键切换默认输出或静音开麦：", false, true);
            audioHint.BackColor = cardSurface;
            audioHint.Dock = DockStyle.Top;
            audioHint.Padding = new Padding(12, 10, 12, 6);
            audioListHost = new BufferedPanel {
                Name = "ShowcaseAudioListHost",
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = cardSurface,
                Padding = new Padding(8, 2, 8, 8)
            };
            DialogScrollbars.Track(audioListHost, Theme);
            PopulateAudioList(cardSurface);
            audioModePanel.Controls.Add(audioListHost);
            audioModePanel.Controls.Add(audioHint);

            // Panel 2: Manual desk setup device
            manualModePanel = new Panel { Name = "ShowcaseManualPanel", Dock = DockStyle.Fill, BackColor = Theme.Card, Padding = new Padding(16, 14, 16, 14) };
            manualModePanel.Paint += delegate(object sender, PaintEventArgs e) {
                e.Graphics.Clear(Theme.Card);
                float sc = ControlCenterTokens.ScaleFor(manualModePanel, 1f);
                var st = e.Graphics.Save();
                e.Graphics.ScaleTransform(sc, sc);
                try {
                    float lw = manualModePanel.Width / sc, lh = manualModePanel.Height / sc;
                    var r = new RectangleF(1f, 1f, Math.Max(4f, lw - 2f), Math.Max(4f, lh - 2f));
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    CompactRenderer.Fill(e.Graphics, r, cardSurface, 10f);
                    using (var p = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 10f))
                    using (var pen = new Pen(this.palette.Border, 1f)) e.Graphics.DrawPath(pen, p);
                } finally { e.Graphics.Restore(st); }
            };

            var formTable = new TableLayoutPanel {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 4,
                BackColor = cardSurface,
                Margin = Padding.Empty
            };
            formTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
            formTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int ri = 0; ri < 4; ri++) formTable.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));

            nameBox = new ControlCenterTextBox("", this.palette, dark, bodyFont, 280, this.uiScale) { Name = "ShowcaseNameInput", Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 6) };
            subtitleBox = new ControlCenterTextBox("桌面展示", this.palette, dark, bodyFont, 280, this.uiScale) { Name = "ShowcaseSubtitleInput", Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 6) };
            nameBox.BackColor = cardSurface;
            subtitleBox.BackColor = cardSurface;

            selectedKindIndex = 0;
            kindBtn = new ControlCenterButton(ShowcaseKindCatalog.AllLabels[0] + " ▾", this.palette, dark, bodyFont, ControlCenterButtonVariant.Secondary, null, this.uiScale) {
                Name = "ShowcaseKindCombo",
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 6, 0, 6)
            };
            kindBtn.Click += delegate {
                Screen scr = Screen.FromControl(this) ?? Screen.PrimaryScreen;
                float curSc = ControlCenterTokens.ScaleFor(this, this.uiScale);
                int maxMenuH = scr != null ? Math.Max(420, scr.WorkingArea.Height - (int)Math.Round(64 * curSc)) : 640;
                int maxMenuW = Math.Max(240, (int)Math.Round(260 * curSc));
                var menu = new ContextMenuStrip { MaximumSize = new Size(maxMenuW, maxMenuH) };
                for (int ki = 0; ki < ShowcaseKindCatalog.AllLabels.Length; ki++) {
                    int idx = ki;
                    var mi = new ToolStripMenuItem(ShowcaseKindCatalog.AllLabels[ki]) { Checked = idx == selectedKindIndex };
                    mi.Click += delegate {
                        selectedKindIndex = idx;
                        kindBtn.Text = ShowcaseKindCatalog.AllLabels[idx] + " ▾";
                        kindBtn.Invalidate();
                    };
                    menu.Items.Add(mi);
                }
                ThemedContextMenu.Apply(menu);
                ShowThemedDropdown(kindBtn, menu);
            };

            audioBindLabels.Clear();
            audioBindLabels.Add("不绑定音频（纯桌面展示）");
            for (int i = 0; i < renderEndpoints.Count; i++) {
                var ep = renderEndpoints[i];
                audioBindLabels.Add("输出 · " + (ep.Name ?? ep.Id));
            }
            for (int i = 0; i < captureEndpoints.Count; i++) {
                var ep = captureEndpoints[i];
                audioBindLabels.Add("麦克风 · " + (ep.Name ?? ep.Id));
            }
            selectedAudioBindIndex = 0;
            audioBindBtn = new ControlCenterButton(EllipsisText(audioBindLabels[0], 22) + " ▾", this.palette, dark, bodyFont, ControlCenterButtonVariant.Secondary, null, this.uiScale) {
                Name = "ShowcaseAudioBindCombo",
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 6, 0, 6)
            };
            audioBindBtn.Click += delegate {
                var menu = new ContextMenuStrip();
                for (int ai = 0; ai < audioBindLabels.Count; ai++) {
                    int idx = ai;
                    var mi = new ToolStripMenuItem(audioBindLabels[ai].Replace("&", "&&")) { Checked = idx == selectedAudioBindIndex };
                    mi.Click += delegate {
                        selectedAudioBindIndex = idx;
                        audioBindBtn.Text = EllipsisText(audioBindLabels[idx], 22) + " ▾";
                        audioBindBtn.Invalidate();
                        SyncTrayToggleEnabled();
                    };
                    menu.Items.Add(mi);
                }
                ThemedContextMenu.Apply(menu);
                ShowThemedDropdown(audioBindBtn, menu);
            };

            formTable.Controls.Add(MakeFieldLabel("设备名称 *", cardSurface), 0, 0);
            formTable.Controls.Add(nameBox, 1, 0);
            formTable.Controls.Add(MakeFieldLabel("设备品类", cardSurface), 0, 1);
            formTable.Controls.Add(kindBtn, 1, 1);
            formTable.Controls.Add(MakeFieldLabel("展示副标题", cardSurface), 0, 2);
            formTable.Controls.Add(subtitleBox, 1, 2);
            formTable.Controls.Add(MakeFieldLabel("音频联动", cardSurface), 0, 3);
            formTable.Controls.Add(audioBindBtn, 1, 3);
            manualModePanel.Controls.Add(formTable);

            contentHost.Controls.Add(hardwareModePanel);
            contentHost.Controls.Add(audioModePanel);
            contentHost.Controls.Add(manualModePanel);

            // Tray sync option row (TableLayoutPanel avoids ScaleControl double-multiplication at 150%/200% DPI)
            var trayCard = new Panel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = cardSurface, Margin = new Padding(0, 0, 0, 4), Padding = new Padding(12, 9, 12, 9) };
            trayCard.Paint += delegate(object sender, PaintEventArgs e) {
                float sc = ControlCenterTokens.ScaleFor(trayCard, 1f);
                var st = e.Graphics.Save();
                e.Graphics.ScaleTransform(sc, sc);
                try {
                    float lw = trayCard.Width / sc, lh = trayCard.Height / sc;
                    var r = new RectangleF(1f, 1f, Math.Max(4f, lw - 2f), Math.Max(4f, lh - 2f));
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    CompactRenderer.Fill(e.Graphics, r, cardSurface, 9f);
                    using (var p = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 9f))
                    using (var pen = new Pen(this.palette.Border, 1f)) e.Graphics.DrawPath(pen, p);
                } finally { e.Graphics.Restore(st); }
            };
            var trayTitle = Caption("同步显示到托盘主面板（快速切换音源 / 静音）", false, false, false);
            trayTitle.BackColor = cardSurface;
            trayTitle.Dock = DockStyle.Top;
            trayTitle.AutoSize = true;
            trayTitle.Margin = new Padding(0, 0, 0, 2);
            traySyncHint = Caption("默认关闭；仅音频功能卡生效，绝不进入任务栏电量或小组件", false, true, false);
            traySyncHint.BackColor = cardSurface;
            traySyncHint.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            traySyncHint.Dock = DockStyle.Top;
            traySyncHint.AutoSize = true;
            traySyncHint.Margin = Padding.Empty;
            traySyncToggle = new ControlCenterToggle(this.palette, dark, this.uiScale) {
                Name = "ShowcaseSyncTrayToggle",
                Checked = false,
                BackColor = cardSurface,
                Anchor = AnchorStyles.None,
                Margin = Padding.Empty
            };
            var trayTextCol = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = cardSurface,
                Margin = new Padding(0, 0, 12, 0),
                Padding = Padding.Empty
            };
            trayTextCol.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            trayTextCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            trayTextCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            trayTextCol.Controls.Add(trayTitle, 0, 0);
            trayTextCol.Controls.Add(traySyncHint, 0, 1);
            var trayLayout = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = cardSurface,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            trayLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            trayLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            trayLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            trayLayout.Controls.Add(trayTextCol, 0, 0);
            trayLayout.Controls.Add(traySyncToggle, 1, 0);
            trayCard.Controls.Add(trayLayout);

            statusLabel = Caption("", false, true);
            statusLabel.Name = "ShowcaseAddStatus";
            statusLabel.BackColor = Theme.Card;
            statusLabel.ForeColor = Theme.Error;
            statusLabel.Visible = false;
            statusLabel.Margin = new Padding(2, 0, 2, 6);

            var buttons = new FlowLayoutPanel {
                AutoSize = true,
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Margin = new Padding(0, 6, 0, 0),
                BackColor = Theme.Card
            };
            pickImageBtn = new ThemedButton(Theme, ThemedButtonKind.Primary) { Name = "ShowcaseAddAndPickButton", Text = "添加并选图", AutoSize = true, TabIndex = 1 };
            addBtn = new ThemedButton(Theme) { Name = "ShowcaseAddConfirmButton", Text = "直接添加", AutoSize = true, TabIndex = 2 };
            var cancelBtn = new ThemedButton(Theme) { Name = "ShowcaseAddCancelButton", Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, TabIndex = 3 };
            pickImageBtn.Click += delegate { ConfirmSelection(true); };
            addBtn.Click += delegate { ConfirmSelection(false); };
            buttons.Controls.AddRange(new Control[] { pickImageBtn, addBtn, cancelBtn });

            root.Controls.Add(segWrap, 0, 0);
            root.Controls.Add(contentHost, 0, 1);
            root.Controls.Add(trayCard, 0, 2);
            root.Controls.Add(statusLabel, 0, 3);
            root.Controls.Add(buttons, 0, 4);
            Controls.Add(root);
            AcceptButton = pickImageBtn;
            CancelButton = cancelBtn;

            SyncModePanels();
            ConfigureLayout(root, buttons, delegate(int width) { return 392; });
        }

        static string EllipsisText(string s, int maxChars) {
            if (String.IsNullOrEmpty(s)) return "";
            return s.Length <= maxChars ? s : (s.Substring(0, Math.Max(1, maxChars - 1)) + "…");
        }

        void ShowThemedDropdown(Control anchor, ContextMenuStrip menu) {
            ThemedDropdownHelper.ShowToggleMenu(this, anchor, menu, "showcase_dlg_menu");
        }

        Label MakeFieldLabel(string text, Color bg) {
            var lbl = Caption(text, false, false, false);
            lbl.BackColor = bg;
            lbl.Dock = DockStyle.Fill;
            lbl.TextAlign = ContentAlignment.MiddleLeft;
            lbl.Margin = Padding.Empty;
            return lbl;
        }

        void BuildHardwareChoices() {
            hardwareChoices.Clear();
            selectedHardwareIndices.Clear();
            var scanned = LocalHardwareShowcaseScanner.Scan(existingPref);
            for (int i = 0; i < scanned.Count; i++) {
                var ch = scanned[i];
                if (ch == null) continue;
                hardwareChoices.Add(ch);
                if (!ch.AlreadyAdded && (ch.Priority == 10 || (ch.Kind == "gpu" && ch.Priority < 40))) {
                    selectedHardwareIndices.Add(hardwareChoices.Count - 1);
                }
            }
            if (selectedHardwareIndices.Count == 0) {
                for (int i = 0; i < hardwareChoices.Count; i++) {
                    if (!hardwareChoices[i].AlreadyAdded) {
                        selectedHardwareIndices.Add(i);
                        break;
                    }
                }
            }
        }

        void PopulateHardwareList(Color hostSurface) {
            while (hardwareListHost.Controls.Count > 0) {
                var old = hardwareListHost.Controls[0];
                hardwareListHost.Controls.RemoveAt(0);
                old.Dispose();
            }
            if (hardwareChoices.Count == 0) {
                var emptyLbl = Caption("当前未扫描到本机显示器、显卡或处理器信息。\n请切换至「本机音频快导」或「手动添加设备」。", false, true);
                emptyLbl.BackColor = hostSurface;
                emptyLbl.Dock = DockStyle.Top;
                emptyLbl.Height = 64;
                emptyLbl.TextAlign = ContentAlignment.MiddleCenter;
                hardwareListHost.Controls.Add(emptyLbl);
                return;
            }
            for (int i = hardwareChoices.Count - 1; i >= 0; i--) {
                int idx = i;
                var choice = hardwareChoices[idx];
                bool hovered = false;
                var row = new BufferedPanel {
                    Dock = DockStyle.Top,
                    Height = 48,
                    BackColor = hostSurface,
                    Cursor = NativeCursors.Hand,
                    Margin = new Padding(0, 0, 0, 4)
                };
                row.MouseEnter += delegate { hovered = true; row.Invalidate(); };
                row.MouseLeave += delegate { hovered = false; row.Invalidate(); };
                row.MouseUp += delegate(object sender, MouseEventArgs e) {
                    if (e.Button == MouseButtons.Left) {
                        if (selectedHardwareIndices.Contains(idx)) selectedHardwareIndices.Remove(idx);
                        else selectedHardwareIndices.Add(idx);
                        statusLabel.Visible = false;
                        SyncTrayToggleEnabled();
                        row.Invalidate();
                    }
                };
                row.Paint += delegate(object sender, PaintEventArgs e) {
                    var g = e.Graphics;
                    g.Clear(hostSurface);
                    float sc = ControlCenterTokens.ScaleFor(row, 1f);
                    var st = g.Save();
                    g.ScaleTransform(sc, sc);
                    try {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                        using (CompactRenderer.BeginControlTextSurface(g)) {
                            float lw = row.Width / sc, lh = row.Height / sc;
                            bool sel = selectedHardwareIndices.Contains(idx);
                            var r = new RectangleF(2f, 2f, Math.Max(10f, lw - 4f), Math.Max(10f, lh - 4f));
                            Color fill = sel
                                ? (VisualDesign.HighContrast ? SystemColors.Highlight : ThemePalette.Blend(hostSurface, palette.Accent, dark ? 30 : 18))
                                : (hovered && !VisualDesign.HighContrast ? ThemePalette.Blend(hostSurface, palette.Foreground, dark ? 14 : 8) : (dark ? palette.RaisedSurface : Color.White));
                            CompactRenderer.Fill(g, r, fill, 8f);
                            using (var path = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 8f))
                            using (var pen = new Pen(sel ? (VisualDesign.HighContrast ? SystemColors.HighlightText : palette.Accent) : Color.FromArgb(dark ? 62 : 44, palette.Border), sel ? 1.4f : 1f)) {
                                g.DrawPath(pen, path);
                            }
                            Color fg = sel && VisualDesign.HighContrast ? SystemColors.HighlightText : palette.Foreground;
                            Color mut = sel && VisualDesign.HighContrast ? SystemColors.HighlightText : ControlCenterTokens.SecondaryText(palette, dark);
                            CompactRenderer.DrawSymbol(g, ControlCenterTokens.SymbolForKind(choice.Kind), new RectangleF(12f, (lh - 16f) / 2f, 16f, 16f), sel ? (VisualDesign.HighContrast ? fg : palette.Accent) : fg);
                            float rightTagW = choice.AlreadyAdded ? 76f : 30f;
                            float textW = Math.Max(40f, lw - 46f - rightTagW);
                            CompactRenderer.DrawLabel(g, choice.Name, new RectangleF(36f, 6f, textW, 20f), 12f, sel, fg, StringAlignment.Near);
                            string subLine = ShowcaseKindCatalog.LabelFor(choice.Kind) + (String.IsNullOrEmpty(choice.Subtitle) ? "" : (" · " + choice.Subtitle));
                            CompactRenderer.DrawLabel(g, subLine, new RectangleF(36f, 25f, textW, 17f), 11f, false, mut, StringAlignment.Near);
                            if (choice.AlreadyAdded) {
                                CompactRenderer.DrawLabel(g, "已添加", new RectangleF(lw - 76f, 0f, 46f, lh), 11f, false, mut, StringAlignment.Center);
                            }
                            var chkRect = new RectangleF(lw - 28f, (lh - 16f) / 2f, 16f, 16f);
                            if (sel) {
                                CompactRenderer.DrawSymbol(g, "check-circle", chkRect, VisualDesign.HighContrast ? fg : palette.Accent);
                            } else {
                                using (var cPath = VisualDesign.RoundRect(chkRect.X + 1f, chkRect.Y + 1f, chkRect.Width - 2f, chkRect.Height - 2f, 4f))
                                using (var cPen = new Pen(Color.FromArgb(dark ? 110 : 90, palette.Border), 1.2f)) {
                                    g.DrawPath(cPen, cPath);
                                }
                            }
                        }
                    } finally { g.Restore(st); }
                };
                hardwareListHost.Controls.Add(row);
            }
        }

        void BuildAudioChoices() {
            audioChoices.Clear();
            renderEndpoints.Clear();
            captureEndpoints.Clear();
            if (audio == null || audio.Devices == null) return;

            for (int i = 0; i < audio.Devices.Length; i++) {
                var d = audio.Devices[i];
                if (d == null || String.IsNullOrWhiteSpace(d.Id)) continue;
                if (d.Flow == 0) renderEndpoints.Add(d);
                else if (d.Flow == 1) captureEndpoints.Add(d);
            }

            // Detect matching interface names so USB headsets / mics with both render+capture can be imported as one combo card
            var matchedCapture = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < renderEndpoints.Count; i++) {
                var ren = renderEndpoints[i];
                AudioDeviceChoice pairedCap = null;
                if (!String.IsNullOrWhiteSpace(ren.InterfaceName)) {
                    for (int j = 0; j < captureEndpoints.Count; j++) {
                        var cap = captureEndpoints[j];
                        if (!String.IsNullOrWhiteSpace(cap.InterfaceName) &&
                            String.Equals(cap.InterfaceName.Trim(), ren.InterfaceName.Trim(), StringComparison.OrdinalIgnoreCase)) {
                            pairedCap = cap;
                            break;
                        }
                    }
                }
                bool isHead = AudioControl.IsHeadphone(ren.FormFactor);
                string renName = String.IsNullOrWhiteSpace(ren.Name) ? "音频输出设备" : ren.Name.Trim();
                bool isDefOut = AudioControl.SameId(audio.ConsoleOutputId, ren.Id);
                if (pairedCap != null && isHead) {
                    matchedCapture.Add(pairedCap.Id);
                    string comboKey = DeviceSettings.BuildAudioShowcaseKey(ren.Id);
                    bool added = DeviceSettings.FindShowcaseDevice(existingPref, comboKey) != null;
                    string st = isDefOut ? "默认输出" : "输出就绪";
                    if (pairedCap.Muted == true) st += " · 麦克风已静音";
                    else if (AudioControl.SameId(audio.ConsoleInputId, pairedCap.Id)) st += " · 默认麦";
                    audioChoices.Add(new AudioImportChoice {
                        DisplayName = renName,
                        EndpointId = ren.Id,
                        SecondaryEndpointId = pairedCap.Id,
                        Role = "combo",
                        Kind = "headset",
                        StateLabel = st,
                        AlreadyAdded = added
                    });
                } else {
                    string key = DeviceSettings.BuildAudioShowcaseKey(ren.Id);
                    bool added = DeviceSettings.FindShowcaseDevice(existingPref, key) != null;
                    audioChoices.Add(new AudioImportChoice {
                        DisplayName = renName,
                        EndpointId = ren.Id,
                        Role = "output",
                        Kind = isHead ? "headset" : "speaker",
                        StateLabel = isDefOut ? "当前默认输出" : "输出设备",
                        AlreadyAdded = added
                    });
                }
            }
            for (int j = 0; j < captureEndpoints.Count; j++) {
                var cap = captureEndpoints[j];
                if (matchedCapture.Contains(cap.Id)) continue;
                string key = DeviceSettings.BuildAudioShowcaseKey(cap.Id);
                bool added = DeviceSettings.FindShowcaseDevice(existingPref, key) != null;
                string capName = String.IsNullOrWhiteSpace(cap.Name) ? "麦克风" : cap.Name.Trim();
                bool isDefIn = AudioControl.SameId(audio.ConsoleInputId, cap.Id);
                string st = cap.Muted == true ? (isDefIn ? "默认麦 · 已静音" : "已静音") : (isDefIn ? "当前默认麦克风" : "麦克风输入");
                audioChoices.Add(new AudioImportChoice {
                    DisplayName = capName,
                    EndpointId = cap.Id,
                    Role = "input",
                    Kind = "mic",
                    StateLabel = st,
                    AlreadyAdded = added
                });
            }
            if (audioChoices.Count > 0) {
                selectedAudioIndex = 0;
                for (int i = 0; i < audioChoices.Count; i++) {
                    if (!audioChoices[i].AlreadyAdded) { selectedAudioIndex = i; break; }
                }
            }
        }

        void PopulateAudioList(Color hostSurface) {
            while (audioListHost.Controls.Count > 0) {
                var old = audioListHost.Controls[0];
                audioListHost.Controls.RemoveAt(0);
                old.Dispose();
            }
            if (audioChoices.Count == 0) {
                var emptyLbl = Caption("当前未读取到活动音频设备。\n请先切换到「手动添加设备」，或在控制中心刷新音频状态后再试。", false, true);
                emptyLbl.BackColor = hostSurface;
                emptyLbl.Dock = DockStyle.Top;
                emptyLbl.Height = 64;
                emptyLbl.TextAlign = ContentAlignment.MiddleCenter;
                audioListHost.Controls.Add(emptyLbl);
                return;
            }
            var rowControls = new List<Panel>();
            for (int i = audioChoices.Count - 1; i >= 0; i--) {
                int idx = i;
                var choice = audioChoices[idx];
                bool hovered = false;
                var row = new BufferedPanel {
                    Dock = DockStyle.Top,
                    Height = 48,
                    BackColor = hostSurface,
                    Cursor = NativeCursors.Hand,
                    Margin = new Padding(0, 0, 0, 4)
                };
                row.MouseEnter += delegate { hovered = true; row.Invalidate(); };
                row.MouseLeave += delegate { hovered = false; row.Invalidate(); };
                row.MouseUp += delegate(object sender, MouseEventArgs e) {
                    if (e.Button == MouseButtons.Left) {
                        selectedAudioIndex = idx;
                        statusLabel.Visible = false;
                        SyncTrayToggleEnabled();
                        for (int k = 0; k < rowControls.Count; k++) rowControls[k].Invalidate();
                    }
                };
                row.Paint += delegate(object sender, PaintEventArgs e) {
                    var g = e.Graphics;
                    g.Clear(hostSurface);
                    float sc = ControlCenterTokens.ScaleFor(row, 1f);
                    var st = g.Save();
                    g.ScaleTransform(sc, sc);
                    try {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                        using (CompactRenderer.BeginControlTextSurface(g)) {
                            float lw = row.Width / sc, lh = row.Height / sc;
                            bool sel = idx == selectedAudioIndex;
                            var r = new RectangleF(2f, 2f, Math.Max(10f, lw - 4f), Math.Max(10f, lh - 4f));
                            Color fill = sel
                                ? (VisualDesign.HighContrast ? SystemColors.Highlight : ThemePalette.Blend(hostSurface, palette.Accent, dark ? 30 : 18))
                                : (hovered && !VisualDesign.HighContrast ? ThemePalette.Blend(hostSurface, palette.Foreground, dark ? 14 : 8) : (dark ? palette.RaisedSurface : Color.White));
                            CompactRenderer.Fill(g, r, fill, 8f);
                            using (var path = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 8f))
                            using (var pen = new Pen(sel ? (VisualDesign.HighContrast ? SystemColors.HighlightText : palette.Accent) : Color.FromArgb(dark ? 62 : 44, palette.Border), sel ? 1.4f : 1f)) {
                                g.DrawPath(pen, path);
                            }
                            Color fg = sel && VisualDesign.HighContrast ? SystemColors.HighlightText : palette.Foreground;
                            Color mut = sel && VisualDesign.HighContrast ? SystemColors.HighlightText : ControlCenterTokens.SecondaryText(palette, dark);
                            string sym = choice.Kind == "mic" ? "mic" : (choice.Kind == "headset" ? "headset" : "speaker");
                            CompactRenderer.DrawSymbol(g, sym, new RectangleF(12f, (lh - 16f) / 2f, 16f, 16f), sel ? (VisualDesign.HighContrast ? fg : palette.Accent) : fg);
                            float rightTagW = choice.AlreadyAdded ? 58f : 26f;
                            float textW = Math.Max(40f, lw - 46f - rightTagW);
                            CompactRenderer.DrawLabel(g, choice.DisplayName, new RectangleF(36f, 6f, textW, 20f), 12f, sel, fg, StringAlignment.Near);
                            string roleText = choice.Role == "combo" ? "输出 + 麦克风" : (choice.Role == "input" ? "音频输入" : "音频输出");
                            CompactRenderer.DrawLabel(g, roleText + " · " + choice.StateLabel, new RectangleF(36f, 25f, textW, 17f), 11f, false, mut, StringAlignment.Near);
                            if (choice.AlreadyAdded) {
                                CompactRenderer.DrawLabel(g, "已添加", new RectangleF(lw - 58f, 0f, 50f, lh), 11f, false, mut, StringAlignment.Center);
                            } else if (sel) {
                                CompactRenderer.DrawSymbol(g, "check-circle", new RectangleF(lw - 28f, (lh - 16f) / 2f, 16f, 16f), VisualDesign.HighContrast ? fg : palette.Accent);
                            }
                        }
                    } finally { g.Restore(st); }
                };
                rowControls.Add(row);
                audioListHost.Controls.Add(row);
            }
        }

        void SyncModePanels() {
            hardwareModePanel.Visible = activeMode == 0;
            audioModePanel.Visible = activeMode == 1;
            manualModePanel.Visible = activeMode == 2;
            statusLabel.Visible = false;
            SyncTrayToggleEnabled();
        }

        void SyncTrayToggleEnabled() {
            traySyncToggle.Enabled = true;
            traySyncHint.Text = "同步至托盘弹出面板（绝不进入任务栏电量或小组件）";
            if (activeMode == 0) {
                int selCount = selectedHardwareIndices.Count;
                if (selCount > 1) {
                    pickImageBtn.Text = "添加并选图";
                    addBtn.Text = "批量添加 (" + selCount + ")";
                    return;
                }
                if (selCount == 1) {
                    int singleIdx = -1;
                    foreach (int si in selectedHardwareIndices) { singleIdx = si; break; }
                    bool updatingHw = singleIdx >= 0 && singleIdx < hardwareChoices.Count && hardwareChoices[singleIdx].AlreadyAdded;
                    pickImageBtn.Text = updatingHw ? "更新并选图" : "添加并选图";
                    addBtn.Text = updatingHw ? "更新卡片" : "直接添加";
                    return;
                }
                pickImageBtn.Text = "添加并选图";
                addBtn.Text = "直接添加";
                return;
            }
            bool updatingExisting = activeMode == 1
                && selectedAudioIndex >= 0 && selectedAudioIndex < audioChoices.Count
                && audioChoices[selectedAudioIndex].AlreadyAdded;
            pickImageBtn.Text = updatingExisting ? "更新并选图" : "添加并选图";
            addBtn.Text = updatingExisting ? "更新卡片" : "直接添加";
        }

        void ConfirmSelection(bool pickImage) {
            statusLabel.Visible = false;
            var entries = new List<ShowcaseDeviceEntry>();
            if (activeMode == 0) {
                if (selectedHardwareIndices.Count == 0) {
                    statusLabel.Text = "请先勾选至少一台要导入的本机硬件，或切换至其他分页。";
                    statusLabel.Visible = true;
                    return;
                }
                for (int i = 0; i < hardwareChoices.Count; i++) {
                    if (!selectedHardwareIndices.Contains(i)) continue;
                    var hw = hardwareChoices[i];
                    entries.Add(new ShowcaseDeviceEntry {
                        Id = hw.Id,
                        Name = hw.Name,
                        Kind = ShowcaseKindCatalog.Normalize(hw.Kind),
                        Subtitle = hw.Subtitle,
                        SpecsText = hw.SpecsText,
                        TransportLabel = hw.TransportLabel,
                        AudioRole = "none",
                        ShowInTrayPanel = traySyncToggle.Checked,
                        Hidden = false
                    });
                }
            } else if (activeMode == 1) {
                if (selectedAudioIndex < 0 || selectedAudioIndex >= audioChoices.Count) {
                    statusLabel.Text = "请先选择一台要导入的音频设备，或切换至「手动添加设备」。";
                    statusLabel.Visible = true;
                    return;
                }
                var ch = audioChoices[selectedAudioIndex];
                string id = DeviceSettings.BuildAudioShowcaseKey(ch.EndpointId);
                entries.Add(new ShowcaseDeviceEntry {
                    Id = id,
                    Name = ch.DisplayName,
                    Kind = ch.Kind,
                    Subtitle = ch.Role == "combo" ? "音频外设" : (ch.Role == "input" ? "独立麦克风" : "音频输出"),
                    TransportLabel = "音频外设",
                    AudioRole = ch.Role,
                    OutputEndpointId = (ch.Role == "output" || ch.Role == "combo") ? ch.EndpointId : null,
                    InputEndpointId = ch.Role == "input" ? ch.EndpointId : (ch.Role == "combo" ? ch.SecondaryEndpointId : null),
                    ShowInTrayPanel = traySyncToggle.Checked,
                    Hidden = false
                });
            } else {
                string cleanName = DeviceSettings.CleanBoundedText(nameBox.ValueText, 48);
                if (String.IsNullOrEmpty(cleanName)) {
                    statusLabel.Text = "请输入设备名称（如“客制化键盘”“桌面音箱”）。";
                    statusLabel.Visible = true;
                    nameBox.InnerBox.Focus();
                    return;
                }
                int kIdx = Math.Max(0, Math.Min(ShowcaseKindCatalog.AllCodes.Length - 1, selectedKindIndex));
                string role = "none";
                string outId = null;
                string inId = null;
                int aIdx = selectedAudioBindIndex;
                if (aIdx > 0 && aIdx <= renderEndpoints.Count) {
                    role = "output";
                    outId = renderEndpoints[aIdx - 1].Id;
                } else if (aIdx > renderEndpoints.Count) {
                    int capIdx = aIdx - 1 - renderEndpoints.Count;
                    if (capIdx >= 0 && capIdx < captureEndpoints.Count) {
                        role = "input";
                        inId = captureEndpoints[capIdx].Id;
                    }
                }
                string sub = DeviceSettings.CleanBoundedText(subtitleBox.ValueText, 64) ?? "桌面展示";
                entries.Add(new ShowcaseDeviceEntry {
                    Id = DeviceSettings.BuildCustomShowcaseKey(),
                    Name = cleanName,
                    Kind = ShowcaseKindCatalog.AllCodes[kIdx],
                    Subtitle = sub,
                    TransportLabel = role == "none" ? "桌面展示" : "音频外设",
                    AudioRole = role,
                    OutputEndpointId = outId,
                    InputEndpointId = inId,
                    ShowInTrayPanel = traySyncToggle.Checked,
                    Hidden = false
                });
            }
            ResultEntries = entries;
            ResultEntry = entries.Count > 0 ? entries[0] : null;
            openImagePickerAfter = pickImage;
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void Dispose(bool disposing) {
            try {
                base.Dispose(disposing);
            } finally {
                if (disposing && modeBoldFont != null) {
                    modeBoldFont.Dispose();
                }
            }
        }
    }

    // Non-activating transparent layered preview window that floats smoothly beneath the pointer during card drag-reorder.
    internal sealed class DragCardPreviewWindow : Form {
        [StructLayout(LayoutKind.Sequential)] struct NativePoint { internal int X, Y; internal NativePoint(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] struct NativeSize { internal int W, H; internal NativeSize(int w, int h) { W = w; H = h; } }
        [StructLayout(LayoutKind.Sequential)] struct NativeBlend { internal byte Operation, Flags, Alpha, Format; }

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref NativePoint dstPos, ref NativeSize size, IntPtr srcDc, ref NativePoint srcPos, int key, ref NativeBlend blend, int flags);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        const int WS_EX_LAYERED = 0x00080000;
        const int WS_EX_TRANSPARENT = 0x00000020;
        const int WS_EX_TOOLWINDOW = 0x00000080;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int ULW_ALPHA = 2;
        const uint SWP_NOSIZE = 0x0001;
        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;

        readonly Bitmap snapshot;
        readonly Point grabOffset;
        Point lastScreenPos;
        bool presented;

        internal DragCardPreviewWindow(Control sourceCard, Point grabOffset) {
            this.grabOffset = grabOffset;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            int w = Math.Max(40, sourceCard != null ? sourceCard.Width : 216);
            int h = Math.Max(40, sourceCard != null ? sourceCard.Height : 222);
            int pad = 16;
            int liftW = (int)Math.Round(w * 1.025f);
            int liftH = (int)Math.Round(h * 1.025f);
            ClientSize = new Size(liftW + pad * 2, liftH + pad * 2);

            snapshot = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(snapshot)) {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                // Dual-layer lifted ambient + contact shadow for crisp floating depth
                using (var shFar = VisualDesign.RoundRect(pad + 1, pad + 8, liftW - 2, liftH - 2, 14f))
                using (var sbFar = new SolidBrush(Color.FromArgb(40, 0, 0, 0))) {
                    g.FillPath(sbFar, shFar);
                }
                using (var shNear = VisualDesign.RoundRect(pad + 1, pad + 4, liftW - 2, liftH - 2, 13f))
                using (var sbNear = new SolidBrush(Color.FromArgb(52, 0, 0, 0))) {
                    g.FillPath(sbNear, shNear);
                }
                if (sourceCard != null && !sourceCard.IsDisposed && sourceCard.Width > 0 && sourceCard.Height > 0) {
                    using (var cardBmp = new Bitmap(w, h, PixelFormat.Format32bppArgb)) {
                        sourceCard.DrawToBitmap(cardBmp, new Rectangle(0, 0, w, h));
                        using (var clip = VisualDesign.RoundRect(pad, pad, liftW, liftH, 12f)) {
                            g.SetClip(clip, CombineMode.Intersect);
                            g.DrawImage(cardBmp, new Rectangle(pad, pad, liftW, liftH));
                            g.ResetClip();
                            using (var rimPen = new Pen(Color.FromArgb(95, 255, 255, 255), 1.2f)) {
                                g.DrawPath(rimPen, clip);
                            }
                        }
                    }
                }
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        internal void ShowAt(Point cursorScreen) {
            var next = new Point(cursorScreen.X - grabOffset.X - 16, cursorScreen.Y - grabOffset.Y - 16);
            lastScreenPos = next;
            Location = next;
            if (!Visible) Show();
            Present(next, 244);
        }

        internal void MoveTo(Point cursorScreen) {
            var next = new Point(cursorScreen.X - grabOffset.X - 16, cursorScreen.Y - grabOffset.Y - 16);
            if (!presented) {
                lastScreenPos = next;
                Location = next;
                Present(next, 244);
                return;
            }
            if (next != lastScreenPos && !IsDisposed && IsHandleCreated) {
                lastScreenPos = next;
                SetWindowPos(Handle, IntPtr.Zero, next.X, next.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }

        void Present(Point screenPos, byte alpha) {
            if (IsDisposed || !IsHandleCreated || snapshot == null) return;
            IntPtr screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) return;
            IntPtr mem = IntPtr.Zero;
            IntPtr hBmp = IntPtr.Zero;
            IntPtr prev = IntPtr.Zero;
            try {
                mem = CreateCompatibleDC(screen);
                if (mem == IntPtr.Zero) return;
                hBmp = snapshot.GetHbitmap(Color.FromArgb(0));
                if (hBmp == IntPtr.Zero) return;
                prev = SelectObject(mem, hBmp);
                var dst = new NativePoint(screenPos.X, screenPos.Y);
                var sz = new NativeSize(snapshot.Width, snapshot.Height);
                var src = new NativePoint(0, 0);
                var blend = new NativeBlend { Operation = 0, Flags = 0, Alpha = alpha, Format = 1 };
                presented = UpdateLayeredWindow(Handle, screen, ref dst, ref sz, mem, ref src, 0, ref blend, ULW_ALPHA);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("drag_preview", "present_err:" + ex.GetType().Name);
            } finally {
                if (prev != IntPtr.Zero && mem != IntPtr.Zero) SelectObject(mem, prev);
                if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
                if (mem != IntPtr.Zero) DeleteDC(mem);
                if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing && snapshot != null) snapshot.Dispose();
            base.Dispose(disposing);
        }
    }

    // High-resolution collector showcase inspector opened from popup "photo" action or Control Center.
    internal sealed class ShowcaseInspectorDialog : ThemedDialog {
        readonly ShowcaseDeviceEntry entry;
        readonly string imagePath;
        readonly string imageFit;
        readonly SupporterBadgeInfo badge;
        readonly ThemePalette palette;
        readonly bool dark;
        Font titleFont;
        Label titleLabel;

        internal ShowcaseInspectorDialog(ShowcaseDeviceEntry entry, string imagePath, string imageFit, SupporterBadgeInfo badge, bool dark, Action openSupportRequested = null)
            : base(dark) {
            this.entry = entry ?? new ShowcaseDeviceEntry { Name = "展示设备" };
            this.imagePath = imagePath;
            this.imageFit = imageFit;
            this.badge = badge;
            this.dark = dark;
            this.palette = ThemePalette.Current(dark);

            Text = (this.entry.Name ?? "设备铭牌") + " · 收藏铭牌";
            Name = "ShowcaseInspectorDialog";
            ClientSize = new Size(460, 440);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;

            string effStyle = this.entry.EffectiveAmbientStyle(badge);
            bool previewCollector = badge == null && ShowcaseDeviceEntry.IsSupporterOnlyAmbientStyle(this.entry.AmbientStyle);
            Color accent = effStyle == "gold" ? Color.FromArgb(245, 196, 81)
                : effStyle == "aurora" ? Color.FromArgb(45, 212, 191)
                : effStyle == "sakura" ? Color.FromArgb(244, 114, 182)
                : effStyle == "cyber" ? Color.FromArgb(34, 211, 238)
                : this.palette.Accent;

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = Padding.Empty, BackColor = Theme.Card };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var hero = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Theme.Card, Margin = new Padding(0, 0, 0, 10) };
            hero.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                var rect = new RectangleF(4f, 4f, Math.Max(20f, hero.Width - 8f), Math.Max(20f, hero.Height - 8f));
                using (var bg = new LinearGradientBrush(rect,
                    Color.FromArgb(dark ? 42 : 24, accent),
                    dark ? Color.FromArgb(22, 26, 36) : Color.FromArgb(246, 248, 252), 135f))
                using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 14f))
                using (var pen = new Pen(Color.FromArgb(dark ? 130 : 95, accent), 1.6f)) {
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                }
                var imgRect = new RectangleF(rect.X + 20f, rect.Y + 18f, rect.Width - 40f, rect.Height - 36f);
                bool drew = !String.IsNullOrEmpty(this.imagePath) && CustomDeviceCardImageStore.TryDrawImageFileForPoster(g, this.imagePath, imgRect, this.imageFit, 12f);
                if (!drew) {
                    string kind = ShowcaseDeviceEntry.NormalizeKind(this.entry.Kind);
                    string sym = kind == "other" ? "info" : kind;
                    float sz = Math.Min(92f, Math.Min(imgRect.Width, imgRect.Height) * 0.52f);
                    CompactRenderer.DrawSymbol(g, sym, new RectangleF(imgRect.X + (imgRect.Width - sz) / 2f, imgRect.Y + (imgRect.Height - sz) / 2f, sz, sz), accent);
                }
            };

            var infoPanel = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Theme.Card,
                Margin = new Padding(4, 0, 4, 8)
            };
            titleFont = new Font(Font.FontFamily, Font.Size + 3f, FontStyle.Bold);
            titleLabel = new Label {
                Text = this.entry.Name + (!String.IsNullOrWhiteSpace(this.entry.BadgeTag) ? "  [" + this.entry.BadgeTag.Trim() + "]" : ""),
                Font = titleFont,
                ForeColor = this.palette.Foreground,
                BackColor = Theme.Card,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 4)
            };
            infoPanel.Controls.Add(titleLabel);
            string specsLine = !String.IsNullOrWhiteSpace(this.entry.SpecsText) ? this.entry.SpecsText.Trim() : (this.entry.Subtitle ?? "桌面外设收藏");
            infoPanel.Controls.Add(Caption(specsLine, false, true));
            string daysText = this.entry.FormatCompanionDays(DateTime.Now);
            string acq = ShowcaseDeviceEntry.CleanIsoDate(this.entry.AcquiredDate);
            if (!String.IsNullOrEmpty(daysText) || acq != null) {
                var meta = Caption((daysText + (acq != null ? (" · 入手于 " + acq) : "")).Trim(' ', '·'), false, true);
                // Collector accents are pastel; darken them for small text on the light card.
                meta.ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText
                    : dark || accent == this.palette.Accent ? accent : ThemePalette.Blend(accent, Color.Black, 140);
                infoPanel.Controls.Add(meta);
            }

            var hintLbl = Caption("该卡片所选「" + this.entry.AmbientStyle + "」为支持者典藏流光质感，赞赏后解锁全套典藏主题、荣誉徽章与一键直连更新。", false, true);
            hintLbl.Visible = previewCollector;
            hintLbl.ForeColor = dark ? Color.FromArgb(245, 196, 81) : Color.FromArgb(148, 92, 10);
            hintLbl.Margin = new Padding(4, 0, 4, 6);

            var buttons = new FlowLayoutPanel {
                AutoSize = true,
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = Theme.Card,
                Margin = Padding.Empty
            };
            var closeBtn = new ThemedButton(Theme, ThemedButtonKind.Primary) { Text = "关闭", DialogResult = DialogResult.Cancel, AutoSize = true };
            buttons.Controls.Add(closeBtn);
            if (previewCollector && openSupportRequested != null) {
                var unlockBtn = new ThemedButton(Theme) { Text = "了解支持者权益", AutoSize = true };
                unlockBtn.Click += delegate { Close(); openSupportRequested(); };
                buttons.Controls.Add(unlockBtn);
            }

            root.Controls.Add(hero, 0, 0);
            root.Controls.Add(infoPanel, 0, 1);
            root.Controls.Add(hintLbl, 0, 2);
            root.Controls.Add(buttons, 0, 3);
            Controls.Add(root);
            CancelButton = closeBtn;
            ConfigureLayout(root, buttons, delegate(int w) { return 360; });
        }

        protected override void Dispose(bool disposing) {
            if (disposing && titleLabel != null && !titleLabel.IsDisposed) {
                titleLabel.Font = null;
            }
            try {
                base.Dispose(disposing);
            } finally {
                if (disposing && titleFont != null) {
                    titleFont.Dispose();
                    titleFont = null;
                }
            }
        }
    }
}
