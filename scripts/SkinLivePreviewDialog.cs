using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // 桌面皮肤实景大图交互预览弹窗：支持 5 档壁纸/棋盘切换、4 档不透明度实时试看、复制为自定义皮肤及一键启用/支持解锁。
    internal sealed class SkinLivePreviewDialog : ThemedDialog {
        static readonly string[] WallpaperModes = { "auto", "dark", "light", "aurora", "checker" };
        const float ButtonFontPx = 12.5f;
        static readonly int[] OpacitySteps = { 60, 75, 90, 100 };

        readonly ThemePalette palette;
        readonly bool dark;
        Font dlgBtnFont;
        readonly SkinPluginEntry entry;
        readonly IList<SkinJsonLivePreviewRenderer.PreviewDeviceData> liveDevices;
        readonly Action onApplyRequested;
        readonly bool lockedCollector;
        readonly Action onOpenSupport;

        readonly BufferedPanel stagePanel;
        readonly List<ControlCenterButton> modeButtons = new List<ControlCenterButton>();
        readonly List<ControlCenterButton> opacityButtons = new List<ControlCenterButton>();
        string currentWallpaperMode = "auto";
        int currentOpacityPercent = 100;
        Bitmap previewBitmap;

        internal SkinLivePreviewDialog(
            ThemePalette palette,
            bool dark,
            SkinPluginEntry entry,
            IList<SkinJsonLivePreviewRenderer.PreviewDeviceData> liveDevices,
            Action onApplyRequested,
            bool lockedCollector = false,
            Action onOpenSupport = null)
            : this(palette, dark, entry, liveDevices, onApplyRequested, lockedCollector, onOpenSupport, 0, false, null, null) { }

        // For a locked skin, onTryTrial and onUpgrade add the try-out and the tier-aware unlock action.
        internal SkinLivePreviewDialog(
            ThemePalette palette,
            bool dark,
            SkinPluginEntry entry,
            IList<SkinJsonLivePreviewRenderer.PreviewDeviceData> liveDevices,
            Action onApplyRequested,
            bool lockedCollector,
            Action onOpenSupport,
            int userTierRank,
            bool hasBadge,
            Action onTryTrial,
            Action onUpgrade)
            : base(dark) {
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.dlgBtnFont = new Font("Microsoft YaHei UI", ButtonFontPx, FontStyle.Regular, GraphicsUnit.Pixel);
            this.entry = entry ?? new SkinPluginEntry { FileName = "", DisplayName = "皮肤预览" };
            this.liveDevices = liveDevices;
            this.onApplyRequested = onApplyRequested;
            this.lockedCollector = lockedCollector;
            this.onOpenSupport = onOpenSupport;

            string displayName = String.IsNullOrWhiteSpace(this.entry.DisplayName) ? this.entry.FileName : this.entry.DisplayName;
            Text = (this.lockedCollector ? "典藏皮肤试看 · " : "皮肤实景预览 · ") + displayName;
            Name = "SkinLivePreviewDialog";
            ClientSize = new Size(650, 536);
            BackColor = this.palette.WindowBackground;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            Padding = new Padding(20, 16, 20, 14);

            HandleCreated += delegate { ThemedTitleBar.Apply(Handle, Theme, this.palette.WindowBackground); };

            var root = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                BackColor = this.palette.WindowBackground
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            stagePanel = new BufferedPanel {
                Name = "SkinLivePreviewStage",
                Dock = DockStyle.Fill,
                BackColor = this.palette.WindowBackground,
                Margin = new Padding(0, 0, 0, 12)
            };
            stagePanel.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(this.palette.WindowBackground);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float corner = 12f * DialogDpi.Scale(stagePanel);
                var rect = new RectangleF(1f, 1f, Math.Max(10f, stagePanel.Width - 2f), Math.Max(10f, stagePanel.Height - 2f));
                if (previewBitmap != null) {
                    var saved = g.Save();
                    try {
                        using (var clip = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, corner)) {
                            g.SetClip(clip, CombineMode.Intersect);
                        }
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(previewBitmap, rect);
                    } finally { g.Restore(saved); }
                }
                using (var borderPath = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, corner))
                using (var pen = new Pen(VisualDesign.HighContrast ? this.palette.Foreground : Color.FromArgb(dark ? 92 : 68, this.palette.Border), 1f)) {
                    g.DrawPath(pen, borderPath);
                }
            };
            stagePanel.Resize += delegate { RebuildPreview(); };
            root.Controls.Add(stagePanel, 0, 0);

            var modeRow = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = this.palette.WindowBackground,
                Margin = new Padding(0, 0, 0, 6)
            };
            var modeLbl = Caption("预览背景：", false, false);
            modeLbl.BackColor = this.palette.WindowBackground;
            modeLbl.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            modeLbl.Margin = new Padding(0, 6, 6, 4);
            modeRow.Controls.Add(modeLbl);
            for (int i = 0; i < WallpaperModes.Length; i++) {
                string modeId = WallpaperModes[i];
                var btn = new ControlCenterButton(
                    SkinJsonLivePreviewRenderer.LabelForWallpaperMode(modeId),
                    this.palette,
                    dark,
                    dlgBtnFont,
                    modeId == currentWallpaperMode ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary,
                    null,
                    1f);
                btn.Name = "SkinPreviewWallBtn_" + modeId;
                btn.Tag = modeId;
                btn.Margin = new Padding(0, 0, 6, 4);
                btn.Click += delegate {
                    currentWallpaperMode = modeId;
                    SyncModeButtons();
                    RebuildPreview();
                };
                modeButtons.Add(btn);
                modeRow.Controls.Add(btn);
            }
            root.Controls.Add(modeRow, 0, 1);

            var opRow = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = this.palette.WindowBackground,
                Margin = new Padding(0, 0, 0, 6)
            };
            var opLbl = Caption("不透明度：", false, false);
            opLbl.BackColor = this.palette.WindowBackground;
            opLbl.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            opLbl.Margin = new Padding(0, 6, 6, 4);
            opRow.Controls.Add(opLbl);
            for (int i = 0; i < OpacitySteps.Length; i++) {
                int step = OpacitySteps[i];
                var btn = new ControlCenterButton(
                    step + "%",
                    this.palette,
                    dark,
                    dlgBtnFont,
                    step == currentOpacityPercent ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary,
                    null,
                    1f);
                btn.Name = "SkinPreviewOpacityBtn_" + step;
                btn.Tag = step;
                btn.Margin = new Padding(0, 0, 6, 4);
                btn.Click += delegate {
                    currentOpacityPercent = step;
                    SyncModeButtons();
                    RebuildPreview();
                };
                opacityButtons.Add(btn);
                opRow.Controls.Add(btn);
            }
            root.Controls.Add(opRow, 0, 2);

            string descText = String.IsNullOrWhiteSpace(this.entry.Description)
                ? ("文件：" + this.entry.FileName)
                : this.entry.Description;
            bool upgradeOwner = this.lockedCollector && hasBadge && userTierRank > 0;
            if (upgradeOwner) descText += "\n" + Localization.T("plugins.skin_preview.upgrade_hint", "你当前的档位不含这款皮肤：可先试摆 5 分钟，满意后补差升档即可常驻。");
            else if (this.lockedCollector) descText += "\n提示：此为支持者典藏皮肤，当前可完整预览不同壁纸与透明度效果；支持项目后即可解锁启用。";
            var descLbl = Caption(descText, false, true);
            descLbl.BackColor = this.palette.WindowBackground;
            descLbl.ForeColor = this.lockedCollector
                ? (dark ? Color.FromArgb(245, 196, 81) : Color.FromArgb(148, 92, 10))
                : ControlCenterTokens.SecondaryText(this.palette, dark);
            descLbl.Margin = new Padding(2, 0, 2, 10);
            root.Controls.Add(descLbl, 0, 3);

            var foot = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = this.palette.WindowBackground,
                Margin = Padding.Empty
            };
            var closeBtn = new ThemedButton(Theme) { Text = "关闭", DialogResult = DialogResult.Cancel, AutoSize = true };
            bool offerTrial = this.lockedCollector && onTryTrial != null && userTierRank < 3;
            var applyBtn = new ThemedButton(Theme, offerTrial ? ThemedButtonKind.Secondary : ThemedButtonKind.Primary) {
                Name = "SkinLivePreviewApplyButton",
                Text = !this.lockedCollector ? "立即启用此皮肤"
                    : upgradeOwner ? Localization.T("plugins.companion.upgrade", "补差升档")
                    : onUpgrade != null ? Localization.T("plugins.companion.unlock", "解锁常驻") : "支持项目解锁典藏 →",
                AutoSize = true
            };
            applyBtn.Click += delegate {
                DialogResult = DialogResult.OK;
                Close();
                if (this.lockedCollector) {
                    Action unlock = onUpgrade ?? this.onOpenSupport;
                    if (unlock != null) unlock();
                } else {
                    if (this.onApplyRequested != null) this.onApplyRequested();
                }
            };
            foot.Controls.Add(closeBtn);
            if (offerTrial) {
                var trialBtn = new ThemedButton(Theme, ThemedButtonKind.Primary) {
                    Name = "SkinLivePreviewTrialButton",
                    Text = Localization.T("plugins.companion.try", "5 分钟实景试摆"),
                    AutoSize = true
                };
                trialBtn.Click += delegate {
                    DialogResult = DialogResult.OK;
                    Close();
                    onTryTrial();
                };
                foot.Controls.Add(trialBtn);
            }
            foot.Controls.Add(applyBtn);

            if (!this.lockedCollector && !String.IsNullOrEmpty(this.entry.FullPath) && File.Exists(this.entry.FullPath)) {
                var cloneBtn = new ThemedButton(Theme) {
                    Name = "SkinLivePreviewCloneButton",
                    Text = "复制为自定义皮肤",
                    AutoSize = true
                };
                cloneBtn.Click += delegate { CloneToUserSkins(); };
                foot.Controls.Add(cloneBtn);
            }
            root.Controls.Add(foot, 0, 4);

            CancelButton = closeBtn;
            Controls.Add(root);
            ConfigureLayout(root, foot, delegate(int width) {
                descLbl.MaximumSize = new Size(Math.Max(1, width - descLbl.Margin.Horizontal), 0);
                var fit = new Size(width, 0);
                return (int)Math.Round(180 * DialogDpi.Scale(this)) + stagePanel.Margin.Vertical
                    + modeRow.GetPreferredSize(fit).Height + modeRow.Margin.Vertical
                    + opRow.GetPreferredSize(fit).Height + opRow.Margin.Vertical
                    + descLbl.GetPreferredSize(fit).Height + descLbl.Margin.Vertical;
            });
            RebuildPreview();
        }

        // Runs after the dialog scaled every child, so button labels follow the monitor DPI with their frames.
        protected override void OnDpiScaled(float scale) {
            base.OnDpiScaled(scale);
            var previous = dlgBtnFont;
            dlgBtnFont = new Font("Microsoft YaHei UI", ButtonFontPx * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            foreach (var button in modeButtons) button.SetFontAndScale(dlgBtnFont, scale);
            foreach (var button in opacityButtons) button.SetFontAndScale(dlgBtnFont, scale);
            previous.Dispose();
            RebuildPreview();
        }

        void CloneToUserSkins() {
            try {
                if (SkinPluginLauncher.HasReparsePointInPath(entry.FullPath) || SkinPluginLauncher.HasReparsePointInPath(SkinPluginLauncher.UserSkinsDirectory)) {
                    MessageBox.Show(this, "检测到符号链接路径，已拒绝复制。", "安全提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                string userDir = SkinPluginLauncher.UserSkinsDirectory;
                Directory.CreateDirectory(userDir);
                string stem = Path.GetFileNameWithoutExtension(entry.FileName ?? "skin");
                string target = Path.Combine(userDir, stem + "-custom.json");
                int idx = 2;
                while (File.Exists(target) && idx < 99) {
                    target = Path.Combine(userDir, stem + "-custom-" + idx + ".json");
                    idx++;
                }
                File.Copy(entry.FullPath, target, false);
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + target + "\"") { UseShellExecute = true });
                MessageBox.Show(this, "已复制为自定义皮肤模板：\n" + target + "\n\n修改保存后插件将自动热重载。", "复制成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_preview", "clone:" + ex.GetType().Name);
                MessageBox.Show(this, "复制自定义皮肤失败：" + ex.Message, "操作失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void SyncModeButtons() {
            for (int i = 0; i < modeButtons.Count; i++) {
                var btn = modeButtons[i];
                string modeId = btn.Tag as string;
                btn.SetVariant(String.Equals(modeId, currentWallpaperMode, StringComparison.OrdinalIgnoreCase)
                    ? ControlCenterButtonVariant.Primary
                    : ControlCenterButtonVariant.Secondary);
            }
            for (int i = 0; i < opacityButtons.Count; i++) {
                var btn = opacityButtons[i];
                int step = btn.Tag is int ? (int)btn.Tag : 100;
                btn.SetVariant(step == currentOpacityPercent
                    ? ControlCenterButtonVariant.Primary
                    : ControlCenterButtonVariant.Secondary);
            }
        }

        void RebuildPreview() {
            int pw = Math.Max(320, stagePanel.ClientSize.Width > 40 ? stagePanel.ClientSize.Width : 604);
            int ph = Math.Max(180, stagePanel.ClientSize.Height > 40 ? stagePanel.ClientSize.Height : 316);
            var next = SkinJsonLivePreviewRenderer.RenderSkinOnWallpaper(entry.FullPath, pw, ph, currentWallpaperMode, liveDevices, entry.FileName, currentOpacityPercent);
            var old = previewBitmap;
            previewBitmap = next;
            if (old != null) old.Dispose();
            stagePanel.Invalidate();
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
