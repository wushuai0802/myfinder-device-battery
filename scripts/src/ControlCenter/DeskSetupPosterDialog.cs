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
        Font dlgBtnFont;
        readonly IList<DeskSetupPosterItem> items;
        readonly SupporterBadgeInfo supporterBadge;
        readonly Action openSupportRequested;

        readonly BufferedPanel previewPanel;
        readonly Label collectorHintLabel;
        readonly CheckBox detailsCheck;
        readonly CheckBox watermarkCheck;
        readonly List<ControlCenterButton> themeButtons = new List<ControlCenterButton>();
        readonly List<ControlCenterButton> layoutButtons = new List<ControlCenterButton>();
        readonly List<ControlCenterButton> stampButtons = new List<ControlCenterButton>();
        readonly ControlCenterButton landscapeBtn;
        readonly ControlCenterButton card34Btn;
        readonly ControlCenterButton portraitBtn;
        readonly ControlCenterTextBox customTitleInput;

        string aspectMode = "landscape";
        string layoutMode = "bento";
        string themeId = "obsidian";
        string stampMode = DeskSetupPosterRenderer.StampNone;
        string customTitle = "";
        bool updatingWatermarkCheck;
        Bitmap previewBitmap;

        internal string ActiveStampMode { get { return stampMode; } }
        internal bool IsCollectorHintVisible { get { return collectorHintLabel != null && collectorHintLabel.Visible; } }
        internal string CollectorHintText { get { return collectorHintLabel != null ? collectorHintLabel.Text : ""; } }

        internal DeskSetupPosterDialog(
            ThemePalette palette,
            bool dark,
            IList<DeskSetupPosterItem> items,
            SupporterBadgeInfo supporterBadge,
            Action openSupportRequested)
            : base(dark) {
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.dlgBtnFont = new Font("Microsoft YaHei UI", VisualDesign.LargeFont ? 13.5f : 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
            this.items = items ?? new List<DeskSetupPosterItem>();
            this.supporterBadge = supporterBadge;
            this.openSupportRequested = openSupportRequested;
            if (SupporterEntitlements.CanUseFounderWaxSealStamp(supporterBadge)) {
                this.stampMode = DeskSetupPosterRenderer.StampFounder;
            } else if (SupporterEntitlements.CanUseCoffeePosterStamp(supporterBadge)) {
                this.stampMode = DeskSetupPosterRenderer.StampCoffee;
            } else {
                this.stampMode = DeskSetupPosterRenderer.StampNone;
            }

            Text = Localization.T("poster.dialog.title", "生成桌搭电量分享海报");
            Name = "DeskSetupPosterDialog";
            ClientSize = new Size(880, 728);
            Padding = new Padding(18, 14, 18, 14);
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
                RowCount = 8,
                Padding = Padding.Empty,
                Margin = Padding.Empty,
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
            bool canRemoveWatermark = SupporterEntitlements.CanExportWatermarkFreeHdPoster(this.supporterBadge);
            string wmText = canRemoveWatermark ? "显示底部水印" : "显示底部水印（支持者可去水印）"; // hygiene:allow-cjk
            watermarkCheck = new CheckBox { Name = "PosterWatermarkCheckBox", Text = wmText, Checked = true, AutoSize = true, ForeColor = this.palette.Foreground, BackColor = this.palette.WindowBackground, Margin = new Padding(0, 5, 0, 0) };
            detailsCheck.CheckedChanged += delegate { RebuildPreview(); };
            watermarkCheck.CheckedChanged += delegate {
                if (updatingWatermarkCheck) return;
                if (!SupporterEntitlements.CanExportWatermarkFreeHdPoster(this.supporterBadge) && !watermarkCheck.Checked) {
                    updatingWatermarkCheck = true;
                    try { watermarkCheck.Checked = true; } finally { updatingWatermarkCheck = false; }
                    UpdateCollectorHint(true);
                    return;
                }
                RebuildPreview();
            };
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
                bool themeLocked = isCol && !SupporterEntitlements.CanExportWatermarkFreeHdPoster(this.supporterBadge);
                string lbl = DeskSetupPosterRenderer.LabelForTheme(tid) + (themeLocked ? " ✦" : "");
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

            // Row 4: 4-tier commemorative stamp & gold frame selector
            var stampRow = new FlowLayoutPanel {
                Name = "DeskSetupPosterStampRow",
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = this.palette.WindowBackground,
                Margin = new Padding(0, 0, 0, 6)
            };
            var stLbl = Caption("印章：", false, false); // hygiene:allow-cjk
            stLbl.BackColor = this.palette.WindowBackground;
            stLbl.Margin = new Padding(0, 6, 6, 0);
            stampRow.Controls.Add(stLbl);
            for (int i = 0; i < DeskSetupPosterRenderer.AllStampModes.Length; i++) {
                string sm = DeskSetupPosterRenderer.AllStampModes[i];
                bool locked = !DeskSetupPosterRenderer.CanUseStampMode(this.supporterBadge, sm);
                int reqRank = DeskSetupPosterRenderer.RequiredTierRankForStamp(sm);
                string lockSuffix = locked ? (" · " + SupporterEntitlements.UnlockBadgeText(reqRank)) : "";
                string btnName = sm == DeskSetupPosterRenderer.StampFounder
                    ? "PosterStampFounderButton"
                    : (sm == DeskSetupPosterRenderer.StampCoffee ? "PosterStampCoffeeButton" : "PosterStampNoneButton");
                var btn = new ControlCenterButton(DeskSetupPosterRenderer.LabelForStampMode(sm) + lockSuffix, this.palette, dark, dlgBtnFont, sm == stampMode ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary, null, 1f) {
                    Name = btnName,
                    Tag = sm,
                    Margin = new Padding(0, 0, 6, 4)
                };
                btn.Click += delegate {
                    SelectStampMode(sm);
                };
                stampButtons.Add(btn);
                stampRow.Controls.Add(btn);
            }
            root.Controls.Add(stampRow, 0, 4);

            // Row 5: gentle supporter upgrade hint (clickable -> Support page)
            collectorHintLabel = Caption("当前预览典藏质感；点击此处前往支持页了解并解锁对应档位权益。", false, true); // hygiene:allow-cjk
            collectorHintLabel.Name = "DeskSetupPosterCollectorHint";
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
            root.Controls.Add(collectorHintLabel, 0, 5);

            // Row 6: spacer reserved cleanly
            root.Controls.Add(new Panel { Height = 0, Dock = DockStyle.Top, BackColor = this.palette.WindowBackground, Margin = Padding.Empty }, 0, 6);

            // Row 7: footer actions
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
            root.Controls.Add(foot, 0, 7);

            CancelButton = closeBtn;
            Controls.Add(root);
            ConfigureLayout(root, foot, delegate(int width) {
                float sc = Math.Max(1f, DialogDpi.Scale(this));
                int safeW = Math.Max(260, width);
                int optsH = layoutRow.GetPreferredSize(new Size(safeW, 0)).Height + layoutRow.Margin.Vertical
                    + optRow.GetPreferredSize(new Size(safeW, 0)).Height + optRow.Margin.Vertical
                    + themeRow.GetPreferredSize(new Size(safeW, 0)).Height + themeRow.Margin.Vertical
                    + stampRow.GetPreferredSize(new Size(safeW, 0)).Height + stampRow.Margin.Vertical
                    + (collectorHintLabel.Visible ? (collectorHintLabel.GetPreferredSize(new Size(safeW, 0)).Height + collectorHintLabel.Margin.Vertical) : 0);
                return optsH + (int)Math.Round(240f * sc);
            });
            RebuildPreview();
        }

        protected override void OnDpiScaled(float scale) {
            base.OnDpiScaled(scale);
            float sc = Math.Max(1f, Math.Min(5f, scale));
            var oldFont = dlgBtnFont;
            dlgBtnFont = new Font("Microsoft YaHei UI", (VisualDesign.LargeFont ? 13.5f : 12.5f) * sc, FontStyle.Regular, GraphicsUnit.Pixel);
            if (landscapeBtn != null && !landscapeBtn.IsDisposed) landscapeBtn.SetFontAndScale(dlgBtnFont, sc);
            if (card34Btn != null && !card34Btn.IsDisposed) card34Btn.SetFontAndScale(dlgBtnFont, sc);
            if (portraitBtn != null && !portraitBtn.IsDisposed) portraitBtn.SetFontAndScale(dlgBtnFont, sc);
            for (int i = 0; i < layoutButtons.Count; i++) {
                if (layoutButtons[i] != null && !layoutButtons[i].IsDisposed) layoutButtons[i].SetFontAndScale(dlgBtnFont, sc);
            }
            for (int i = 0; i < themeButtons.Count; i++) {
                if (themeButtons[i] != null && !themeButtons[i].IsDisposed) themeButtons[i].SetFontAndScale(dlgBtnFont, sc);
            }
            for (int i = 0; i < stampButtons.Count; i++) {
                if (stampButtons[i] != null && !stampButtons[i].IsDisposed) stampButtons[i].SetFontAndScale(dlgBtnFont, sc);
            }
            if (customTitleInput != null && !customTitleInput.IsDisposed) {
                customTitleInput.SetFontAndScale(dlgBtnFont, 210, sc);
            }
            if (oldFont != null) oldFont.Dispose();
        }

        internal void SelectStampMode(string mode) {
            stampMode = DeskSetupPosterRenderer.NormalizeStampMode(mode);
            if (stampMode == DeskSetupPosterRenderer.StampAuto) stampMode = DeskSetupPosterRenderer.StampNone;
            UpdateOptionButtons();
            RebuildPreview();
        }

        DeskSetupPosterOptions BuildOptions(bool allowLockedPreview) {
            return new DeskSetupPosterOptions {
                AspectMode = aspectMode,
                LayoutMode = layoutMode,
                ThemeId = themeId,
                StampMode = stampMode,
                AllowStampPreview = allowLockedPreview,
                CustomTitle = customTitle,
                ShowBatteryDetails = detailsCheck.Checked,
                ShowWatermark = watermarkCheck.Checked,
                SupporterBadge = supporterBadge,
                GeneratedAtLocal = DateTime.Now
            };
        }

        void UpdateCollectorHint(bool fromWatermarkAttempt) {
            bool themeLocked = !SupporterEntitlements.CanExportWatermarkFreeHdPoster(supporterBadge)
                && DeskSetupPosterRenderer.IsSupporterOnlyTheme(themeId);
            bool stampLocked = !DeskSetupPosterRenderer.CanUseStampMode(supporterBadge, stampMode);
            if (stampLocked) {
                if (stampMode == DeskSetupPosterRenderer.StampFounder) {
                    collectorHintLabel.Text = "★ 18K 鎏金火漆编号印章与曜金双细线画框为核心赞助者（曜金顶配）独占预览；点击此处直达支持页升档解锁。"; // hygiene:allow-cjk
                } else {
                    collectorHintLabel.Text = "☕ 咖啡支持者纪念印章需「咖啡支持者（¥9.90）」及以上档位解锁导出；点击此处直达支持页升档。"; // hygiene:allow-cjk
                }
                collectorHintLabel.Visible = true;
            } else if (themeLocked) {
                collectorHintLabel.Text = "当前预览支持者典藏底纹；免费底纹「晨雾白 / 深空曜石」随时可高清导出，点击此处直达支持页解锁全部典藏底纹与去水印。"; // hygiene:allow-cjk
                collectorHintLabel.Visible = true;
            } else if (fromWatermarkAttempt && !SupporterEntitlements.CanExportWatermarkFreeHdPoster(supporterBadge)) {
                collectorHintLabel.Text = "免费版海报保留克制项目水印；成为支持者（¥1 起）即可关闭水印并解锁 4 套典藏底纹，点击此处直达支持页。"; // hygiene:allow-cjk
                collectorHintLabel.Visible = true;
            } else {
                collectorHintLabel.Visible = false;
            }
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
            for (int i = 0; i < stampButtons.Count; i++) {
                var btn = stampButtons[i];
                string sm = btn.Tag as string;
                btn.SetVariant(String.Equals(sm, stampMode, StringComparison.OrdinalIgnoreCase)
                    ? ControlCenterButtonVariant.Primary
                    : ControlCenterButtonVariant.Secondary);
            }
            UpdateCollectorHint(false);
        }

        void RebuildPreview() {
            bool portrait = aspectMode == "portrait";
            bool card34 = aspectMode == "card34";
            int pw = portrait ? 405 : (card34 ? 480 : 768);
            int ph = portrait ? 720 : (card34 ? 640 : 432);
            var next = DeskSetupPosterRenderer.Render(items, BuildOptions(true), pw, ph);
            var old = previewBitmap;
            previewBitmap = next;
            if (old != null) old.Dispose();
            UpdateCollectorHint(false);
            previewPanel.Invalidate();
        }

        void ExportPoster(bool copyToClipboard) {
            bool themeLocked = !SupporterEntitlements.CanExportWatermarkFreeHdPoster(supporterBadge)
                && DeskSetupPosterRenderer.IsSupporterOnlyTheme(themeId);
            bool stampLocked = !DeskSetupPosterRenderer.CanUseStampMode(supporterBadge, stampMode);
            if (themeLocked || stampLocked) {
                string lockedPrompt = stampLocked
                    ? (stampMode == DeskSetupPosterRenderer.StampFounder
                        ? "当前预览的是核心赞助者独占「★ 18K 鎏金火漆编号印章 + 曜金双细线画框」。\n\n你可以切回已解锁印章直接高清导出，或前往「支持项目」升档解锁。是否立即前往支持页？" // hygiene:allow-cjk
                        : "当前预览的是咖啡支持者专属「☕ 咖啡纪念印章」。\n\n你可以切回「无印章」直接高清导出，或前往「支持项目」升档至咖啡支持者解锁。是否立即前往支持页？") // hygiene:allow-cjk
                    : "当前选中的是支持者典藏质感底纹。\n\n你可以切换至免费的「晨雾白 / 深空曜石」直接高清导出，或前往「诊断与反馈 -> 支持项目」解锁全部典藏质感与去水印。是否立即前往支持页？"; // hygiene:allow-cjk
                var buttons = this.openSupportRequested != null ? MessageBoxButtons.YesNo : MessageBoxButtons.OK;
                var res = ThemedMessage.Show(this, Localization.T("poster.collector.prompt_title", "典藏质感提示"), lockedPrompt, buttons);
                if (res == DialogResult.Yes && this.openSupportRequested != null) {
                    Close();
                    this.openSupportRequested();
                }
                return;
            }
            try {
                using (var full = DeskSetupPosterRenderer.Render(items, BuildOptions(false))) {
                    if (copyToClipboard) {
                        Clipboard.SetImage(full);
                        ThemedMessage.Show(this, Localization.T("poster.export.copy_ok_title", "复制成功"), Localization.T("poster.export.copy_ok_body", "高清桌搭海报已复制到剪贴板，可直接粘贴发送！"), MessageBoxButtons.OK);
                    } else {
                        using (var dlg = new SaveFileDialog {
                            Title = Localization.T("poster.export.save_title", "保存桌搭电量分享海报"),
                            Filter = "PNG (*.png)|*.png",
                            FileName = "MyFinder-DeskSetup-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".png"
                        }) {
                            if (dlg.ShowDialog(this) == DialogResult.OK) {
                                full.Save(dlg.FileName, ImageFormat.Png);
                                ThemedMessage.Show(this, Localization.T("poster.export.save_ok_title", "保存成功"), Localization.Format("poster.export.save_ok_body", "已保存高清桌搭海报：\n{0}", dlg.FileName), MessageBoxButtons.OK);
                            }
                        }
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("desk_poster", "export_err:" + ex.GetType().Name);
                ThemedMessage.Show(this, Localization.T("poster.export.err_title", "导出失败"), Localization.Format("poster.export.err_body", "导出海报失败：{0}", ex.Message), MessageBoxButtons.OK);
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
