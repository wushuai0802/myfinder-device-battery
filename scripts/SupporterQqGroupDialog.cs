using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // 支持者 VIP 交流群入口弹窗（全部已激活支持者档位可见，不硬编码群号，由服务端验签返回）。
    // 对齐 SupporterHonorDialog 无边框圆角工艺与控制中心 ControlCenterButton / 字体排版体系。
    internal sealed class SupporterQqGroupDialog : ThemedDialog {
        const int WM_NCLBUTTONDOWN = 0x00A1;
        const int HTCAPTION = 2;
        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        const int DWMWCP_ROUND = 2;
        const int DWMWA_BORDER_COLOR = 34;

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        enum StatusTone { Normal, Success, Error }

        sealed class QqInputSurface : BufferedPanel {
            readonly TextBox inner;
            readonly Color bg;
            readonly Color borderIdle;
            readonly Color borderHover;
            readonly Color accent;
            readonly Color fgSub;
            readonly bool dark;
            Font badgeFont;
            Font placeholderFont;
            float paintScale = 1f;
            bool hovered;
            bool disposed;

            internal void UpdateScale(float nextScale, Font nextBadgeFont, Font nextPlaceholderFont) {
                paintScale = nextScale > 0f ? nextScale : 1f;
                if (nextBadgeFont != null) badgeFont = nextBadgeFont;
                if (nextPlaceholderFont != null) placeholderFont = nextPlaceholderFont;
                Padding = new Padding((int)Math.Round(54f * paintScale), 0, (int)Math.Round(12f * paintScale), 0);
                LayoutInner();
                Invalidate();
            }

            internal QqInputSurface(TextBox inner, Color hostBg, Color bg, Color borderIdle, Color borderHover, Color accent, Color fgSub, bool dark, Font badgeFont, Font placeholderFont) {
                Name = "SupporterQqInputSurface";
                this.inner = inner;
                this.bg = bg;
                this.borderIdle = borderIdle;
                this.borderHover = borderHover;
                this.accent = accent;
                this.fgSub = fgSub;
                this.dark = dark;
                this.badgeFont = badgeFont;
                this.placeholderFont = placeholderFont;

                BackColor = hostBg;
                Padding = new Padding(54, 0, 12, 0);
                Cursor = Cursors.IBeam;
                TabStop = false;

                inner.BorderStyle = BorderStyle.None;
                inner.BackColor = bg;
                inner.Margin = Padding.Empty;
                Controls.Add(inner);

                inner.GotFocus += delegate { Invalidate(); };
                inner.LostFocus += delegate { Invalidate(); };
                inner.TextChanged += delegate { Invalidate(); };
                inner.MouseEnter += delegate { hovered = true; Invalidate(); };
                inner.MouseLeave += delegate { hovered = false; Invalidate(); };
                MouseEnter += delegate { hovered = true; Invalidate(); };
                MouseLeave += delegate { hovered = false; Invalidate(); };
                Click += delegate { if (inner.CanFocus) inner.Focus(); };
                SizeChanged += delegate { LayoutInner(); };
                LayoutInner();
            }

            void LayoutInner() {
                if (disposed || inner == null || inner.IsDisposed) return;
                int th = inner.PreferredHeight;
                int left = Padding.Left;
                int w = Math.Max(40, Width - left - Padding.Right);
                int top = Math.Max(0, (Height - th) / 2);
                inner.SetBounds(left, top, w, th);
            }

            protected override void OnLayout(LayoutEventArgs levent) {
                base.OnLayout(levent);
                LayoutInner();
            }

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                Color host = Parent != null ? Parent.BackColor : BackColor;
                g.Clear(host);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

                bool focused = inner != null && !inner.IsDisposed && inner.ContainsFocus;
                float sc = paintScale > 0f ? paintScale : 1f;
                var rect = new RectangleF(1.25f, 1.25f, Math.Max(4f, Width - 2.5f), Math.Max(4f, Height - 2.5f));
                float rad = 9f * sc;

                // 聚焦柔和外光晕
                if (focused && !VisualDesign.HighContrast) {
                    var glowRect = new RectangleF(0.6f, 0.6f, Math.Max(4f, Width - 1.2f), Math.Max(4f, Height - 1.2f));
                    using (var gpGlow = VisualDesign.RoundRect(glowRect.X, glowRect.Y, glowRect.Width, glowRect.Height, rad + 0.6f))
                    using (var glowPen = new Pen(Color.FromArgb(dark ? 58 : 42, accent), 2.5f)) {
                        g.DrawPath(glowPen, gpGlow);
                    }
                }

                // 凹陷质感底色
                Color fill = VisualDesign.HighContrast ? SystemColors.Window : bg;
                CompactRenderer.Fill(g, rect, fill, rad);

                // 精致描边
                Color brd = VisualDesign.HighContrast
                    ? (focused ? accent : SystemColors.WindowText)
                    : (focused ? Color.FromArgb(dark ? 220 : 196, accent) : (hovered ? borderHover : borderIdle));
                using (var gp = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, rad))
                using (var pen = new Pen(brd, focused ? 1.4f : 1f)) {
                    g.DrawPath(pen, gp);
                }

                // 左侧 "QQ" 微徽章 + 细竖分隔线
                float bw = 32f * sc, bh = 22f * sc;
                var badgeRect = new RectangleF(rect.X + 8f * sc, rect.Y + (rect.Height - bh) / 2f, bw, bh);
                Color bFill = VisualDesign.HighContrast ? SystemColors.Control : Color.FromArgb(dark ? 34 : 22, accent);
                Color bText = VisualDesign.HighContrast ? SystemColors.WindowText : (dark ? ThemePalette.Blend(accent, Color.White, 55) : ThemePalette.Blend(accent, Color.Black, 30));
                CompactRenderer.Fill(g, badgeRect, bFill, 5.5f * sc);
                if (!VisualDesign.HighContrast) {
                    using (var bp = VisualDesign.RoundRect(badgeRect.X, badgeRect.Y, badgeRect.Width, badgeRect.Height, 5.5f * sc))
                    using (var bpen = new Pen(Color.FromArgb(dark ? 78 : 54, accent), 0.8f)) {
                        g.DrawPath(bpen, bp);
                    }
                }
                TextRenderer.DrawText(
                    g,
                    "QQ",
                    badgeFont,
                    Rectangle.Round(badgeRect),
                    bText,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

                float divX = badgeRect.Right + 7f * sc;
                using (var divPen = new Pen(VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 48 : 34, fgSub), 1f)) {
                    g.DrawLine(divPen, divX, rect.Y + 9f * sc, divX, rect.Bottom - 9f * sc);
                }

                // 占位文字（当输入为空时在 inner 上方或左侧提示，避免遮挡输入光标）
                if (inner != null && !inner.IsDisposed && String.IsNullOrEmpty(inner.Text) && !inner.ContainsFocus) {
                    var phRect = new Rectangle(Padding.Left, 0, Math.Max(40, Width - Padding.Left - Padding.Right), Height);
                    Color phColor = VisualDesign.HighContrast ? SystemColors.GrayText : Color.FromArgb(dark ? 132 : 120, fgSub);
                    TextRenderer.DrawText(
                        g,
                        "输入 5–12 位纯数字 QQ 号",
                        placeholderFont,
                        phRect,
                        phColor,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                }
            }

            protected override void Dispose(bool disposing) {
                if (disposing) disposed = true;
                base.Dispose(disposing);
            }
        }

        sealed class GuideStepPanel : BufferedPanel {
            readonly string[] steps;
            readonly Color bg;
            readonly Color accent;
            readonly Color fgMain;
            readonly Color fgSub;
            readonly bool dark;
            Font numFont;
            Font textFont;
            float paintScale = 1f;
            int rowGap = 7;

            internal void UpdateScale(float nextScale, Font nextNumFont, Font nextTextFont) {
                paintScale = nextScale > 0f ? nextScale : 1f;
                if (nextNumFont != null) numFont = nextNumFont;
                if (nextTextFont != null) textFont = nextTextFont;
                rowGap = Math.Max(4, (int)Math.Round(7f * paintScale));
                Invalidate();
            }

            internal GuideStepPanel(string[] steps, Color bg, Color accent, Color fgMain, Color fgSub, bool dark, Font numFont, Font textFont) {
                Name = "SupporterQqGuideLabel";
                this.steps = steps;
                this.bg = bg;
                this.accent = accent;
                this.fgMain = fgMain;
                this.fgSub = fgSub;
                this.dark = dark;
                this.numFont = numFont;
                this.textFont = textFont;
                BackColor = bg;
                Margin = Padding.Empty;
                Padding = Padding.Empty;
            }

            internal int MeasureTotalHeight(int width) {
                float sc = paintScale > 0f ? paintScale : 1f;
                int leftPad = (int)Math.Round(28f * sc);
                int minRowH = (int)Math.Round(20f * sc);
                int safeTextW = Math.Max(140, width - leftPad);
                int total = 0;
                for (int i = 0; i < steps.Length; i++) {
                    var sz = TextRenderer.MeasureText(steps[i], textFont, new Size(safeTextW, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
                    total += Math.Max(minRowH, sz.Height);
                    if (i < steps.Length - 1) total += rowGap;
                }
                return total;
            }

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(bg);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float sc = paintScale > 0f ? paintScale : 1f;
                int leftPad = (int)Math.Round(28f * sc);
                int textX = (int)Math.Round(26f * sc);
                int minRowH = (int)Math.Round(20f * sc);
                float badgeSize = 18f * sc;
                int safeTextW = Math.Max(140, Width - leftPad);
                int y = 0;
                for (int i = 0; i < steps.Length; i++) {
                    var sz = TextRenderer.MeasureText(steps[i], textFont, new Size(safeTextW, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
                    int rh = Math.Max(minRowH, sz.Height);

                    var badgeR = new RectangleF(0.5f, y + 1f * sc, badgeSize, badgeSize);
                    Color bFill = VisualDesign.HighContrast ? SystemColors.Control : Color.FromArgb(dark ? 36 : 24, accent);
                    Color bBrd = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 115 : 85, accent);
                    Color bFg = VisualDesign.HighContrast ? SystemColors.WindowText : (dark ? ThemePalette.Blend(accent, Color.White, 52) : ThemePalette.Blend(accent, Color.Black, 30));
                    using (var br = new SolidBrush(bFill)) g.FillEllipse(br, badgeR);
                    using (var pen = new Pen(bBrd, 1f)) g.DrawEllipse(pen, badgeR);
                    TextRenderer.DrawText(
                        g,
                        (i + 1).ToString(),
                        numFont,
                        Rectangle.Round(badgeR),
                        bFg,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

                    var textR = new Rectangle(textX, y, safeTextW, rh);
                    TextRenderer.DrawText(
                        g,
                        steps[i],
                        textFont,
                        textR,
                        VisualDesign.HighContrast ? SystemColors.WindowText : fgSub,
                        TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);

                    y += rh + rowGap;
                }
            }
        }

        readonly ThemePalette palette;
        readonly bool dark;
        readonly float uiScale;
        readonly SupporterBadgeInfo badge;
        readonly string normalizedToken;
        readonly Action<string> onQqNumberAccepted;
        readonly Action<string, string, string, string> onOffline2faUpdated;
        readonly Action onOffline2faRevoked;
        readonly Color canvasBg;
        readonly Color cardBg;
        readonly Color inputBg;
        readonly Color accent;
        readonly Color fgMain;
        readonly Color fgSub;
        readonly Color headerFill;
        readonly Color headerBorder;
        readonly Color cardBorder;
        readonly Color resultFill;
        readonly Color resultBorder;

        Font fTitleBar;
        Font fHeroTitle;
        Font fSection;
        Font fBody;
        Font fSub;
        Font fBadge;
        Font fDigit;
        Font fCode;
        float customDpiScale = 1f;

        readonly BufferedPanel headerBar;
        readonly BufferedPanel headerCard;
        readonly Label headerTitleLabel;
        readonly Label introLabel;
        readonly BufferedPanel formCard;
        readonly Label qqLabel;
        readonly Label qqHintLabel;
        readonly TableLayoutPanel inputRow;
        readonly TextBox qqInput;
        readonly QqInputSurface qqSurface;
        readonly ControlCenterButton fetchBtn;
        readonly ControlCenterButton offline2faBtn;
        readonly Label statusLabel;
        readonly BufferedPanel resultCard;
        readonly Label groupValueLabel;
        readonly Label codeValueLabel;
        readonly Label expiryLabel;
        readonly ControlCenterButton copyGroupBtn;
        readonly ControlCenterButton copyCodeBtn;
        readonly BufferedPanel guideCard;
        readonly Label guideTitleLabel;
        readonly GuideStepPanel guideStepsPanel;
        readonly ControlCenterButton closeBtn;
        readonly TableLayoutPanel root;
        readonly FlowLayoutPanel buttons;

        string currentGroupId = "";
        string currentJoinCode = "";
        string cachedOffline2faTag = "";
        string cachedOffline2faSecret = "";
        string cachedVipGroupId = "";
        string cachedVipGroupName = "";
        bool offline2faAvailable;
        bool requesting;
        bool resultExpanded;
        bool closeBtnHovered;

        internal SupporterQqGroupDialog(ThemePalette palette, bool dark, float uiScale, SupporterBadgeInfo badge, string rawToken, string initialQqNumber = null, Action<string> onQqNumberAccepted = null, string offline2faTag = null, string offline2faSecret = null, string cachedGroupId = null, string cachedGroupName = null, Action<string, string, string, string> onOffline2faUpdated = null, Action onOffline2faRevoked = null)
            : base(dark) {
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.uiScale = 1f;
            this.badge = badge;
            this.normalizedToken = SupporterBadgeVerifier.NormalizeTokenInput(rawToken);
            this.onQqNumberAccepted = onQqNumberAccepted;
            this.onOffline2faUpdated = onOffline2faUpdated;
            this.onOffline2faRevoked = onOffline2faRevoked;
            string cleanTag = (offline2faTag ?? "").Trim().ToUpperInvariant();
            string cleanSec = (offline2faSecret ?? "").Trim().ToUpperInvariant();
            if (SupporterOffline2fa.IsValidCredential(cleanTag, cleanSec)) {
                cachedOffline2faTag = cleanTag;
                cachedOffline2faSecret = cleanSec;
                offline2faAvailable = true;
            }
            string cleanGid = (cachedGroupId ?? "").Trim();
            if (System.Text.RegularExpressions.Regex.IsMatch(cleanGid, @"\A[1-9][0-9]{4,14}\z")) {
                cachedVipGroupId = cleanGid;
            }
            cachedVipGroupName = (cachedGroupName ?? "").Trim();

            canvasBg = VisualDesign.HighContrast ? SystemColors.Window : this.palette.WindowBackground;
            cardBg = VisualDesign.HighContrast ? SystemColors.Window : this.palette.Card;
            inputBg = VisualDesign.HighContrast ? SystemColors.Window : (dark ? Color.FromArgb(20, 22, 26) : Color.FromArgb(247, 248, 251));
            accent = badge != null ? badge.AccentColor(dark) : this.palette.Accent;
            fgMain = VisualDesign.HighContrast ? SystemColors.WindowText : this.palette.Foreground;
            fgSub = VisualDesign.HighContrast ? SystemColors.WindowText : ControlCenterTokens.SecondaryText(this.palette, dark);
            headerFill = VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(cardBg, accent, dark ? 16 : 9);
            headerBorder = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 112 : 84, accent);
            cardBorder = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 98 : 76, this.palette.Border);
            resultFill = VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(cardBg, accent, dark ? 14 : 7);
            resultBorder = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 142 : 108, accent);

            float sc = this.uiScale;
            fTitleBar = new Font("Microsoft YaHei UI", (float)Math.Round(13.5f * sc), FontStyle.Bold, GraphicsUnit.Pixel);
            fHeroTitle = new Font("Microsoft YaHei UI", (float)Math.Round(15f * sc), FontStyle.Bold, GraphicsUnit.Pixel);
            fSection = new Font("Microsoft YaHei UI", (float)Math.Round(13f * sc), FontStyle.Bold, GraphicsUnit.Pixel);
            fBody = new Font("Microsoft YaHei UI", (float)Math.Round(12.5f * sc), FontStyle.Regular, GraphicsUnit.Pixel);
            fSub = new Font("Microsoft YaHei UI", (float)Math.Round(11.5f * sc), FontStyle.Regular, GraphicsUnit.Pixel);
            fBadge = new Font("Segoe UI", (float)Math.Round(11f * sc), FontStyle.Bold, GraphicsUnit.Pixel);
            fDigit = new Font("Segoe UI", (float)Math.Round(14f * sc), FontStyle.Regular, GraphicsUnit.Pixel);
            fCode = new Font("Segoe UI", (float)Math.Round(14f * sc), FontStyle.Bold, GraphicsUnit.Pixel);

            Text = "支持者 VIP 交流群";
            Name = "SupporterQqGroupDialog";
            ClientSize = new Size(564, 438);
            Padding = new Padding(18, 12, 18, 16);
            BackColor = canvasBg;
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            HandleCreated += delegate { ApplyFramelessChrome(); };

            root = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 7,
                BackColor = canvasBg,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34f)); // 自定义可拖拽顶栏
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 顶部档位身份头卡
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 中部 QQ 绑定表单卡
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 高亮结果卡
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 底部三步指引卡
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f)); // 吸收剩余空间
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 底部关闭按钮条

            // 0. 无边框可拖拽顶栏（对齐 SupporterHonorDialog）
            string sym = (badge != null && badge.TierCode == "founder" && badge.BadgeStyle == "star") ? "crown" : (badge != null && !String.IsNullOrEmpty(badge.BadgeStyle) ? badge.BadgeStyle : "star");
            headerBar = new BufferedPanel {
                Name = "SupporterQqHeaderBar",
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 6),
                BackColor = canvasBg,
                Cursor = Cursors.SizeAll
            };
            headerBar.MouseDown += delegate(object sender, MouseEventArgs e) {
                float curSc = ControlCenterTokens.ScaleFor(headerBar, 1f);
                if (e.Button == MouseButtons.Left && e.X < headerBar.Width - (int)Math.Round(36 * curSc)) {
                    ReleaseCapture();
                    SendMessage(Handle, WM_NCLBUTTONDOWN, new IntPtr(HTCAPTION), IntPtr.Zero);
                }
            };
            headerBar.MouseMove += delegate(object sender, MouseEventArgs e) {
                float curSc = ControlCenterTokens.ScaleFor(headerBar, 1f);
                float lw = headerBar.Width / curSc, lh = headerBar.Height / curSc;
                var cr = new RectangleF(lw - 28f, (lh - 26f) / 2f, 26f, 26f);
                bool nextHov = cr.Contains(new PointF(e.X / curSc, e.Y / curSc));
                if (nextHov != closeBtnHovered) {
                    closeBtnHovered = nextHov;
                    headerBar.Cursor = closeBtnHovered ? NativeCursors.Hand : Cursors.SizeAll;
                    headerBar.Invalidate();
                }
            };
            headerBar.MouseLeave += delegate {
                if (closeBtnHovered) {
                    closeBtnHovered = false;
                    headerBar.Cursor = Cursors.SizeAll;
                    headerBar.Invalidate();
                }
            };
            headerBar.MouseUp += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Left && closeBtnHovered) Close();
            };
            headerBar.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(canvasBg);
                float curSc = ControlCenterTokens.ScaleFor(headerBar, 1f);
                var st = g.Save();
                g.ScaleTransform(curSc, curSc);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    float lw = headerBar.Width / curSc, lh = headerBar.Height / curSc;
                    if (!VisualDesign.HighContrast && lw > 4f && lh > 4f) {
                        using (var hGlow = new LinearGradientBrush(new RectangleF(0f, 0f, lw, lh),
                            Color.FromArgb(dark ? 28 : 16, accent), canvasBg, 90f)) {
                            g.FillRectangle(hGlow, 0f, 0f, lw, lh);
                        }
                    }
                    CompactRenderer.DrawSymbol(g, sym, new RectangleF(2f, (lh - 15f) / 2f, 15f, 15f), accent);
                    using (CompactRenderer.BeginControlTextSurface(g)) {
                        CompactRenderer.DrawLabel(g, "支持者 VIP 交流群", new RectangleF(23f, 0f, Math.Max(80f, lw - 62f), lh), 13.5f, true, fgMain, StringAlignment.Near);
                    }
                    var cr = new RectangleF(lw - 28f, (lh - 26f) / 2f, 26f, 26f);
                    Color circleBg = VisualDesign.HighContrast
                        ? (closeBtnHovered ? SystemColors.Highlight : SystemColors.Window)
                        : Color.FromArgb(closeBtnHovered ? (dark ? 52 : 30) : (dark ? 24 : 12), fgMain);
                    using (var cb = new SolidBrush(circleBg)) g.FillEllipse(cb, cr);
                    if (VisualDesign.HighContrast) {
                        using (var cp = new Pen(SystemColors.WindowText, 1f)) g.DrawEllipse(cp, cr);
                    }
                    Color xCol = VisualDesign.HighContrast && closeBtnHovered ? SystemColors.HighlightText : (closeBtnHovered ? fgMain : this.palette.Muted);
                    using (var xp = new Pen(xCol, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        float cx = cr.X + cr.Width / 2f, cy = cr.Y + cr.Height / 2f;
                        g.DrawLine(xp, cx - 4f, cy - 4f, cx + 4f, cy + 4f);
                        g.DrawLine(xp, cx + 4f, cy - 4f, cx - 4f, cy + 4f);
                    }
                } finally { g.Restore(st); }
            };

            // 1. 顶部档位身份头卡
            string tierName = badge != null ? badge.TierLabel : "项目支持者";
            string nick = badge != null ? badge.Nickname : "";
            string glyph = badge != null && !String.IsNullOrEmpty(badge.Glyph) ? (badge.Glyph + " ") : "";
            headerCard = CreateRoundedCard(
                "SupporterQqHeaderCard",
                headerFill,
                headerBorder,
                new Padding(VisualDesign.HighContrast ? 16 : 30, 12, 16, 12),
                new Padding(0, 0, 0, 12),
                true,
                false);
            var headerInner = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = headerFill,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            headerInner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            headerInner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            headerInner.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            headerTitleLabel = new Label {
                Name = "SupporterQqHeaderTitleLabel",
                Text = glyph + tierName + (String.IsNullOrEmpty(nick) ? "" : ("  ·  " + nick)),
                AutoSize = true,
                UseMnemonic = false,
                Font = fHeroTitle,
                BackColor = headerFill,
                ForeColor = fgMain,
                Margin = new Padding(0, 0, 0, 5)
            };
            introLabel = new Label {
                Name = "SupporterQqGroupIntroLabel",
                Text = "同步推送正式版与测试版完整压缩包 · 1 枚感谢码绑定 1 个 QQ（入群前可随时更正，退群重进须重取 30 分钟新口令）",
                AutoSize = true,
                UseMnemonic = false,
                Font = fSub,
                BackColor = headerFill,
                ForeColor = fgSub,
                Margin = Padding.Empty
            };
            headerInner.Controls.Add(headerTitleLabel, 0, 0);
            headerInner.Controls.Add(introLabel, 0, 1);
            headerCard.Controls.Add(headerInner);
            headerCard.SizeChanged += delegate { UpdateWrapWidths(headerCard.Width); };

            // 2. 中部 QQ 绑定表单卡
            formCard = CreateRoundedCard(
                "SupporterQqFormCard",
                cardBg,
                cardBorder,
                new Padding(16, 14, 16, 13),
                new Padding(0, 0, 0, 12),
                false,
                false);
            var formInner = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 4,
                BackColor = cardBg,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            formInner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            formInner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            formInner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            formInner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            formInner.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var labelRow = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = cardBg,
                Margin = new Padding(0, 0, 0, 9),
                Padding = Padding.Empty
            };
            labelRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            labelRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            labelRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            qqLabel = new Label {
                Text = "绑定用于加群的本人 QQ 号",
                AutoSize = true,
                UseMnemonic = false,
                Font = fSection,
                BackColor = cardBg,
                ForeColor = fgMain,
                Margin = Padding.Empty
            };
            qqHintLabel = new Label {
                Text = "入群前填错可直接更正",
                AutoSize = true,
                UseMnemonic = false,
                Font = fSub,
                BackColor = cardBg,
                ForeColor = this.palette.Muted,
                Anchor = AnchorStyles.Right,
                Margin = new Padding(8, 1, 0, 0)
            };
            labelRow.Controls.Add(qqLabel, 0, 0);
            labelRow.Controls.Add(qqHintLabel, 1, 0);

            inputRow = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = cardBg,
                Margin = new Padding(0, 0, 0, 9),
                Padding = Padding.Empty
            };
            inputRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            inputRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            inputRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            int rowH = (int)Math.Round(38f * sc);
            qqInput = new TextBox {
                Name = "SupporterQqNumberInput",
                AccessibleName = "用于加群的本人 QQ 号",
                MaxLength = 24,
                Font = fDigit,
                ForeColor = fgMain,
                Text = SupporterQqJoinClient.IsValidQqNumber(initialQqNumber) ? initialQqNumber.Trim() : ""
            };
            qqSurface = new QqInputSurface(
                qqInput,
                cardBg,
                inputBg,
                VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 82 : 66, this.palette.Border),
                VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 132 : 108, accent),
                accent,
                fgSub,
                dark,
                fBadge,
                fBody) {
                Dock = DockStyle.Fill,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Height = rowH,
                MinimumSize = new Size(0, rowH),
                Margin = new Padding(0, 0, 10, 0)
            };

            fetchBtn = new ControlCenterButton("获取群号与口令", this.palette, dark, fSection, ControlCenterButtonVariant.Primary, null, sc) {
                Name = "SupporterQqFetchButton",
                Anchor = AnchorStyles.Right,
                Margin = Padding.Empty
            };
            fetchBtn.Size = new Size(Math.Max(fetchBtn.Width, (int)Math.Round(126f * sc)), rowH);
            fetchBtn.Click += delegate { BeginFetchJoinCode(); };

            inputRow.Controls.Add(qqSurface, 0, 0);
            inputRow.Controls.Add(fetchBtn, 1, 0);

            statusLabel = new Label {
                Name = "SupporterQqStatusLabel",
                Text = "安全提示：请勿在 QQ 群或验证框发送完整 MF-SUP1. 感谢码。",
                AutoSize = true,
                UseMnemonic = false,
                Font = fSub,
                BackColor = cardBg,
                ForeColor = fgSub,
                Margin = Padding.Empty
            };

            offline2faBtn = new ControlCenterButton("网络连不上？离线 2FA 算码", this.palette, dark, fSub, ControlCenterButtonVariant.Secondary, null, sc) {
                Name = "SupporterQqOffline2faButton",
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 8, 0, 0),
                Visible = offline2faAvailable
            };
            offline2faBtn.Size = new Size(Math.Max(offline2faBtn.Width, (int)Math.Round(210f * sc)), (int)Math.Round(30f * sc));
            offline2faBtn.Click += delegate { GenerateOfflineJoinCode(); };

            formInner.Controls.Add(labelRow, 0, 0);
            formInner.Controls.Add(inputRow, 0, 1);
            formInner.Controls.Add(statusLabel, 0, 2);
            formInner.Controls.Add(offline2faBtn, 0, 3);
            formCard.Controls.Add(formInner);
            formCard.SizeChanged += delegate { UpdateWrapWidths(formCard.Width); };

            // 3. 高亮结果卡（含细分隔线与等宽双按钮）
            resultCard = CreateRoundedCard(
                "SupporterQqResultCard",
                resultFill,
                resultBorder,
                new Padding(16, 13, 16, 12),
                new Padding(0, 0, 0, 12),
                false,
                true);
            resultCard.Visible = false;

            var resTbl = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 3,
                BackColor = resultFill,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            resTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            resTbl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            resTbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            resTbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            resTbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            groupValueLabel = new Label {
                Name = "SupporterQqGroupIdValue",
                Text = "VIP 群号：—",
                AutoSize = true,
                UseMnemonic = false,
                Font = fCode,
                ForeColor = fgMain,
                BackColor = resultFill,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 2, 10, 9)
            };

            copyGroupBtn = new ControlCenterButton("1. 复制群号", this.palette, dark, fBody, ControlCenterButtonVariant.Secondary, null, sc) {
                Name = "SupporterQqCopyGroupButton",
                Anchor = AnchorStyles.Right,
                Margin = new Padding(0, 0, 0, 9)
            };
            copyGroupBtn.Click += delegate { CopySafely(currentGroupId, "已复制纯数字 VIP 群号"); };

            codeValueLabel = new Label {
                Name = "SupporterQqJoinCodeValue",
                Text = "进群口令：—",
                AutoSize = true,
                UseMnemonic = false,
                Font = fCode,
                ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : accent,
                BackColor = resultFill,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 2, 10, 12)
            };

            copyCodeBtn = new ControlCenterButton("2. 复制进群口令", this.palette, dark, fSection, ControlCenterButtonVariant.Primary, null, sc) {
                Name = "SupporterQqCopyCodeButton",
                Anchor = AnchorStyles.Right,
                Margin = new Padding(0, 0, 0, 12)
            };
            int copyBtnW = Math.Max(Math.Max(copyGroupBtn.Width, copyCodeBtn.Width), (int)Math.Round(126f * sc));
            int copyBtnH = (int)Math.Round(33f * sc);
            copyGroupBtn.Size = new Size(copyBtnW, copyBtnH);
            copyCodeBtn.Size = new Size(copyBtnW, copyBtnH);
            copyCodeBtn.Click += delegate { CopySafely(currentJoinCode, "已复制一次性进群口令"); };

            expiryLabel = new Label {
                Name = "SupporterQqExpiryLabel",
                Text = "",
                AutoSize = true,
                UseMnemonic = false,
                Font = fSub,
                ForeColor = fgSub,
                BackColor = resultFill,
                Margin = new Padding(0, 6, 0, 0)
            };

            resTbl.Controls.Add(groupValueLabel, 0, 0);
            resTbl.Controls.Add(copyGroupBtn, 1, 0);
            resTbl.Controls.Add(codeValueLabel, 0, 1);
            resTbl.Controls.Add(copyCodeBtn, 1, 1);
            resTbl.Controls.Add(expiryLabel, 0, 2);
            resTbl.SetColumnSpan(expiryLabel, 2);
            resultCard.Controls.Add(resTbl);
            resultCard.SizeChanged += delegate { UpdateWrapWidths(resultCard.Width); };

            // 4. 底部三步指引卡（带圆形序号徽标）
            guideCard = CreateRoundedCard(
                "SupporterQqGuideCard",
                cardBg,
                cardBorder,
                new Padding(16, 12, 16, 13),
                new Padding(0, 0, 0, 12),
                false,
                false);
            var guideInner = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = cardBg,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            guideInner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            guideInner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            guideInner.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            guideTitleLabel = new Label {
                Name = "SupporterQqGuideTitleLabel",
                Text = "三步自动入群",
                AutoSize = true,
                UseMnemonic = false,
                Font = fSection,
                BackColor = cardBg,
                ForeColor = fgMain,
                Margin = new Padding(0, 0, 0, 8)
            };

            guideStepsPanel = new GuideStepPanel(
                new[] {
                    "点击「1. 复制群号」，在 QQ 搜索该群并点击「申请加群」",
                    "点击「2. 复制进群口令」，粘贴到验证信息框（MFQQ- 开头）",
                    "每次申请须使用 30 分钟内新取的口令，核验后自动入群并设称号"
                },
                cardBg,
                accent,
                fgMain,
                fgSub,
                dark,
                fBadge,
                fBody) {
                Dock = DockStyle.Top,
                Height = 76
            };

            guideInner.Controls.Add(guideTitleLabel, 0, 0);
            guideInner.Controls.Add(guideStepsPanel, 0, 1);
            guideCard.Controls.Add(guideInner);
            guideCard.SizeChanged += delegate { UpdateWrapWidths(guideCard.Width); };

            // 5. 底部按钮栏（统一 ControlCenterButton）
            buttons = new FlowLayoutPanel {
                AutoSize = true,
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = canvasBg,
                Margin = Padding.Empty,
                Padding = new Padding(0, 2, 0, 0)
            };
            closeBtn = new ControlCenterButton("关闭", this.palette, dark, fBody, ControlCenterButtonVariant.Secondary, null, sc) {
                Name = "SupporterQqCloseButton",
                Margin = Padding.Empty
            };
            closeBtn.Size = new Size((int)Math.Round(78f * sc), (int)Math.Round(32f * sc));
            closeBtn.Click += delegate {
                DialogResult = DialogResult.OK;
                Close();
            };
            buttons.Controls.Add(closeBtn);

            root.Controls.Add(headerBar, 0, 0);
            root.Controls.Add(headerCard, 0, 1);
            root.Controls.Add(formCard, 0, 2);
            root.Controls.Add(resultCard, 0, 3);
            root.Controls.Add(guideCard, 0, 4);
            root.Controls.Add(buttons, 0, 6);
            Controls.Add(root);
            CancelButton = null;
            AcceptButton = null;
            ActiveControl = qqInput;

            ConfigureLayout(root, buttons, ComputeContentHeight, ComputeContentHeight);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
            if (keyData == Keys.Escape) {
                DialogResult = DialogResult.OK;
                Close();
                return true;
            }
            if (keyData == Keys.Enter && qqInput != null && !qqInput.IsDisposed && qqInput.Focused) {
                BeginFetchJoinCode();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        void ApplyFramelessChrome() {
            if (!IsHandleCreated || IsDisposed) return;
            try {
                int roundPref = DWMWCP_ROUND;
                DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref roundPref, sizeof(int));
            } catch (Exception ex) { SafeDiagnostic.Transition("supporter_qq", "dwm_corner:" + ex.GetType().Name); }
            if (!VisualDesign.HighContrast) {
                try {
                    int colorRef = accent.R | (accent.G << 8) | (accent.B << 16);
                    DwmSetWindowAttribute(Handle, DWMWA_BORDER_COLOR, ref colorRef, sizeof(int));
                } catch (Exception ex) { SafeDiagnostic.Transition("supporter_qq", "dwm_border:" + ex.GetType().Name); }
            }
            UpdateStaticCornerRegion();
        }

        void UpdateStaticCornerRegion() {
            if (IsDisposed || Disposing || Width < 24 || Height < 24) return;
            float sc = ControlCenterTokens.ScaleFor(this, 1f);
            bool isWin11 = Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= 22000;
            if (isWin11) {
                if (Region != null) { var prev = Region; Region = null; prev.Dispose(); }
                return;
            }
            using (var gp = VisualDesign.RoundRect(0f, 0f, Width, Height, 14f * sc)) {
                var prev = Region;
                Region = new Region(gp);
                if (prev != null) prev.Dispose();
            }
        }

        protected override void OnResize(EventArgs e) {
            base.OnResize(e);
            UpdateStaticCornerRegion();
        }

        protected override void OnPaint(PaintEventArgs e) {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float sc = ControlCenterTokens.ScaleFor(this, 1f);
            var r = new RectangleF(0.75f, 0.75f, Math.Max(4f, ClientSize.Width - 1.5f), Math.Max(4f, ClientSize.Height - 1.5f));
            bool isWin11 = Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= 22000;
            float rad = isWin11 ? 8f * sc : 14f * sc;
            if (!VisualDesign.HighContrast) {
                using (var topGlow = new LinearGradientBrush(new RectangleF(0f, 0f, ClientSize.Width, 60f * sc),
                    Color.FromArgb(dark ? 32 : 18, accent), Color.Transparent, 90f)) {
                    g.FillRectangle(topGlow, 0f, 0f, ClientSize.Width, 60f * sc);
                }
            }
            using (var gp = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, rad))
            using (var br = new LinearGradientBrush(r,
                VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 158 : 132, accent),
                VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 62 : 44, this.palette.Border), 135f))
            using (var pen = new Pen(br, 1.5f)) {
                g.DrawPath(pen, gp);
            }
        }

        protected override void OnShown(EventArgs e) {
            base.OnShown(e);
            FitToWorkingArea(true);
            if (qqInput != null && !qqInput.IsDisposed) {
                qqInput.SelectionStart = qqInput.TextLength;
                qqInput.SelectionLength = 0;
            }
        }

        BufferedPanel CreateRoundedCard(string name, Color fillColor, Color borderColor, Padding padding, Padding margin, bool accentDot, bool resultDivider) {
            var panel = new BufferedPanel {
                Name = name,
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = fillColor,
                Padding = padding,
                Margin = margin
            };
            panel.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(canvasBg);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new RectangleF(0.5f, 0.5f, Math.Max(4f, panel.Width - 1f), Math.Max(4f, panel.Height - 1f));
                CompactRenderer.Fill(g, rect, fillColor, 10f);
                if (accentDot && !VisualDesign.HighContrast) {
                    using (var dot = new SolidBrush(accent)) {
                        g.FillEllipse(dot, rect.Left + 13f, rect.Top + 18f, 8f, 8f);
                    }
                }
                if (resultDivider && expiryLabel != null && !expiryLabel.IsDisposed && expiryLabel.Top > 20) {
                    float dy = expiryLabel.Top - 5f;
                    using (var dp = new Pen(VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 54 : 38, accent), 1f)) {
                        g.DrawLine(dp, rect.Left + 16f, dy, rect.Right - 16f, dy);
                    }
                }
                using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 10f))
                using (var pen = new Pen(borderColor, 1f)) {
                    g.DrawPath(pen, path);
                }
            };
            return panel;
        }

        void UpdateWrapWidths(int bodyWidth) {
            int safeBody = Math.Max(220, bodyWidth);
            SetWrapWidth(introLabel, safeBody - headerCard.Padding.Horizontal - 4);
            SetWrapWidth(statusLabel, safeBody - formCard.Padding.Horizontal - 4);
            SetWrapWidth(expiryLabel, safeBody - resultCard.Padding.Horizontal - 4);
            int copyW = Math.Max(copyGroupBtn.Width, copyCodeBtn.Width);
            SetWrapWidth(groupValueLabel, safeBody - resultCard.Padding.Horizontal - copyW - 20);
            SetWrapWidth(codeValueLabel, safeBody - resultCard.Padding.Horizontal - copyW - 20);
            if (guideStepsPanel != null && !guideStepsPanel.IsDisposed) {
                int gw = Math.Max(180, safeBody - guideCard.Padding.Horizontal - 2);
                int gh = guideStepsPanel.MeasureTotalHeight(gw);
                if (guideStepsPanel.Height != gh) guideStepsPanel.Height = gh;
            }
        }

        static void SetWrapWidth(Label label, int maxWidth) {
            if (label == null || label.IsDisposed) return;
            int w = Math.Max(140, maxWidth);
            if (label.MaximumSize.Width != w) label.MaximumSize = new Size(w, 0);
        }

        static int MeasureLabel(Label lbl, int maxWidth) {
            if (lbl == null || lbl.IsDisposed) return 0;
            int w = Math.Max(140, maxWidth);
            if (lbl.MaximumSize.Width != w) lbl.MaximumSize = new Size(w, 0);
            return lbl.GetPreferredSize(new Size(w, 0)).Height + lbl.Margin.Vertical;
        }

        protected override void ScaleControl(SizeF factor, BoundsSpecified specified) {
            base.ScaleControl(factor, specified);
            if (factor.Width > 0f && !Single.IsNaN(factor.Width) && !Single.IsInfinity(factor.Width) && Math.Abs(factor.Width - 1f) >= 0.001f) {
                ApplyCustomDpiScale(customDpiScale * factor.Width);
            }
        }

        void ApplyCustomDpiScale(float nextScale) {
            if (IsDisposed || Disposing || headerTitleLabel == null) return;
            float sc = Math.Max(1f, Math.Min(5f, nextScale));
            if (Math.Abs(sc - customDpiScale) < 0.01f) return;
            var oldTitle = fTitleBar; var oldHero = fHeroTitle; var oldSec = fSection; var oldBody = fBody;
            var oldSub = fSub; var oldBadge = fBadge; var oldDigit = fDigit; var oldCode = fCode;

            fTitleBar = new Font("Microsoft YaHei UI", (float)Math.Round(13.5f * sc), FontStyle.Bold, GraphicsUnit.Pixel);
            fHeroTitle = new Font("Microsoft YaHei UI", (float)Math.Round(15f * sc), FontStyle.Bold, GraphicsUnit.Pixel);
            fSection = new Font("Microsoft YaHei UI", (float)Math.Round(13f * sc), FontStyle.Bold, GraphicsUnit.Pixel);
            fBody = new Font("Microsoft YaHei UI", (float)Math.Round(12.5f * sc), FontStyle.Regular, GraphicsUnit.Pixel);
            fSub = new Font("Microsoft YaHei UI", (float)Math.Round(11.5f * sc), FontStyle.Regular, GraphicsUnit.Pixel);
            fBadge = new Font("Segoe UI", (float)Math.Round(11f * sc), FontStyle.Bold, GraphicsUnit.Pixel);
            fDigit = new Font("Segoe UI", (float)Math.Round(14f * sc), FontStyle.Regular, GraphicsUnit.Pixel);
            fCode = new Font("Segoe UI", (float)Math.Round(14f * sc), FontStyle.Bold, GraphicsUnit.Pixel);
            customDpiScale = sc;

            headerTitleLabel.Font = fHeroTitle;
            introLabel.Font = fSub;
            qqLabel.Font = fSection;
            qqHintLabel.Font = fSub;
            qqInput.Font = fDigit;
            statusLabel.Font = fSub;
            groupValueLabel.Font = fCode;
            codeValueLabel.Font = fCode;
            expiryLabel.Font = fSub;
            guideTitleLabel.Font = fSection;

            int rowH = (int)Math.Round(38f * sc);
            qqSurface.MinimumSize = new Size(0, rowH);
            qqSurface.UpdateScale(sc, fBadge, fBody);
            guideStepsPanel.UpdateScale(sc, fBadge, fBody);

            fetchBtn.SetFontAndScale(fSection, sc);
            fetchBtn.Size = new Size(Math.Max(fetchBtn.Width, (int)Math.Round(126f * sc)), rowH);
            offline2faBtn.SetFontAndScale(fSub, sc);
            offline2faBtn.Size = new Size(Math.Max(offline2faBtn.Width, (int)Math.Round(210f * sc)), (int)Math.Round(30f * sc));
            copyGroupBtn.SetFontAndScale(fBody, sc);
            copyCodeBtn.SetFontAndScale(fSection, sc);
            int copyBtnW = Math.Max(Math.Max(copyGroupBtn.Width, copyCodeBtn.Width), (int)Math.Round(126f * sc));
            int copyBtnH = (int)Math.Round(33f * sc);
            copyGroupBtn.Size = new Size(copyBtnW, copyBtnH);
            copyCodeBtn.Size = new Size(copyBtnW, copyBtnH);
            if (closeBtn != null) {
                closeBtn.SetFontAndScale(fBody, sc);
                closeBtn.Size = new Size((int)Math.Round(78f * sc), (int)Math.Round(32f * sc));
            }
            if (root != null && root.RowStyles.Count > 0) {
                root.RowStyles[0].Height = (float)Math.Round(34f * sc);
            }

            if (oldTitle != null) oldTitle.Dispose();
            if (oldHero != null) oldHero.Dispose();
            if (oldSec != null) oldSec.Dispose();
            if (oldBody != null) oldBody.Dispose();
            if (oldSub != null) oldSub.Dispose();
            if (oldBadge != null) oldBadge.Dispose();
            if (oldDigit != null) oldDigit.Dispose();
            if (oldCode != null) oldCode.Dispose();
        }

        int ComputeContentHeight(int bodyWidth) {
            int safeBody = Math.Max(220, bodyWidth);
            int hBar = Math.Max(headerBar.Height, (int)Math.Round(34f * customDpiScale)) + headerBar.Margin.Vertical;

            int hHeader = MeasureLabel(headerTitleLabel, safeBody - headerCard.Padding.Horizontal - 4)
                + MeasureLabel(introLabel, safeBody - headerCard.Padding.Horizontal - 4)
                + headerCard.Padding.Vertical + headerCard.Margin.Vertical;

            int lblRowH = Math.Max(MeasureLabel(qqLabel, safeBody - 160), MeasureLabel(qqHintLabel, 140)) + 9;
            int inputRowH = Math.Max(qqSurface.MinimumSize.Height, fetchBtn.Height) + inputRow.Margin.Vertical;
            int hOffline = offline2faAvailable ? (offline2faBtn.Height + offline2faBtn.Margin.Vertical) : 0;
            int hForm = lblRowH
                + inputRowH
                + MeasureLabel(statusLabel, safeBody - formCard.Padding.Horizontal - 4)
                + hOffline
                + formCard.Padding.Vertical + formCard.Margin.Vertical;

            int hResult = 0;
            if (resultExpanded) {
                int copyW = Math.Max(copyGroupBtn.Width, copyCodeBtn.Width);
                int valW = safeBody - resultCard.Padding.Horizontal - copyW - 20;
                int row0 = Math.Max(MeasureLabel(groupValueLabel, valW), copyGroupBtn.Height + copyGroupBtn.Margin.Vertical);
                int row1 = Math.Max(MeasureLabel(codeValueLabel, valW), copyCodeBtn.Height + copyCodeBtn.Margin.Vertical);
                int row2 = MeasureLabel(expiryLabel, safeBody - resultCard.Padding.Horizontal - 4);
                hResult = row0 + row1 + row2 + resultCard.Padding.Vertical + resultCard.Margin.Vertical;
            } else {
                UpdateWrapWidths(safeBody);
            }

            int gw = Math.Max(180, safeBody - guideCard.Padding.Horizontal - 2);
            int stepsH = guideStepsPanel.MeasureTotalHeight(gw);
            if (guideStepsPanel.Height != stepsH) guideStepsPanel.Height = stepsH;
            int hGuide = MeasureLabel(guideTitleLabel, safeBody - guideCard.Padding.Horizontal - 4)
                + stepsH
                + guideCard.Padding.Vertical + guideCard.Margin.Vertical;

            return Math.Max(280, hBar + hHeader + hForm + hResult + hGuide + 4);
        }

        void SetStatus(string message, StatusTone tone) {
            statusLabel.Text = message ?? "";
            if (VisualDesign.HighContrast) {
                statusLabel.ForeColor = SystemColors.WindowText;
            } else if (tone == StatusTone.Error) {
                statusLabel.ForeColor = Theme.Error;
            } else if (tone == StatusTone.Success) {
                statusLabel.ForeColor = accent;
            } else {
                statusLabel.ForeColor = fgSub;
            }
        }

        internal void ApplyJoinCodeResult(SupporterQqJoinCodeResult result) {
            if (IsDisposed || Disposing || result == null) return;
            if (result.Success) {
                currentGroupId = result.GroupId;
                currentJoinCode = result.JoinCode;
                if (System.Text.RegularExpressions.Regex.IsMatch((result.GroupId ?? "").Trim(), @"\A[1-9][0-9]{4,14}\z")) {
                    cachedVipGroupId = result.GroupId.Trim();
                }
                if (!String.IsNullOrWhiteSpace(result.GroupName)) {
                    cachedVipGroupName = result.GroupName.Trim();
                }
                bool updated2fa = false;
                string newTag = (result.Offline2faTag ?? "").Trim().ToUpperInvariant();
                string newSec = (result.Offline2faSecret ?? "").Trim().ToUpperInvariant();
                if (SupporterOffline2fa.IsValidCredential(newTag, newSec)) {
                    cachedOffline2faTag = newTag;
                    cachedOffline2faSecret = newSec;
                    offline2faAvailable = true;
                    offline2faBtn.Visible = true;
                    updated2fa = true;
                }
                offline2faBtn.SetVariant(ControlCenterButtonVariant.Secondary);
                groupValueLabel.Text = "VIP 群号：" + result.GroupId + (String.IsNullOrEmpty(result.GroupName) ? "" : (" · " + result.GroupName));
                copyGroupBtn.Enabled = !String.IsNullOrWhiteSpace(currentGroupId);
                codeValueLabel.Text = "进群口令：" + result.JoinCode;
                int mins = result.TtlSeconds > 0 ? Math.Max(1, (int)Math.Ceiling(result.TtlSeconds / 60.0)) : 30;
                expiryLabel.Text = "绑定 QQ：" + result.QqNumber + " · 有效期约 " + mins + " 分钟（重新获取后旧口令自动作废）";
                resultExpanded = true;
                resultCard.Visible = true;
                SetStatus(result.Message, StatusTone.Success);
                if (IsHandleCreated) {
                    FitToWorkingArea(false);
                } else {
                    PerformLayout();
                }
                if (onQqNumberAccepted != null) onQqNumberAccepted(result.QqNumber);
                if (onOffline2faUpdated != null && (updated2fa || !String.IsNullOrEmpty(cachedVipGroupId))) {
                    onOffline2faUpdated(cachedOffline2faTag, cachedOffline2faSecret, cachedVipGroupId, cachedVipGroupName);
                }
            } else {
                resultExpanded = false;
                resultCard.Visible = false;
                if (result.ErrorCode == "revoked") {
                    cachedOffline2faTag = "";
                    cachedOffline2faSecret = "";
                    offline2faAvailable = false;
                    offline2faBtn.Visible = false;
                    if (onOffline2faRevoked != null) onOffline2faRevoked();
                }
                string msg = result.Message ?? "获取进群口令失败，请稍后重试。";
                bool netFailure = result.ErrorCode == "network" || result.ErrorCode == "qq_vip_unavailable";
                if (netFailure && offline2faAvailable) {
                    offline2faBtn.SetVariant(ControlCenterButtonVariant.Primary);
                    if (!msg.Contains("离线")) msg += " 可直接点击下方「离线 2FA 算码」纯本地生成进群口令。";
                } else if (netFailure) {
                    offline2faBtn.SetVariant(ControlCenterButtonVariant.Secondary);
                    if (!msg.Contains("离线")) msg += "（联网激活或取码成功一次后，本机将自动缓存离线 2FA 兜底凭证。）";
                }
                SetStatus(msg, StatusTone.Error);
                if (IsHandleCreated) {
                    FitToWorkingArea(false);
                } else {
                    PerformLayout();
                }
            }
        }

        internal void GenerateOfflineJoinCode() {
            if (IsDisposed || Disposing || requesting) return;
            string qq = (qqInput.Text ?? "").Trim();
            if (!SupporterQqJoinClient.IsValidQqNumber(qq)) {
                SetStatus("请输入正确的 QQ 号（5–12 位纯数字，不以 0 开头）。", StatusTone.Error);
                qqInput.Focus();
                return;
            }
            if (!offline2faAvailable || !SupporterOffline2fa.IsValidCredential(cachedOffline2faTag, cachedOffline2faSecret)) {
                SetStatus("本机尚未缓存离线 2FA 凭证，请先在可联网环境激活或取码一次。", StatusTone.Error);
                return;
            }
            DateTime utcNow = DateTime.UtcNow;
            string code = SupporterOffline2fa.GenerateJoinCode(cachedOffline2faTag, cachedOffline2faSecret, qq, utcNow);
            if (String.IsNullOrEmpty(code)) {
                SetStatus("离线口令计算失败，请检查本机 QQ 号与凭证状态。", StatusTone.Error);
                return;
            }
            currentGroupId = cachedVipGroupId ?? "";
            currentJoinCode = code;
            if (!String.IsNullOrEmpty(currentGroupId)) {
                groupValueLabel.Text = "VIP 群号：" + currentGroupId + (String.IsNullOrEmpty(cachedVipGroupName) ? "" : (" · " + cachedVipGroupName));
                copyGroupBtn.Enabled = true;
            } else {
                groupValueLabel.Text = "VIP 群号：未缓存（联网成功一次后自动记住）";
                copyGroupBtn.Enabled = false;
            }
            codeValueLabel.Text = "进群口令：" + code;
            int secsLeft = SupporterOffline2fa.SecondsRemainingInSlot(utcNow);
            expiryLabel.Text = "离线 2FA 兜底口令 · 仅限 QQ " + qq + " · 约 5–10 分钟内有效（当前窗口余 " + secsLeft + " 秒，本机 " + utcNow.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "，误差超 5 分钟请先校时）";
            resultExpanded = true;
            resultCard.Visible = true;
            SetStatus("已离线生成 MF2F- 兜底口令（0 联网），复制后直接粘贴到加群验证框即可。", StatusTone.Success);
            if (IsHandleCreated) {
                FitToWorkingArea(false);
            } else {
                PerformLayout();
            }
            if (onQqNumberAccepted != null) onQqNumberAccepted(qq);
        }

        void BeginFetchJoinCode() {
            if (requesting) return;
            string qq = (qqInput.Text ?? "").Trim();
            if (!SupporterQqJoinClient.IsValidQqNumber(qq)) {
                SetStatus("请输入正确的 QQ 号（5–12 位纯数字，不以 0 开头）。", StatusTone.Error);
                qqInput.Focus();
                return;
            }
            if (badge == null) {
                SetStatus("请先激活支持者感谢码后再获取进群口令。", StatusTone.Error);
                return;
            }
            requesting = true;
            fetchBtn.Enabled = false;
            fetchBtn.Text = "获取中…";
            fetchBtn.Invalidate();
            qqInput.Enabled = false;
            qqSurface.Invalidate();
            SetStatus("正在向验证服务申请一次性进群口令…", StatusTone.Normal);
            string tokenCopy = normalizedToken;
            string devId = badge.RequiresDeviceActivation ? SupporterDeviceIdentity.CurrentDeviceId : "";

            ThreadPool.QueueUserWorkItem(delegate {
                SupporterQqJoinCodeResult result;
                try {
                    result = SupporterQqJoinClient.RequestJoinCode(tokenCopy, qq, devId);
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("supporter_qq", "ui_fetch_err:" + ex.GetType().Name);
                    result = new SupporterQqJoinCodeResult(false, "", "", "", "", "", "", 0, false, "error", "获取进群口令失败，请稍后重试。");
                }
                if (IsDisposed || Disposing || !IsHandleCreated) return;
                try {
                    BeginInvoke(new MethodInvoker(delegate {
                        if (IsDisposed || Disposing) return;
                        requesting = false;
                        fetchBtn.Enabled = true;
                        fetchBtn.Text = "重新获取";
                        fetchBtn.Invalidate();
                        qqInput.Enabled = true;
                        qqSurface.Invalidate();
                        ApplyJoinCodeResult(result);
                    }));
                } catch (InvalidOperationException) {
                    // 弹窗已关闭
                }
            });
        }

        void CopySafely(string text, string okHint) {
            if (String.IsNullOrWhiteSpace(text)) return;
            try {
                Clipboard.SetText(text);
                SetStatus(okHint + "。", StatusTone.Success);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("supporter_qq", "copy_err:" + ex.GetType().Name);
                SetStatus("复制失败，请手动选中上方内容复制。", StatusTone.Error);
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                if (fTitleBar != null) fTitleBar.Dispose();
                if (fHeroTitle != null) fHeroTitle.Dispose();
                if (fSection != null) fSection.Dispose();
                if (fBody != null) fBody.Dispose();
                if (fSub != null) fSub.Dispose();
                if (fBadge != null) fBadge.Dispose();
                if (fDigit != null) fDigit.Dispose();
                if (fCode != null) fCode.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
