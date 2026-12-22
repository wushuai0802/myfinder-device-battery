using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // Interactive desk setup poster preview & export dialog (16:9 / 3:4 / 9:16; Bento / Shelf / Grid; custom title).
    internal sealed class DeskSetupPosterDialog : ThemedDialog {
        readonly ThemePalette palette;
        readonly bool dark;
        readonly Font dlgBtnFont;
        readonly IList<DeskSetupPosterItem> items;
        readonly SupporterBadgeInfo supporterBadge;
        readonly Action openSupportRequested;

        readonly BufferedPanel previewPanel;
        readonly Label collectorHintLabel;
        readonly CheckBox detailsCheck;
        readonly CheckBox watermarkCheck;
        readonly List<ControlCenterButton> themeButtons = new List<ControlCenterButton>();
        readonly List<ControlCenterButton> layoutButtons = new List<ControlCenterButton>();
        readonly ControlCenterButton landscapeBtn;
        readonly ControlCenterButton card34Btn;
        readonly ControlCenterButton portraitBtn;
        readonly ControlCenterTextBox customTitleInput;

        string aspectMode = "landscape";
        string layoutMode = "bento";
        string themeId = "obsidian";
        string customTitle = "";
        Bitmap previewBitmap;

        internal DeskSetupPosterDialog(
            ThemePalette palette,
            bool dark,
            IList<DeskSetupPosterItem> items,
            SupporterBadgeInfo supporterBadge,
            Action openSupportRequested)
            : base(dark) {
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.dlgBtnFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            this.items = items ?? new List<DeskSetupPosterItem>();
            this.supporterBadge = supporterBadge;
            this.openSupportRequested = openSupportRequested;

            Text = "生成桌搭电量分享海报";
            Name = "DeskSetupPosterDialog";
            ClientSize = new Size(880, 690);
            BackColor = this.palette.WindowBackground;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;

            HandleCreated += delegate { ThemedTitleBar.Apply(Handle, Theme, this.palette.WindowBackground); };

            var root = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 7,
                Padding = new Padding(18, 14, 18, 14),
                BackColor = this.palette.WindowBackground
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            previewPanel = new BufferedPanel {
                Name = "DeskSetupPosterPreviewPanel",
                Dock = DockStyle.Fill,
                BackColor = dark ? Color.FromArgb(14, 17, 22) : Color.FromArgb(228, 232, 240),
                Margin = new Padding(0, 0, 0, 12)
            };
            previewPanel.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(previewPanel.BackColor);
                if (previewBitmap == null) return;
                float pad = 10f;
                float availW = Math.Max(10f, previewPanel.Width - pad * 2f);
                float availH = Math.Max(10f, previewPanel.Height - pad * 2f);
                float ratio = Math.Min(availW / previewBitmap.Width, availH / previewBitmap.Height);
                float drawW = previewBitmap.Width * ratio;
                float drawH = previewBitmap.Height * ratio;
                float dx = (previewPanel.Width - drawW) / 2f;
                float dy = (previewPanel.Height - drawH) / 2f;
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(previewBitmap, dx, dy, drawW, drawH);
            };
            root.Controls.Add(previewPanel, 0, 0);

            // Row 1: layout mode
            var layoutRow = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = this.palette.WindowBackground,
                Margin = new Padding(0, 0, 0, 6)
            };
            var lyLbl = Caption("版式：", false, false);
            lyLbl.BackColor = this.palette.WindowBackground;
            lyLbl.Margin = new Padding(0, 6, 6, 0);
            layoutRow.Controls.Add(lyLbl);
            for (int i = 0; i < DeskSetupPosterRenderer.AllLayouts.Length; i++) {
                string lm = DeskSetupPosterRenderer.AllLayouts[i];
                string btnName = lm == "bento" ? "PosterLayoutBentoButton"
                    : (lm == "desk" ? "PosterLayoutDeskButton"
                    : (lm == "shelf" ? "PosterLayoutShelfButton" : "PosterLayoutGridButton"));
                var btn = new ControlCenterButton(DeskSetupPosterRenderer.LabelForLayout(lm), this.palette, dark, dlgBtnFont, lm == layoutMode ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary, null, 1f) {
                    Name = btnName,
                    Tag = lm,
                    Margin = new Padding(0, 0, 6, 0)
                };
                btn.Click += delegate {
                    layoutMode = lm;
                    UpdateOptionButtons();
                    RebuildPreview();
                };
                layoutButtons.Add(btn);
                layoutRow.Controls.Add(btn);
            }
            var titleLbl = Caption("标题：", false, false);
            titleLbl.BackColor = this.palette.WindowBackground;
            titleLbl.Margin = new Padding(16, 6, 6, 0);
            customTitleInput = new ControlCenterTextBox("", this.palette, dark, dlgBtnFont, 210, 1f) {
                Name = "PosterCustomTitleInput",
                Margin = new Padding(0, 1, 8, 0),
                BackColor = this.palette.WindowBackground
            };
            customTitleInput.Committed += delegate {
                string next = DeviceSettings.CleanBoundedText(customTitleInput.ValueText, 24) ?? "";
                if (next != customTitle) {
                    customTitle = next;
                    RebuildPreview();
                }
            };
            customTitleInput.InnerBox.TextChanged += delegate {
                string next = DeviceSettings.CleanBoundedText(customTitleInput.ValueText, 24) ?? "";
                if (next != customTitle) {
                    customTitle = next;
                    RebuildPreview();
                }
            };
            var titleHint = Caption("（留空用默认标题）", false, true);
            titleHint.BackColor = this.palette.WindowBackground;
            titleHint.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            titleHint.Margin = new Padding(0, 7, 0, 0);
            layoutRow.Controls.Add(titleLbl);
            layoutRow.Controls.Add(customTitleInput);
            layoutRow.Controls.Add(titleHint);
            root.Controls.Add(layoutRow, 0, 1);

            // Row 2: aspect ratio + options
            var optRow = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = this.palette.WindowBackground,
                Margin = new Padding(0, 0, 0, 6)
            };
            var aspLbl = Caption("画幅：", false, false);
            aspLbl.BackColor = this.palette.WindowBackground;
            aspLbl.Margin = new Padding(0, 6, 6, 0);
            landscapeBtn = new ControlCenterButton("16:9 横版桌面", this.palette, dark, dlgBtnFont, ControlCenterButtonVariant.Primary, null, 1f) { Margin = new Padding(0, 0, 6, 0) };
            card34Btn = new ControlCenterButton("3:4 图文分享", this.palette, dark, dlgBtnFont, ControlCenterButtonVariant.Secondary, null, 1f) { Margin = new Padding(0, 0, 6, 0) };
            card34Btn.Name = "PosterAspect34Button";
            portraitBtn = new ControlCenterButton("9:16 竖版分享", this.palette, dark, dlgBtnFont, ControlCenterButtonVariant.Secondary, null, 1f) { Margin = new Padding(0, 0, 18, 0) };
            landscapeBtn.Click += delegate { aspectMode = "landscape"; UpdateOptionButtons(); RebuildPreview(); };
            card34Btn.Click += delegate { aspectMode = "card34"; UpdateOptionButtons(); RebuildPreview(); };
            portraitBtn.Click += delegate { aspectMode = "portrait"; UpdateOptionButtons(); RebuildPreview(); };
            detailsCheck = new CheckBox { Text = "显示实时电量（取消即纯配置单模式）", Checked = true, AutoSize = true, ForeColor = this.palette.Foreground, BackColor = this.palette.WindowBackground, Margin = new Padding(0, 5, 16, 0) };
            watermarkCheck = new CheckBox { Text = "显示底部水印", Checked = true, AutoSize = true, ForeColor = this.palette.Foreground, BackColor = this.palette.WindowBackground, Margin = new Padding(0, 5, 0, 0) };
            detailsCheck.CheckedChanged += delegate { RebuildPreview(); };
            watermarkCheck.CheckedChanged += delegate { RebuildPreview(); };
            optRow.Controls.AddRange(new Control[] { aspLbl, landscapeBtn, card34Btn, portraitBtn, detailsCheck, watermarkCheck });
            root.Controls.Add(optRow, 0, 2);

            // Row 3: 6 themes
            var themeRow = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = this.palette.WindowBackground,
                Margin = new Padding(0, 0, 0, 6)
            };
            var thLbl = Caption("底纹：", false, false);
            thLbl.BackColor = this.palette.WindowBackground;
            thLbl.Margin = new Padding(0, 6, 6, 0);
            themeRow.Controls.Add(thLbl);
            for (int i = 0; i < DeskSetupPosterRenderer.AllThemes.Length; i++) {
                string tid = DeskSetupPosterRenderer.AllThemes[i];
                bool isCol = DeskSetupPosterRenderer.IsSupporterOnlyTheme(tid);
                string lbl = DeskSetupPosterRenderer.LabelForTheme(tid) + (isCol && supporterBadge == null ? " ★" : "");
                var btn = new ControlCenterButton(lbl, this.palette, dark, dlgBtnFont, tid == themeId ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary, null, 1f);
                btn.Tag = tid;
                btn.Margin = new Padding(0, 0, 6, 4);
                btn.Click += delegate {
                    themeId = tid;
                    UpdateOptionButtons();
                    RebuildPreview();
                };
                themeButtons.Add(btn);
                themeRow.Controls.Add(btn);
            }
            root.Controls.Add(themeRow, 0, 3);

            // Row 4: gentle supporter hint
            collectorHintLabel = Caption("当前预览支持者典藏质感；免费底纹「晨雾白 / 深空曜石」随时可高清导出，支持项目后解锁全部典藏底纹与专属落款。", false, true);
            collectorHintLabel.BackColor = this.palette.WindowBackground;
            collectorHintLabel.AutoSize = true;
            collectorHintLabel.ForeColor = dark ? Color.FromArgb(245, 196, 81) : Color.FromArgb(148, 92, 10);
            collectorHintLabel.Visible = false;
            collectorHintLabel.Margin = new Padding(2, 0, 2, 8);
            collectorHintLabel.Cursor = NativeCursors.Hand;
            collectorHintLabel.Click += delegate {
                if (this.openSupportRequested != null) {
                    Close();
                    this.openSupportRequested();
                }
            };
            root.Controls.Add(collectorHintLabel, 0, 4);

            // Row 5: spacer reserved cleanly
            root.Controls.Add(new Panel { Height = 0, Dock = DockStyle.Top, BackColor = this.palette.WindowBackground, Margin = Padding.Empty }, 0, 5);

            // Row 6: footer actions
            var foot = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = this.palette.WindowBackground,
                Margin = Padding.Empty
            };
            var closeBtn = new ThemedButton(Theme) { Text = "关闭", DialogResult = DialogResult.Cancel, AutoSize = true };
            var saveBtn = new ThemedButton(Theme, ThemedButtonKind.Primary) { Name = "DeskSetupPosterSaveButton", Text = "保存高清 PNG", AutoSize = true };
            var copyBtn = new ThemedButton(Theme) { Name = "DeskSetupPosterCopyButton", Text = "复制到剪贴板", AutoSize = true };
            saveBtn.Click += delegate { ExportPoster(false); };
            copyBtn.Click += delegate { ExportPoster(true); };
            foot.Controls.Add(closeBtn);
            foot.Controls.Add(saveBtn);
            foot.Controls.Add(copyBtn);
            root.Controls.Add(foot, 0, 6);

            CancelButton = closeBtn;
            Controls.Add(root);
            RebuildPreview();
        }

        DeskSetupPosterOptions BuildOptions() {
            return new DeskSetupPosterOptions {
                AspectMode = aspectMode,
                LayoutMode = layoutMode,
                ThemeId = themeId,
                CustomTitle = customTitle,
                ShowBatteryDetails = detailsCheck.Checked,
                ShowWatermark = watermarkCheck.Checked,
                SupporterBadge = supporterBadge,
                GeneratedAtLocal = DateTime.Now
            };
        }

        void UpdateOptionButtons() {
            landscapeBtn.SetVariant(aspectMode == "landscape" ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary);
            card34Btn.SetVariant(aspectMode == "card34" ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary);
            portraitBtn.SetVariant(aspectMode == "portrait" ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary);
            for (int i = 0; i < layoutButtons.Count; i++) {
                var btn = layoutButtons[i];
                string lm = btn.Tag as string;
                btn.SetVariant(String.Equals(lm, layoutMode, StringComparison.OrdinalIgnoreCase)
                    ? ControlCenterButtonVariant.Primary
                    : ControlCenterButtonVariant.Secondary);
            }
            for (int i = 0; i < themeButtons.Count; i++) {
                var btn = themeButtons[i];
                string tid = btn.Tag as string;
                btn.SetVariant(String.Equals(tid, themeId, StringComparison.OrdinalIgnoreCase)
                    ? ControlCenterButtonVariant.Primary
                    : ControlCenterButtonVariant.Secondary);
            }
            collectorHintLabel.Visible = supporterBadge == null && DeskSetupPosterRenderer.IsSupporterOnlyTheme(themeId);
        }

        void RebuildPreview() {
            bool portrait = aspectMode == "portrait";
            bool card34 = aspectMode == "card34";
            int pw = portrait ? 405 : (card34 ? 480 : 768);
            int ph = portrait ? 720 : (card34 ? 640 : 432);
            var next = DeskSetupPosterRenderer.Render(items, BuildOptions(), pw, ph);
            var old = previewBitmap;
            previewBitmap = next;
            if (old != null) old.Dispose();
            collectorHintLabel.Visible = supporterBadge == null && DeskSetupPosterRenderer.IsSupporterOnlyTheme(themeId);
            previewPanel.Invalidate();
        }

        void ExportPoster(bool copyToClipboard) {
            if (supporterBadge == null && DeskSetupPosterRenderer.IsSupporterOnlyTheme(themeId)) {
                MessageBox.Show(this, "当前选中的是支持者典藏质感底纹。\n\n你可以切换至免费的「晨雾白 / 深空曜石」直接高清导出，或在「诊断与反馈」支持项目解锁全部典藏质感与专属荣誉落款。", "典藏质感提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try {
                using (var full = DeskSetupPosterRenderer.Render(items, BuildOptions())) {
                    if (copyToClipboard) {
                        Clipboard.SetImage(full);
                        MessageBox.Show(this, "高清桌搭海报已复制到剪贴板，可直接粘贴发送！", "复制成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    } else {
                        using (var dlg = new SaveFileDialog {
                            Title = "保存桌搭电量分享海报",
                            Filter = "PNG 图片 (*.png)|*.png",
                            FileName = "MyFinder-DeskSetup-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".png"
                        }) {
                            if (dlg.ShowDialog(this) == DialogResult.OK) {
                                full.Save(dlg.FileName, ImageFormat.Png);
                                MessageBox.Show(this, "已保存高清桌搭海报：\n" + dlg.FileName, "保存成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                            }
                        }
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("desk_poster", "export_err:" + ex.GetType().Name);
                MessageBox.Show(this, "导出海报失败：" + ex.Message, "导出失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                if (previewBitmap != null) {
                    previewBitmap.Dispose();
                    previewBitmap = null;
                }
                if (dlgBtnFont != null) {
                    dlgBtnFont.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }
}
