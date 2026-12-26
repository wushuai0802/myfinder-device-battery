using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // One previewable appearance of a desktop companion, backed by an embedded render of the real widget.
    internal sealed class CompanionLook {
        internal string Tier;
        internal string Label;
        internal string ResourceName;
        internal bool IsPixelArt;

        internal int Rank { get { return LocalApiServer.TierRank(Tier); } }

        internal static string TierLabel(string tier) {
            if (tier == "founder") return Localization.T("plugins.look.founder", "曜金");
            if (tier == "coffee") return Localization.T("plugins.look.coffee", "咖啡");
            if (tier == "supporter") return Localization.T("plugins.look.supporter", "支持者");
            return Localization.T("plugins.look.free", "免费");
        }

        // Free first, then ascending tiers. The founder pixel companion has two characters.
        internal static List<CompanionLook> For(CompanionWidgetInfo info) {
            var looks = new List<CompanionLook>();
            bool pixel = String.Equals(info.Id, "pixel-companion", StringComparison.Ordinal);
            Action<string, string, string> add = delegate(string tier, string suffix, string label) {
                looks.Add(new CompanionLook {
                    Tier = tier,
                    Label = label,
                    ResourceName = "CompanionPreview." + info.Id + "-" + suffix + ".png",
                    IsPixelArt = pixel
                });
            };
            add("free", "free", TierLabel("free"));
            foreach (string tier in info.UpgradeTiers) {
                if (info.Id == "pixel-companion" && tier == "founder") {
                    add(tier, "founder-cat", Localization.T("plugins.look.founder_cat", "曜金 · 小猫"));
                    add(tier, "founder-astro", Localization.T("plugins.look.founder_astro", "曜金 · 宇航员"));
                } else {
                    add(tier, tier, TierLabel(tier));
                }
            }
            return looks;
        }
    }

    // Wallpaper-like backdrop with one companion render centred at its real desktop size, or smaller when space is short.
    internal sealed class CompanionStage : Control {
        // The embedded renders are drawn at 200%.
        const float SourceScale = 2f;
        readonly ThemePalette palette;
        float dpi;
        bool previewDark;
        CompanionLook currentLook;
        string loadedResourceKey;
        Bitmap image;
        Rectangle visible;
        string wallpaper;
        string caption = "";
        bool hovered;

        internal bool Interactive { get; private set; }
        internal string ResourceName { get; private set; }
        internal bool HasImage { get { return image != null; } }

        internal CompanionStage(ThemePalette palette, bool dark, float dpi, bool interactive) {
            this.palette = palette;
            this.previewDark = dark;
            this.dpi = dpi;
            wallpaper = dark ? "dark" : "light";
            Interactive = interactive;
            TabStop = interactive;
            if (interactive) Cursor = NativeCursors.Hand;
            AccessibleRole = interactive ? AccessibleRole.PushButton : AccessibleRole.Graphic;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, interactive);
            BackColor = palette.Card;
        }

        internal void SetScale(float nextDpi) {
            dpi = ControlCenterTokens.ScaleFor(null, nextDpi);
            Invalidate();
        }

        internal void SetPreviewDark(bool isDark) {
            if (previewDark == isDark && wallpaper == (isDark ? "dark" : "light")) return;
            previewDark = isDark;
            wallpaper = isDark ? "dark" : "light";
            if (currentLook != null) ReloadCurrentLook();
            Invalidate();
        }

        internal void SetWallpaper(string mode) {
            wallpaper = mode;
            if (mode == "dark") previewDark = true;
            else if (mode == "light") previewDark = false;
            if (currentLook != null) ReloadCurrentLook();
            Invalidate();
        }

        static Stream OpenLookResourceStream(string baseResourceName, bool isDark, out string resolvedName) {
            resolvedName = baseResourceName;
            if (String.IsNullOrEmpty(baseResourceName)) return null;
            Assembly asm = Assembly.GetExecutingAssembly();
            if (baseResourceName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) {
                string stem = baseResourceName.Substring(0, baseResourceName.Length - 4);
                string primaryCandidate = stem + (isDark ? "-dark.png" : "-light.png");
                Stream s1 = asm.GetManifestResourceStream(primaryCandidate);
                if (s1 != null) {
                    resolvedName = primaryCandidate;
                    return s1;
                }
                string secondaryCandidate = stem + (isDark ? "-night.png" : "-day.png");
                Stream s2 = asm.GetManifestResourceStream(secondaryCandidate);
                if (s2 != null) {
                    resolvedName = secondaryCandidate;
                    return s2;
                }
            }
            return asm.GetManifestResourceStream(baseResourceName);
        }

        void ReloadCurrentLook() {
            if (currentLook == null) return;
            string resolved;
            using (Stream stream = OpenLookResourceStream(currentLook.ResourceName, previewDark, out resolved)) {
                if (loadedResourceKey == resolved && image != null) {
                    ResourceName = resolved;
                    return;
                }
                Bitmap next = null;
                if (stream != null) {
                    // Copied out, because GDI+ keeps reading a decoded bitmap from its stream.
                    using (var decoded = new Bitmap(stream)) next = decoded.Clone(new Rectangle(0, 0, decoded.Width, decoded.Height), PixelFormat.Format32bppPArgb);
                }
                if (image != null) image.Dispose();
                image = next;
                visible = next == null ? Rectangle.Empty : VisibleBounds(next);
                loadedResourceKey = resolved;
                ResourceName = resolved;
            }
        }

        internal void SetLook(CompanionLook look, string captionText) {
            caption = captionText ?? "";
            currentLook = look;
            if (look != null) {
                ReloadCurrentLook();
            }
            Invalidate();
        }

        // Renders reserve empty space for the trial badge; centring uses only the pixels that show.
        static Rectangle VisibleBounds(Bitmap source) {
            int w = source.Width, h = source.Height, left = w, right = -1, top = -1, bottom = -1;
            BitmapData data = source.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try {
                var row = new int[w];
                for (int y = 0; y < h; y++) {
                    Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, w);
                    for (int x = 0; x < w; x++) {
                        if (((row[x] >> 24) & 0xFF) <= 8) continue;
                        if (top < 0) top = y;
                        bottom = y;
                        left = Math.Min(left, x);
                        right = Math.Max(right, x);
                    }
                }
            } finally {
                source.UnlockBits(data);
            }
            return top < 0 ? new Rectangle(0, 0, w, h) : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
        }

        internal static void WallpaperColors(string mode, out Color top, out Color bottom) {
            if (mode == "light") { top = Color.FromArgb(214, 222, 236); bottom = Color.FromArgb(170, 184, 208); }
            else if (mode == "aurora") { top = Color.FromArgb(58, 92, 168); bottom = Color.FromArgb(176, 104, 158); }
            else { top = Color.FromArgb(52, 58, 74); bottom = Color.FromArgb(24, 27, 36); }
        }

        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hovered = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnKeyDown(KeyEventArgs e) {
            if (Interactive && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)) {
                e.Handled = true;
                OnClick(EventArgs.Empty);
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            g.Clear(ControlCenterTokens.OpaqueHostColor(this, palette.Card));
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            float lw = Width / scale, lh = Height / scale;
            if (lw < 24f || lh < 24f) return;
            var saved = g.Save();
            try {
                g.ScaleTransform(scale, scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                var area = new RectangleF(0.5f, 0.5f, lw - 1f, lh - 1f);
                using (var path = VisualDesign.RoundRect(area.X, area.Y, area.Width, area.Height, 10f)) {
                    if (VisualDesign.HighContrast) {
                        using (var fill = new SolidBrush(SystemColors.Window)) g.FillPath(fill, path);
                    } else {
                        Color top, bottom;
                        WallpaperColors(wallpaper, out top, out bottom);
                        using (var fill = new LinearGradientBrush(new RectangleF(-1f, -1f, lw + 2f, lh + 2f), top, bottom, 70f)) g.FillPath(fill, path);
                    }
                    using (var pen = new Pen(VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(hovered && Interactive ? 150 : 70, hovered && Interactive ? palette.Accent : palette.Border), 1f)) g.DrawPath(pen, path);
                }
                if (image != null && visible.Width > 0 && visible.Height > 0) {
                    float room = caption.Length > 0 ? 28f : 5f;
                    bool isPixel = currentLook != null && currentLook.IsPixelArt;
                    int pw, ph;
                    if (isPixel) {
                        int maxPw = Math.Max(1, (int)Math.Floor((lw - 16f) * scale));
                        int maxPh = Math.Max(1, (int)Math.Floor((lh - room - 5f) * scale));
                        int baseW = Math.Max(1, (int)Math.Round(visible.Width / SourceScale));
                        int baseH = Math.Max(1, (int)Math.Round(visible.Height / SourceScale));
                        int fitMult = Math.Min(maxPw / baseW, maxPh / baseH);
                        int capMult = Math.Max(1, (int)Math.Floor(scale + 0.01f));
                        int mult = Math.Min(fitMult, capMult);
                        if (mult >= 1) {
                            pw = baseW * mult;
                            ph = baseH * mult;
                        } else {
                            int div = Math.Max(2, (int)Math.Ceiling(Math.Max((double)baseW / maxPw, (double)baseH / maxPh)));
                            pw = Math.Max(1, baseW / div);
                            ph = Math.Max(1, baseH / div);
                        }
                    } else {
                        float vw = visible.Width / SourceScale, vh = visible.Height / SourceScale;
                        float k = Math.Min(1f, Math.Min((lw - 16f) / vw, (lh - room - 5f) / vh));
                        pw = Math.Max(1, (int)Math.Round(vw * k * scale));
                        ph = Math.Max(1, (int)Math.Round(vh * k * scale));
                    }
                    int px = (Width - pw) / 2, py = (int)Math.Round(room * scale + ((lh - room - 5f) * scale - ph) / 2f);

                    if (!VisualDesign.HighContrast) {
                        float destLw = pw / scale, destLh = ph / scale;
                        float destLx = px / scale, destLy = py / scale;
                        float shCx = destLx + destLw / 2f;
                        float shCy = destLy + destLh - (isPixel ? 1.5f : 2.5f);
                        float shRx = Math.Max(16f, destLw * (isPixel ? 0.38f : 0.44f));
                        float shRy = Math.Max(3.5f, Math.Min(9f, destLh * 0.065f));
                        using (var shPath = new GraphicsPath()) {
                            shPath.AddEllipse(shCx - shRx, shCy - shRy, shRx * 2f, shRy * 2f);
                            using (var shBrush = new PathGradientBrush(shPath)) {
                                shBrush.CenterPoint = new PointF(shCx, shCy);
                                Color sc = Color.FromArgb(wallpaper == "light" ? 72 : 118, 10, 14, 22);
                                shBrush.InterpolationColors = new ColorBlend(4) {
                                    Positions = new[] { 0f, 0.36f, 0.72f, 1f },
                                    Colors = new[] {
                                        Color.FromArgb(0, sc),
                                        Color.FromArgb((int)Math.Round(sc.A * 0.18f), sc),
                                        Color.FromArgb((int)Math.Round(sc.A * 0.58f), sc),
                                        sc
                                    }
                                };
                                g.FillPath(shBrush, shPath);
                            }
                        }
                    }

                    var inner = g.Save();
                    g.ResetTransform();
                    if (isPixel) {
                        g.SmoothingMode = SmoothingMode.None;
                        g.InterpolationMode = InterpolationMode.NearestNeighbor;
                        g.PixelOffsetMode = PixelOffsetMode.Half;
                    } else {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    }
                    g.DrawImage(image, new Rectangle(px, py, pw, ph), visible, GraphicsUnit.Pixel);
                    g.Restore(inner);
                }
                using (CompactRenderer.BeginControlTextSurface(g)) {
                    if (caption.Length > 0) Pill(g, caption, new PointF(8f, 7f), false);
                    if (Interactive && hovered) Pill(g, Localization.T("plugins.look.zoom", "点击看大图"), new PointF(lw - 8f, lh - 27f), true);
                }
                if (Focused && ShowFocusCues) CompactRenderer.Outline(g, area, VisualDesign.HighContrast ? SystemColors.Highlight : palette.Accent, 1.4f);
            } finally {
                g.Restore(saved);
            }
        }

        static void Pill(Graphics g, string text, PointF anchor, bool alignRight) {
            float w = CompactRenderer.MeasureSingleLineWidth(g, text, 11f, true) + 18f;
            var r = new RectangleF(alignRight ? anchor.X - w : anchor.X, anchor.Y, w, 20f);
            CompactRenderer.Fill(g, r, VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(255, 30, 34, 44), 10f);
            CompactRenderer.DrawLabel(g, text, r, 11f, true, VisualDesign.HighContrast ? SystemColors.Window : Color.FromArgb(255, 244, 246, 250), StringAlignment.Center, StringTrimming.None);
        }

        protected override void Dispose(bool disposing) {
            if (disposing && image != null) {
                image.Dispose();
                image = null;
            }
            base.Dispose(disposing);
        }
    }

    // Free and upgraded appearance side by side on a chosen wallpaper, with the matching enable, try-out and unlock actions.
    internal sealed class CompanionPreviewDialog : ThemedDialog {
        static readonly string[] Wallpapers = { "dark", "light", "aurora" };
        readonly CompanionStage freeStage;
        readonly CompanionStage paidStage;
        readonly List<CompanionLook> paidLooks;
        readonly ControlCenterSegments wallpaperSegments;
        readonly ControlCenterSegments tierSegments;
        Font segmentFont, segmentBoldFont;

        internal string PaidLookResource { get { return paidStage.ResourceName; } }

        static string[] Highlights(string id) {
            if (id == "flip-clock-vu") return new[] {
                Localization.T("plugins.look.clock_1", "每分钟真实翻页"),
                Localization.T("plugins.look.clock_2", "双针显示最高与平均电量"),
                Localization.T("plugins.look.clock_3", "全屏游戏时自动休眠") };
            if (id == "figurine-pedestal") return new[] {
                Localization.T("plugins.look.figurine_1", "展示你的设备真机图"),
                Localization.T("plugins.look.figurine_2", "暖白瓷、墨晶玻璃与黑金展匣"),
                Localization.T("plugins.look.figurine_3", "曜金氛围光随音量呼吸") };
            if (id == "acoustic-console") return new[] {
                Localization.T("plugins.look.console_1", "大号麦克风静音键"),
                Localization.T("plugins.look.console_2", "拖动推子调节音量"),
                Localization.T("plugins.look.console_3", "麦克风状态一眼可见") };
            return new[] {
                Localization.T("plugins.look.pixel_1", "表情随电量变化"),
                Localization.T("plugins.look.pixel_2", "复古掌机与全彩角色"),
                Localization.T("plugins.look.pixel_3", "曜金版可点击换角色") };
        }

        internal CompanionPreviewDialog(ThemePalette palette, bool dark, CompanionWidgetInfo info, int userTierRank, bool hasBadge, bool trialActive, bool running, bool canApply,
            Action onEnable, Action onTryTrial, Action onUpgrade, string initialTier = null)
            : base(dark) {
            if (palette == null) palette = ThemePalette.Current(dark);
            var looks = CompanionLook.For(info);
            paidLooks = looks.GetRange(1, looks.Count - 1);
            bool locked = paidLooks[paidLooks.Count - 1].Rank > userTierRank;

            Name = "CompanionPreviewDialog";
            Text = info.Name;
            ClientSize = new Size(860, 540);
            BackColor = palette.Card;
            Padding = new Padding(20, 16, 20, 16);
            segmentFont = new Font("Microsoft YaHei UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel);
            segmentBoldFont = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = palette.Card, Margin = Padding.Empty };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            freeStage = new CompanionStage(palette, dark, 1f, false) { Name = "CompanionPreviewFreeStage", Dock = DockStyle.Fill, Margin = new Padding(0, 0, 6, 0) };
            paidStage = new CompanionStage(palette, dark, 1f, false) { Name = "CompanionPreviewPaidStage", Dock = DockStyle.Fill, Margin = new Padding(6, 0, 0, 0) };
            freeStage.SetLook(looks[0], looks[0].Label);

            int initial = 0;
            for (int i = 0; i < paidLooks.Count; i++) {
                if (String.IsNullOrEmpty(initialTier) || initialTier == "free" ? paidLooks[i].Rank > userTierRank : paidLooks[i].Tier == initialTier) { initial = i; break; }
            }
            var head = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, BackColor = palette.Card, Margin = new Padding(0, 0, 0, 12) };
            head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            wallpaperSegments = new ControlCenterSegments(
                new[] { Localization.T("plugins.look.wall_dark", "深色桌面"), Localization.T("plugins.look.wall_light", "浅色桌面"), Localization.T("plugins.look.wall_color", "彩色桌面") },
                dark ? 0 : 1,
                delegate(int idx) { freeStage.SetWallpaper(Wallpapers[idx]); paidStage.SetWallpaper(Wallpapers[idx]); },
                palette, segmentFont, segmentBoldFont, 1f) { Name = "CompanionPreviewWallpapers", Margin = Padding.Empty, Anchor = AnchorStyles.Left };
            head.Controls.Add(wallpaperSegments, 0, 0);
            if (paidLooks.Count > 1) {
                var labels = new string[paidLooks.Count];
                for (int i = 0; i < labels.Length; i++) labels[i] = paidLooks[i].Label;
                tierSegments = new ControlCenterSegments(labels, initial, ShowPaidLook, palette, segmentFont, segmentBoldFont, 1f) { Name = "CompanionPreviewTiers", Margin = Padding.Empty, Anchor = AnchorStyles.Right };
                head.Controls.Add(tierSegments, 1, 0);
            }
            ShowPaidLook(initial);

            var stages = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = palette.Card, Margin = Padding.Empty };
            stages.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            stages.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            stages.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            stages.Controls.Add(freeStage, 0, 0);
            stages.Controls.Add(paidStage, 1, 0);

            var points = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, BackColor = palette.Card, Margin = new Padding(0, 12, 0, 10) };
            foreach (string point in Highlights(info.Id)) {
                var line = Caption("• " + point, false, true);
                line.BackColor = palette.Card;
                line.Margin = new Padding(0, 0, 24, 2);
                points.Controls.Add(line);
            }

            var foot = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty };
            Action<string, string, bool, bool, Action> addButton = delegate(string name, string text, bool primary, bool enabled, Action action) {
                var button = new ThemedButton(Theme, primary ? ThemedButtonKind.Primary : ThemedButtonKind.Secondary) { Name = name, Text = text, AutoSize = true, Enabled = enabled };
                button.Click += delegate {
                    DialogResult = DialogResult.OK;
                    Close();
                    if (action != null) action();
                };
                foot.Controls.Add(button);
            };
            bool upgradedLook = !locked || paidLooks[0].Rank <= userTierRank;
            string enableText = running ? Localization.T("plugins.look.enabled", "已启用")
                : upgradedLook ? Localization.T("plugins.look.enable", "立即启用") : Localization.T("plugins.look.enable_free", "启用免费版");
            // Right to left: the primary action sits at the far right.
            if (locked && onTryTrial != null) {
                bool trying = trialActive && running;
                addButton("CompanionPreviewTryButton", trying ? Localization.T("plugins.companion.trying", "试摆中") : Localization.T("plugins.look.try", "免费试摆 5 分钟"), true, canApply && !trying, onTryTrial);
            }
            if (locked) addButton("CompanionPreviewUpgradeButton", hasBadge ? Localization.T("plugins.companion.upgrade", "补差升档") : Localization.T("plugins.companion.unlock", "解锁常驻"), false, true, onUpgrade);
            addButton("CompanionPreviewEnableButton", enableText, !locked, canApply && !running, onEnable);
            var closeButton = new ThemedButton(Theme, ThemedButtonKind.Text) { Name = "CompanionPreviewCloseButton", Text = Localization.T("plugins.look.close", "关闭"), AutoSize = true, DialogResult = DialogResult.Cancel };
            foot.Controls.Add(closeButton);

            root.Controls.Add(head, 0, 0);
            root.Controls.Add(stages, 0, 1);
            root.Controls.Add(points, 0, 2);
            root.Controls.Add(foot, 0, 3);
            Controls.Add(root);
            CancelButton = closeButton;
            ConfigureLayout(root, foot, delegate(int width) {
                return head.Height + head.Margin.Vertical + points.GetPreferredSize(new Size(width, 0)).Height + points.Margin.Vertical + (int)Math.Round(180 * DialogDpi.Scale(this));
            });
        }

        protected override void OnDpiScaled(float scale) {
            base.OnDpiScaled(scale);
            float sc = Math.Max(1f, Math.Min(5f, scale));
            var oldReg = segmentFont;
            var oldBold = segmentBoldFont;
            float px = (VisualDesign.LargeFont ? 13f : 12f) * sc;
            segmentFont = new Font("Microsoft YaHei UI", px, FontStyle.Regular, GraphicsUnit.Pixel);
            segmentBoldFont = new Font("Microsoft YaHei UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
            if (wallpaperSegments != null && !wallpaperSegments.IsDisposed) {
                wallpaperSegments.SetFontAndScale(segmentFont, segmentBoldFont, sc);
            }
            if (tierSegments != null && !tierSegments.IsDisposed) {
                tierSegments.SetFontAndScale(segmentFont, segmentBoldFont, sc);
            }
            if (freeStage != null && !freeStage.IsDisposed) freeStage.SetScale(sc);
            if (paidStage != null && !paidStage.IsDisposed) paidStage.SetScale(sc);
            if (oldReg != null) oldReg.Dispose();
            if (oldBold != null) oldBold.Dispose();
        }

        void ShowPaidLook(int index) {
            if (index < 0 || index >= paidLooks.Count) return;
            paidStage.SetLook(paidLooks[index], paidLooks[index].Label);
        }

        protected override void Dispose(bool disposing) {
            base.Dispose(disposing);
            if (disposing && segmentFont != null) {
                segmentFont.Dispose();
                segmentBoldFont.Dispose();
                segmentFont = segmentBoldFont = null;
            }
        }
    }
}
