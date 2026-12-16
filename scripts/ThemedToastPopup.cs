using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    internal enum ToastActionKind {
        Dismiss = 0,
        SnoozeOneHour = 1,
        MuteToday = 2,
        ViewDetails = 3
    }

    internal sealed class ThemedToastRequest {
        internal BatteryAlertSeverity Severity;
        internal string Title;
        internal string Body;
        internal string[] DeviceKeys;
        internal string PrimaryDeviceKey;
        internal string DeviceName;
        internal string DeviceKind;
        internal int? Percent;
        internal bool Approximate;
        internal bool Charging;
    }

    // Focus-safe (WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW) custom-drawn themed alert card.
    // Works identically in portable ZIP and installed modes without start-menu AUMID/COM registration.
    internal sealed class ThemedToastPopup : Form {
        const int WS_EX_TOPMOST = 0x00000008;
        const int WS_EX_TOOLWINDOW = 0x00000080;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int CS_DROPSHADOW = 0x00020000;
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;
        const int AutoCloseDurationMs = 8000;
        const int AutoCloseTickMs = 50;
        const int AutoCloseReducedTickMs = 500;
        const int DwmWindowCornerPreferenceAttr = 33;
        const int DwmBorderColorAttr = 34;
        const int DwmCornerRound = 2;

#if MYFINDER_TESTS
        internal static bool SuppressLiveShow = true;
#else
        internal static bool SuppressLiveShow = false;
#endif

        readonly ThemedToastRequest request;
        readonly Action<ToastActionKind, ThemedToastRequest> onAction;
        readonly Timer autoCloseTimer;
        readonly List<ActionButtonHit> buttonHits = new List<ActionButtonHit>();
        RectangleF ringRect;
        RectangleF badgeRect;
        RectangleF statusPillRect;
        string statusPillText;
        float contentX;
        float bodyY;
        float dividerY;
        RectangleF closeHitRect;
        int hoveredAction = -1;
        bool dark;
        float uiScale = 1f;
        bool mouseInside;
        bool dwmRounded;
        int autoCloseStepMs = AutoCloseTickMs;
        bool animateCountdown = true;
        int remainingAutoCloseMs = AutoCloseDurationMs;
        bool actionTriggered;
        bool disposed;

        internal sealed class ActionButtonHit {
            internal ToastActionKind Kind;
            internal string Label;
            internal RectangleF Rect;
            internal bool Primary;
        }

        static float ClampScale(float scale) {
            if (Single.IsNaN(scale) || Single.IsInfinity(scale)) return 1f;
            return Math.Max(1f, Math.Min(3f, scale));
        }

        internal ThemedToastPopup(ThemedToastRequest req, bool darkTheme, float scale, Action<ToastActionKind, ThemedToastRequest> handler) {
            request = req ?? new ThemedToastRequest { Severity = BatteryAlertSeverity.Warning, Title = "外设电量提醒", Body = "" };
            dark = darkTheme;
            uiScale = ClampScale(scale);
            onAction = handler;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

            RebuildLayout();

            autoCloseTimer = new Timer { Interval = AutoCloseTickMs };
            autoCloseTimer.Tick += delegate {
                if (disposed || IsDisposed || !IsHandleCreated || mouseInside) return;
                remainingAutoCloseMs = Math.Max(0, remainingAutoCloseMs - autoCloseStepMs);
                if (remainingAutoCloseMs <= 0) {
                    autoCloseTimer.Stop();
                    TriggerAction(ToastActionKind.Dismiss);
                    return;
                }
                if (animateCountdown) {
                    int barH = Math.Max(4, S(10));
                    Invalidate(new Rectangle(0, Math.Max(0, ClientSize.Height - barH), ClientSize.Width, barH));
                }
            };
        }

        protected override bool ShowWithoutActivation {
            get { return true; }
        }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.ClassStyle |= CS_DROPSHADOW;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);
            ApplyWindowChrome();
        }

        internal int ExStyleFlags {
            get { return CreateParams.ExStyle; }
        }

        internal IList<ActionButtonHit> ButtonsForTest {
            get { return buttonHits.AsReadOnly(); }
        }

        internal RectangleF CloseButtonRectForTest {
            get { return closeHitRect; }
        }

        int S(int px) {
            return (int)Math.Round(px * uiScale);
        }

        static string NormalizeKindSymbol(string kind) {
            if (String.IsNullOrEmpty(kind)) return null;
            string k = kind.Trim().ToLowerInvariant();
            if (k == "mouse" || k == "keyboard" || k == "headset" || k == "earbuds" || k == "gamepad" || k == "phone" || k == "speaker") {
                return k;
            }
            return null;
        }

        static string FormatStatusPill(ThemedToastRequest req) {
            if (req == null) return "";
            if (req.Severity == BatteryAlertSeverity.FullCharge) {
                if (req.Percent.HasValue) return Math.Max(0, Math.Min(100, req.Percent.Value)) + "%";
                return "100%";
            }
            if (req.Percent.HasValue) {
                int p = Math.Max(0, Math.Min(100, req.Percent.Value));
                return (req.Approximate ? "≈" : "") + p + "%";
            }
            if (req.Severity == BatteryAlertSeverity.StartedCharging) return "充电中";
            return "";
        }

        static double RelativeLuminance(Color c) {
            double r = SrgbChannel(c.R / 255.0);
            double g = SrgbChannel(c.G / 255.0);
            double b = SrgbChannel(c.B / 255.0);
            return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }

        static double SrgbChannel(double ch) {
            return ch <= 0.03928 ? ch / 12.92 : Math.Pow((ch + 0.055) / 1.055, 2.4);
        }

        static Color ContrastInkOn(Color background) {
            return RelativeLuminance(background) > 0.36 ? Color.FromArgb(18, 22, 20) : Color.White;
        }

        internal void UpdateAppearance(bool darkTheme, float scale) {
            if (disposed || IsDisposed) return;
            dark = darkTheme;
            uiScale = ClampScale(scale);
            RebuildLayout();
            ApplyWindowChrome();
            Invalidate();
        }

        internal void RebuildLayout() {
            if (disposed || IsDisposed) return;
            int width = S(368);
            int padX = S(16);
            int topY = S(15);
            int closeSize = S(26);
            int ringSize = S(44);

            ringRect = new RectangleF(padX, topY + S(2), ringSize, ringSize);
            int badgeSize = S(17);
            badgeRect = new RectangleF(ringRect.Right - S(15), ringRect.Bottom - S(15), badgeSize, badgeSize);
            contentX = ringRect.Right + S(14);

            bool includeSnooze = request.Severity == BatteryAlertSeverity.Warning || request.Severity == BatteryAlertSeverity.Critical;
            var specs = new List<ActionButtonHit>();
            if (includeSnooze) {
                specs.Add(new ActionButtonHit { Kind = ToastActionKind.SnoozeOneHour, Label = "1 小时后提醒", Primary = false });
            }
            specs.Add(new ActionButtonHit { Kind = ToastActionKind.MuteToday, Label = "今日免打扰", Primary = false });
            specs.Add(new ActionButtonHit { Kind = ToastActionKind.ViewDetails, Label = "查看详情", Primary = true });

            float gap = S(8);
            float totalBtnsW = 0f;
            using (var bmp = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(bmp))
            using (var btnFont = new Font("Microsoft YaHei UI", 12f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel)) {
                for (int i = 0; i < specs.Count; i++) {
                    var item = specs[i];
                    float textW = (float)Math.Ceiling(g.MeasureString(item.Label, btnFont).Width);
                    float w = Math.Max(item.Primary ? S(86) : S(80), textW + S(22));
                    item.Rect = new RectangleF(0f, 0f, w, S(30));
                    totalBtnsW += w;
                    if (i > 0) totalBtnsW += gap;
                }
            }
            if (padX * 2 + totalBtnsW > width) {
                width = (int)Math.Ceiling(padX * 2 + totalBtnsW);
            }
            closeHitRect = new RectangleF(width - S(11) - closeSize, topY - S(3), closeSize, closeSize);

            statusPillText = FormatStatusPill(request);
            statusPillRect = RectangleF.Empty;
            float pillW = 0f;
            int pillH = S(20);
            float bodyHeight = S(20);
            using (var bmp = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(bmp)) {
                if (!String.IsNullOrEmpty(statusPillText)) {
                    using (var pillFont = new Font("Microsoft YaHei UI", 11f * uiScale, FontStyle.Bold, GraphicsUnit.Pixel)) {
                        float textW = (float)Math.Ceiling(g.MeasureString(statusPillText, pillFont).Width);
                        pillW = Math.Max(S(38), textW + S(14));
                    }
                }
                using (var titleFont = new Font("Microsoft YaHei UI", 14f * uiScale, FontStyle.Bold, GraphicsUnit.Pixel)) {
                    float titleW = (float)Math.Ceiling(g.MeasureString(request.Title ?? "外设电量提醒", titleFont).Width);
                    float maxRight = closeHitRect.Left - S(8);
                    float pillX = contentX + titleW + S(8);
                    if (pillW > 0f && pillX + pillW <= maxRight) {
                        statusPillRect = new RectangleF(pillX, topY + S(1), pillW, pillH);
                    } else if (pillW > 0f && contentX + S(72) + S(8) + pillW <= maxRight) {
                        statusPillRect = new RectangleF(maxRight - pillW, topY + S(1), pillW, pillH);
                    }
                }
                if (!String.IsNullOrEmpty(request.Body)) {
                    using (var font = new Font("Microsoft YaHei UI", 12.5f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel)) {
                        float bodyMaxW = Math.Max(S(140), width - contentX - padX);
                        var measured = g.MeasureString(request.Body, font, new SizeF(bodyMaxW, S(120)));
                        bodyHeight = Math.Max(S(20), (float)Math.Ceiling(measured.Height) + S(2));
                    }
                }
            }

            bodyY = topY + S(26);
            float contentBottom = Math.Max(ringRect.Bottom, bodyY + bodyHeight);
            dividerY = contentBottom + S(12);
            float actionsTop = dividerY + S(10);
            int btnHeight = S(30);

            buttonHits.Clear();
            float x = width - padX - totalBtnsW;
            for (int i = 0; i < specs.Count; i++) {
                var item = specs[i];
                item.Rect = new RectangleF(x, actionsTop, item.Rect.Width, btnHeight);
                buttonHits.Add(item);
                x += item.Rect.Width + gap;
            }

            int totalHeight = (int)Math.Ceiling(actionsTop + btnHeight + S(17));
            ClientSize = new Size(width, totalHeight);
            if (!dwmRounded) {
                ApplyRoundedRegion();
            }
        }

        void ApplyWindowChrome() {
            if (disposed || IsDisposed || !IsHandleCreated) return;
            if (!VisualDesign.HighContrast) {
                try {
                    int pref = DwmCornerRound;
                    if (NativeToastMethods.DwmSetWindowAttribute(Handle, DwmWindowCornerPreferenceAttr, ref pref, 4) == 0) {
                        var palette = ThemePalette.Current(dark);
                        Color accent = SeverityColor(palette);
                        Color borderColor = ThemePalette.Blend(palette.Border, accent, dark ? 48 : 36);
                        int colorRef = ColorTranslator.ToWin32(borderColor);
                        NativeToastMethods.DwmSetWindowAttribute(Handle, DwmBorderColorAttr, ref colorRef, 4);
                        dwmRounded = true;
                        var prev = Region;
                        if (prev != null) {
                            Region = null;
                            prev.Dispose();
                        }
                        return;
                    }
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("toast_dwm", ex.GetType().Name);
                }
            }
            dwmRounded = false;
            ApplyRoundedRegion();
        }

        void ApplyRoundedRegion() {
            if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
            using (var path = VisualDesign.RoundRect(0, 0, ClientSize.Width, ClientSize.Height, S(12))) {
                var prev = Region;
                Region = new Region(path);
                if (prev != null) prev.Dispose();
            }
        }

        internal void PositionInWorkArea(Rectangle workArea) {
            int margin = S(16);
            int x = Math.Max(workArea.Left + margin, workArea.Right - Width - margin);
            int y = Math.Max(workArea.Top + margin, workArea.Bottom - Height - margin);
            Location = new Point(x, y);
        }

        internal void ShowNonActivating() {
            if (disposed || IsDisposed) return;
            Screen screen = Screen.PrimaryScreen;
            try {
                screen = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("toast_screen", ex.GetType().Name);
            }
            if (screen != null) {
                float dpiScale = ClampScale(NativeDisplay.ScaleAt(screen.WorkingArea.Location));
                if (Math.Abs(dpiScale - uiScale) > 0.02f) {
                    uiScale = dpiScale;
                    RebuildLayout();
                }
                PositionInWorkArea(screen.WorkingArea);
            }
            if (!SuppressLiveShow) {
                bool reduced = VisualDesign.HighContrast
                    || (DeviceSettings.Current != null && DeviceSettings.Current.ReducedMotion)
                    || !SystemInformation.IsMenuAnimationEnabled;
                animateCountdown = !reduced;
                autoCloseStepMs = reduced ? AutoCloseReducedTickMs : AutoCloseTickMs;
                autoCloseTimer.Interval = autoCloseStepMs;
                remainingAutoCloseMs = AutoCloseDurationMs;
                NativeToastMethods.ShowWindow(Handle, NativeToastMethods.SW_SHOWNOACTIVATE);
                NativeToastMethods.SetWindowPos(
                    Handle,
                    NativeToastMethods.HWND_TOPMOST,
                    Left, Top, Width, Height,
                    NativeToastMethods.SWP_NOACTIVATE | NativeToastMethods.SWP_SHOWWINDOW);
                autoCloseTimer.Start();
            }
        }

        internal void TriggerAction(ToastActionKind kind) {
            if (actionTriggered) return;
            actionTriggered = true;
            if (!disposed) autoCloseTimer.Stop();
            var cb = onAction;
            if (!disposed && !IsDisposed) Close();
            if (cb != null) cb(kind, request);
        }

        Color SeverityColor(ThemePalette palette) {
            if (VisualDesign.HighContrast) return palette.Accent;
            if (request.Severity == BatteryAlertSeverity.Critical) return ThemePalette.LevelColor(10, dark);
            if (request.Severity == BatteryAlertSeverity.Warning) return ThemePalette.LevelColor(20, dark);
            if (request.Severity == BatteryAlertSeverity.FullCharge || request.Severity == BatteryAlertSeverity.StartedCharging) {
                return ThemePalette.LevelColor(100, dark);
            }
            return palette.Accent;
        }

        Color AccessibleAccentText(ThemePalette palette, Color accent) {
            if (VisualDesign.HighContrast) return palette.Foreground;
            if (dark) return accent;
            return RelativeLuminance(accent) > 0.25 ? ThemePalette.Blend(accent, palette.Foreground, 70) : accent;
        }

        void PrimaryButtonColors(ThemePalette palette, Color accent, bool hot, out Color bg, out Color fg) {
            if (VisualDesign.HighContrast) {
                bg = hot ? ControlPaint.Light(palette.Accent, 0.08f) : palette.Accent;
                fg = palette.SelectedForeground;
                return;
            }
            Color baseBg;
            if (request.Severity == BatteryAlertSeverity.Critical
                || request.Severity == BatteryAlertSeverity.Warning
                || request.Severity == BatteryAlertSeverity.FullCharge
                || request.Severity == BatteryAlertSeverity.StartedCharging) {
                baseBg = accent;
            } else {
                baseBg = palette.Accent;
            }
            bg = hot ? (dark ? ControlPaint.Light(baseBg, 0.10f) : ControlPaint.Dark(baseBg, 0.08f)) : baseBg;
            fg = ContrastInkOn(bg);
        }

        void PaintHeroRingBadge(Graphics g, ThemePalette palette, Color accent) {
            float stroke = VisualDesign.HighContrast ? Math.Max(1.5f, 1.5f * uiScale) : 3.2f * uiScale;
            var circle = ringRect;
            circle.Inflate(-stroke / 2f, -stroke / 2f);

            if (!VisualDesign.HighContrast) {
                using (var tint = new SolidBrush(Color.FromArgb(dark ? 26 : 16, accent))) {
                    g.FillEllipse(tint, circle);
                }
            }
            using (var trackPen = new Pen(VisualDesign.HighContrast ? SystemColors.WindowText : palette.Track, stroke)) {
                g.DrawEllipse(trackPen, circle);
            }

            int ringPercent = request.Severity == BatteryAlertSeverity.FullCharge
                ? 100
                : (request.Percent.HasValue
                    ? Math.Max(0, Math.Min(100, request.Percent.Value))
                    : (request.Severity == BatteryAlertSeverity.Critical ? 10 : request.Severity == BatteryAlertSeverity.Warning ? 20 : 65));
            Color ringInk = VisualDesign.HighContrast ? SystemColors.Highlight : accent;
            if (ringPercent >= 100) {
                using (var pen = new Pen(ringInk, stroke)) {
                    g.DrawEllipse(pen, circle);
                }
            } else if (ringPercent > 0) {
                using (var pen = new Pen(ringInk, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                    g.DrawArc(pen, circle, -90f, Math.Max(12f, ringPercent * 3.6f));
                }
            }

            string kindSymbol = NormalizeKindSymbol(request.DeviceKind);
            if (!String.IsNullOrEmpty(kindSymbol)) {
                var iconRect = VisualDesign.CenteredRect(ringRect, S(20), S(20));
                Color iconColor = VisualDesign.HighContrast
                    ? palette.Foreground
                    : ThemePalette.Blend(palette.Foreground, palette.Muted, dark ? 42 : 48);
                CompactRenderer.DrawDeviceIcon(g, request.PrimaryDeviceKey, kindSymbol, iconRect, iconColor);
            } else if (request.Severity == BatteryAlertSeverity.FullCharge) {
                CompactRenderer.DrawSymbol(g, "check", VisualDesign.CenteredRect(ringRect, S(18), S(18)), accent);
            } else if (request.Severity == BatteryAlertSeverity.StartedCharging) {
                CompactRenderer.DrawSymbol(g, "bolt", VisualDesign.CenteredRect(ringRect, S(14), S(18)), accent);
            } else {
                DrawExclamation(g, ringRect, accent, 2.2f * uiScale);
            }

            // Corner semantic micro badge with card cutout
            var cutout = badgeRect;
            cutout.Inflate(S(2), S(2));
            using (var cutBrush = new SolidBrush(palette.Card)) {
                g.FillEllipse(cutBrush, cutout);
            }
            Color badgeFill = VisualDesign.HighContrast ? palette.Accent : accent;
            using (var badgeBrush = new SolidBrush(badgeFill)) {
                g.FillEllipse(badgeBrush, badgeRect);
            }
            Color badgeFg = ContrastInkOn(badgeFill);
            if (request.Severity == BatteryAlertSeverity.FullCharge) {
                CompactRenderer.DrawSymbol(g, "check", VisualDesign.CenteredRect(badgeRect, S(10), S(10)), badgeFg);
            } else if (request.Severity == BatteryAlertSeverity.StartedCharging) {
                CompactRenderer.DrawSymbol(g, "bolt", VisualDesign.CenteredRect(badgeRect, S(8), S(10)), badgeFg);
            } else {
                DrawExclamation(g, badgeRect, badgeFg, 1.6f * uiScale);
            }
        }

        static void DrawExclamation(Graphics g, RectangleF box, Color color, float lineWidth) {
            float cx = box.X + box.Width / 2f;
            float h = box.Height;
            using (var pen = new Pen(color, lineWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                g.DrawLine(pen, cx, box.Y + h * 0.25f, cx, box.Y + h * 0.56f);
            }
            float dotR = Math.Max(1.1f, lineWidth * 0.62f);
            using (var brush = new SolidBrush(color)) {
                g.FillEllipse(brush, cx - dotR, box.Y + h * 0.72f - dotR, dotR * 2f, dotR * 2f);
            }
        }

        protected override void OnPaint(PaintEventArgs e) {
            if (disposed || IsDisposed || ClientSize.Width <= 1 || ClientSize.Height <= 1) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            var palette = ThemePalette.Current(dark);
            Color accent = SeverityColor(palette);

            int corner = S(12);
            var bounds = new RectangleF(0.5f, 0.5f, ClientSize.Width - 1f, ClientSize.Height - 1f);
            if (dwmRounded) {
                g.Clear(palette.Card);
            } else {
                CompactRenderer.Fill(g, bounds, palette.Card, corner);
            }

            if (!VisualDesign.HighContrast) {
                float glowH = Math.Min(ClientSize.Height, S(46));
                var glowRect = new RectangleF(0f, 0f, ClientSize.Width, glowH);
                var saved = g.Save();
                if (!dwmRounded) {
                    using (var clip = VisualDesign.RoundRect(0f, 0f, ClientSize.Width, ClientSize.Height, corner)) {
                        g.SetClip(clip, CombineMode.Intersect);
                    }
                }
                using (var glow = new LinearGradientBrush(
                    new PointF(0f, 0f),
                    new PointF(0f, glowH),
                    Color.FromArgb(dark ? 24 : 15, accent),
                    Color.FromArgb(0, accent))) {
                    g.FillRectangle(glow, glowRect);
                }
                g.Restore(saved);
            }

            if (!dwmRounded) {
                Color border = VisualDesign.HighContrast
                    ? palette.Foreground
                    : ThemePalette.Blend(palette.Border, accent, dark ? 52 : 38);
                using (var borderPath = VisualDesign.RoundRect(bounds.X, bounds.Y, bounds.Width, bounds.Height, corner))
                using (var borderPen = new Pen(border, 1f)) {
                    g.DrawPath(borderPen, borderPath);
                }
            }

            PaintHeroRingBadge(g, palette, accent);

            int padX = S(16);
            float titleRight = !statusPillRect.IsEmpty ? statusPillRect.Left - S(8) : closeHitRect.Left - S(8);
            float titleW = Math.Max(S(64), titleRight - contentX);
            using (var titleFont = new Font("Microsoft YaHei UI", 14f * uiScale, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var titleBrush = new SolidBrush(palette.Foreground))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                g.DrawString(request.Title ?? "外设电量提醒", titleFont, titleBrush, new RectangleF(contentX, S(15), titleW, S(22)), sf);
            }

            if (!statusPillRect.IsEmpty && !String.IsNullOrEmpty(statusPillText)) {
                float pillRadius = S(9);
                Color pillFill = palette.StatusFill(accent);
                CompactRenderer.Fill(g, statusPillRect, pillFill, pillRadius);
                Color pillBorder = VisualDesign.HighContrast
                    ? palette.Foreground
                    : Color.FromArgb(dark ? 78 : 55, accent);
                using (var pillPath = VisualDesign.RoundRect(statusPillRect.X, statusPillRect.Y, statusPillRect.Width, statusPillRect.Height, pillRadius))
                using (var pillPen = new Pen(pillBorder, 1f)) {
                    g.DrawPath(pillPen, pillPath);
                }
                using (var pillFont = new Font("Microsoft YaHei UI", 11f * uiScale, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var pillBrush = new SolidBrush(AccessibleAccentText(palette, accent)))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap }) {
                    g.DrawString(statusPillText, pillFont, pillBrush, statusPillRect, sf);
                }
            }

            // Close button with circular hover wash
            bool closeHot = hoveredAction == 99;
            if (closeHot) {
                using (var closeBg = new SolidBrush(palette.Interaction(false))) {
                    g.FillEllipse(closeBg, closeHitRect);
                }
            }
            using (var closePen = new Pen(closeHot ? palette.Foreground : palette.Muted, 1.4f * uiScale) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                float cx = closeHitRect.X + closeHitRect.Width / 2f;
                float cy = closeHitRect.Y + closeHitRect.Height / 2f;
                float r = S(4);
                g.DrawLine(closePen, cx - r, cy - r, cx + r, cy + r);
                g.DrawLine(closePen, cx + r, cy - r, cx - r, cy + r);
            }

            float bodyMaxH = Math.Max(S(18), dividerY - bodyY - S(8));
            float bodyMaxW = Math.Max(S(120), ClientSize.Width - contentX - padX);
            Color bodyInk = VisualDesign.HighContrast
                ? palette.Foreground
                : ThemePalette.Blend(palette.Foreground, palette.Muted, dark ? 95 : 110);
            using (var bodyFont = new Font("Microsoft YaHei UI", 12.5f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var bodyBrush = new SolidBrush(bodyInk))
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter }) {
                g.DrawString(request.Body ?? "", bodyFont, bodyBrush, new RectangleF(contentX, bodyY, bodyMaxW, bodyMaxH), sf);
            }

            Color lineCol = VisualDesign.HighContrast
                ? palette.Border
                : Color.FromArgb(dark ? 22 : 14, palette.Foreground);
            using (var linePen = new Pen(lineCol, 1f)) {
                g.DrawLine(linePen, padX, dividerY, ClientSize.Width - padX, dividerY);
            }

            using (var btnFont = new Font("Microsoft YaHei UI", 12f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap }) {
                float btnRadius = S(8);
                for (int i = 0; i < buttonHits.Count; i++) {
                    var btn = buttonHits[i];
                    bool hot = hoveredAction == i;
                    Color bg;
                    Color fg;
                    if (btn.Primary) {
                        PrimaryButtonColors(palette, accent, hot, out bg, out fg);
                    } else {
                        bg = VisualDesign.HighContrast
                            ? (hot ? palette.Selected : palette.Card)
                            : Color.FromArgb(hot ? (dark ? 28 : 16) : (dark ? 14 : 7), palette.Foreground);
                        fg = palette.Foreground;
                    }
                    CompactRenderer.Fill(g, btn.Rect, bg, btnRadius);
                    if (!btn.Primary) {
                        using (var p = VisualDesign.RoundRect(btn.Rect.X, btn.Rect.Y, btn.Rect.Width, btn.Rect.Height, btnRadius))
                        using (var pen = new Pen(VisualDesign.HighContrast ? palette.Foreground : palette.Border, 1f)) {
                            g.DrawPath(pen, p);
                        }
                    }
                    using (var b = new SolidBrush(fg)) {
                        g.DrawString(btn.Label, btnFont, b, btn.Rect, sf);
                    }
                }
            }

            // Bottom subtle auto-close countdown progress bar
            float barPad = S(14);
            float barW = Math.Max(S(24), ClientSize.Width - barPad * 2f);
            float barH = Math.Max(2f, 2.5f * uiScale);
            float barY = ClientSize.Height - S(6) - barH;
            float barRadius = barH / 2f;
            var trackRect = new RectangleF(barPad, barY, barW, barH);
            CompactRenderer.Fill(g, trackRect, VisualDesign.HighContrast ? palette.Track : Color.FromArgb(dark ? 20 : 12, palette.Foreground), barRadius);
            float ratio = Math.Max(0f, Math.Min(1f, (float)remainingAutoCloseMs / AutoCloseDurationMs));
            if (ratio > 0f) {
                float fillW = Math.Max(barH, barW * ratio);
                Color barColor = VisualDesign.HighContrast ? palette.Accent : Color.FromArgb(dark ? 180 : 195, accent);
                CompactRenderer.Fill(g, new RectangleF(barPad, barY, fillW, barH), barColor, barRadius);
            }
        }

        protected override void OnMouseEnter(EventArgs e) {
            base.OnMouseEnter(e);
            mouseInside = true;
        }

        protected override void OnMouseLeave(EventArgs e) {
            base.OnMouseLeave(e);
            mouseInside = false;
            if (hoveredAction != -1) {
                hoveredAction = -1;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            base.OnMouseMove(e);
            mouseInside = true;
            int next = -1;
            if (closeHitRect.Contains(e.Location)) next = 99;
            else {
                for (int i = 0; i < buttonHits.Count; i++) {
                    if (buttonHits[i].Rect.Contains(e.Location)) {
                        next = i;
                        break;
                    }
                }
            }
            if (next != hoveredAction) {
                hoveredAction = next;
                Cursor = next >= 0 ? NativeCursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseClick(MouseEventArgs e) {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            if (closeHitRect.Contains(e.Location)) {
                TriggerAction(ToastActionKind.Dismiss);
                return;
            }
            for (int i = 0; i < buttonHits.Count; i++) {
                if (buttonHits[i].Rect.Contains(e.Location)) {
                    TriggerAction(buttonHits[i].Kind);
                    return;
                }
            }
        }

        protected override void WndProc(ref Message m) {
            if (m.Msg == WM_MOUSEACTIVATE) {
                m.Result = new IntPtr(MA_NOACTIVATE);
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosed(FormClosedEventArgs e) {
            if (!disposed) {
                autoCloseTimer.Stop();
            }
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing) {
            if (!disposed) {
                disposed = true;
                if (disposing) {
                    autoCloseTimer.Stop();
                    autoCloseTimer.Dispose();
                    if (Region != null) {
                        Region.Dispose();
                        Region = null;
                    }
                }
            }
            base.Dispose(disposing);
        }

        static class NativeToastMethods {
            internal const int SW_SHOWNOACTIVATE = 4;
            internal const uint SWP_NOACTIVATE = 0x0010;
            internal const uint SWP_SHOWWINDOW = 0x0040;
            internal static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

            [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
            [System.Runtime.InteropServices.DllImport("user32.dll")]
            internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

            [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
            [System.Runtime.InteropServices.DllImport("user32.dll")]
            internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

            [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
            [System.Runtime.InteropServices.DllImport("dwmapi.dll", PreserveSig = true)]
            internal static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);
        }
    }
}
