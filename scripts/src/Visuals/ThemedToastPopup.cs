using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using AtkBattery;
using MyFinder.SharedUi;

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
        const int DwmCornerDefault = 0;
        const int DwmCornerDoNotRound = 1;
        const int DwmCornerRound = 2;

        internal static int ResolveDwmCornerPreference(string themeKey, bool highContrast) {
            if (highContrast) return DwmCornerDefault;
            return ThemeTokens6.Normalize(themeKey) == ThemeTokens6.Nothing ? DwmCornerDoNotRound : DwmCornerRound;
        }

        float CardRadiusPx(ThemePalette palette) {
            if (VisualDesign.HighContrast || palette == null) return S(6);
            return palette.CardRadius * uiScale;
        }

        float ButtonRadiusPx(ThemePalette palette) {
            if (VisualDesign.HighContrast || palette == null) return S(4);
            return palette.ButtonRadius * uiScale;
        }

        Color ToastBorderColor(ThemePalette palette, Color accent) {
            if (VisualDesign.HighContrast) return palette.Foreground;
            string key = palette.ThemeKey;
            if (key == ThemeTokens6.Neumorphic) {
                return ThemePalette.Blend(palette.Card, palette.Foreground, dark ? 54 : 46);
            }
            if (key == ThemeTokens6.Nothing) {
                return ThemedContextMenu.ResolveMenuBorderColor(palette.Tokens, false);
            }
            return ThemePalette.Blend(palette.Border, accent, dark ? 48 : 36);
        }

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
        int pressedAction = -1;
        object motionHandle;
        SpringChannel[] actionHoverT = new SpringChannel[0];
        readonly SpringChannel closeHoverT = new SpringChannel(0f, SpringParams.Gentle);
        readonly SpringChannel pressT = new SpringChannel(0f, SpringParams.Snappy);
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
            request = req ?? new ThemedToastRequest { Severity = BatteryAlertSeverity.Warning, Title = Localization.T("toast.default_title", "外设电量提醒"), Body = "" };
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

        internal float ActionHoverForTest(int index) {
            if (index < 0 || index >= actionHoverT.Length) return 0f;
            return Clamp01(actionHoverT[index].Value);
        }

        internal float CloseHoverForTest {
            get { return Clamp01(closeHoverT.Value); }
        }

        internal float PressForTest {
            get { return Clamp01(pressT.Value); }
        }

        static float Clamp01(float value) {
            return value < 0f ? 0f : (value > 1f ? 1f : value);
        }

        // Ease hover/press only on a live window; reduced motion, high contrast and a
        // missing handle snap to the exact discrete colours (no motion timer at all).
        bool MotionAllowed {
            get { return SharedMotionDriver.MotionEnabled && IsHandleCreated && !IsDisposed && !Disposing && !disposed; }
        }

        void SyncMotionTargets() {
            if (disposed || IsDisposed) return;
            bool allow = MotionAllowed;
            for (int i = 0; i < actionHoverT.Length; i++) {
                actionHoverT[i].SetTarget(hoveredAction == i ? 1f : 0f, allow);
            }
            closeHoverT.SetTarget(hoveredAction == 99 ? 1f : 0f, allow);
            pressT.SetTarget(pressedAction >= 0 ? 1f : 0f, allow);
            bool moving = !closeHoverT.Settled || !pressT.Settled;
            for (int i = 0; i < actionHoverT.Length && !moving; i++) {
                if (!actionHoverT[i].Settled) moving = true;
            }
            if (moving) EnsureMotion();
            Invalidate();
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed || Disposing) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (disposed || IsDisposed || Disposing) {
                    motionHandle = null;
                    return false;
                }
                bool active = false;
                if (closeHoverT.Step(dt)) active = true;
                if (pressT.Step(dt)) active = true;
                for (int i = 0; i < actionHoverT.Length; i++) {
                    if (actionHoverT[i].Step(dt)) active = true;
                }
                if (Visible) Invalidate();
                if (!active) motionHandle = null;
                return active;
            });
        }

        int S(int px) {
            return (int)Math.Round(px * uiScale);
        }

        static string NormalizeKindSymbol(string kind) {
            if (String.IsNullOrEmpty(kind)) return null;
            string k = kind.Trim().ToLowerInvariant();
            string sym = ControlCenterTokens.SymbolForKind(k);
            return (sym == "power" && k != "power") ? null : sym;
        }

        static string FormatStatusPill(ThemedToastRequest req) {
            if (req == null) return "";
            if (req.Severity == BatteryAlertSeverity.FullCharge) {
                if (req.Percent.HasValue) return Math.Max(0, Math.Min(100, req.Percent.Value)) + "%";
                return "100%";
            }
            if (req.Severity == BatteryAlertSeverity.ChargeGuardTarget) {
                if (req.Percent.HasValue) return Math.Max(0, Math.Min(100, req.Percent.Value)) + "%";
                return Localization.T("toast.guard_pill", "护电");
            }
            if (req.Percent.HasValue) {
                int p = Math.Max(0, Math.Min(100, req.Percent.Value));
                return (req.Approximate ? "≈" : "") + p + "%";
            }
            if (req.Severity == BatteryAlertSeverity.StartedCharging) return Localization.T("toast.charging_pill", "充电中");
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
                specs.Add(new ActionButtonHit { Kind = ToastActionKind.SnoozeOneHour, Label = Localization.T("toast.btn.snooze_1h", "1 小时后提醒"), Primary = false });
            }
            specs.Add(new ActionButtonHit { Kind = ToastActionKind.MuteToday, Label = Localization.T("toast.btn.mute_today", "今日免打扰"), Primary = false });
            specs.Add(new ActionButtonHit { Kind = ToastActionKind.ViewDetails, Label = Localization.T("toast.btn.view_details", "查看详情"), Primary = true });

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
                    float titleW = (float)Math.Ceiling(g.MeasureString(request.Title ?? Localization.T("toast.default_title", "外设电量提醒"), titleFont).Width);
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
            if (hoveredAction >= buttonHits.Count && hoveredAction != 99) hoveredAction = -1;
            if (actionHoverT.Length != buttonHits.Count) {
                var resized = new SpringChannel[buttonHits.Count];
                for (int i = 0; i < resized.Length; i++) {
                    resized[i] = i < actionHoverT.Length
                        ? actionHoverT[i]
                        : new SpringChannel(0f, SpringParams.Gentle);
                    resized[i].Snap(i == hoveredAction ? 1f : 0f);
                }
                actionHoverT = resized;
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
                    var palette = ThemePalette.Current(dark);
                    int pref = ResolveDwmCornerPreference(palette.ThemeKey, false);
                    if (NativeToastMethods.DwmSetWindowAttribute(Handle, DwmWindowCornerPreferenceAttr, ref pref, 4) == 0) {
                        Color accent = SeverityColor(palette);
                        Color borderColor = ToastBorderColor(palette, accent);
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
            float cardRadius = CardRadiusPx(ThemePalette.Current(dark));
            using (var path = VisualDesign.RoundRect(0, 0, ClientSize.Width, ClientSize.Height, cardRadius)) {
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
                bool reduced = VisualDesign.HighContrast || PopupPages.Reduced;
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
            if (request.Severity == BatteryAlertSeverity.FullCharge || request.Severity == BatteryAlertSeverity.StartedCharging || request.Severity == BatteryAlertSeverity.ChargeGuardTarget) {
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
                || request.Severity == BatteryAlertSeverity.StartedCharging
                || request.Severity == BatteryAlertSeverity.ChargeGuardTarget) {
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
            } else if (request.Severity == BatteryAlertSeverity.FullCharge || request.Severity == BatteryAlertSeverity.ChargeGuardTarget) {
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
            if (request.Severity == BatteryAlertSeverity.FullCharge || request.Severity == BatteryAlertSeverity.ChargeGuardTarget) {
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
            g.PixelOffsetMode = PixelOffsetMode.Default;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            var palette = ThemePalette.Current(dark);
            Color accent = SeverityColor(palette);
            string themeKey = palette.ThemeKey;

            float corner = CardRadiusPx(palette);
            var bounds = new RectangleF(0.5f, 0.5f, ClientSize.Width - 1f, ClientSize.Height - 1f);
            var cardGrad = !VisualDesign.HighContrast && palette.Tokens != null &&
                (themeKey == ThemeTokens6.Mica || themeKey == ThemeTokens6.Leica || themeKey == ThemeTokens6.Neumorphic)
                ? palette.Tokens.GradientOf(ThemeColor.CardBackground) : null;
            if (dwmRounded) {
                if (cardGrad != null) {
                    Color baseBg = themeKey == ThemeTokens6.Mica ? palette.Tokens.OpaqueWindow : palette.Card;
                    Color c1 = ThemeTokens6.Composite(cardGrad.Start, baseBg);
                    Color c2 = ThemeTokens6.Composite(cardGrad.End, baseBg);
                    using (var br = new LinearGradientBrush(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), c1, c2, cardGrad.AngleDegrees - 90f, false)) {
                        g.FillRectangle(br, 0, 0, ClientSize.Width, ClientSize.Height);
                    }
                } else {
                    g.Clear(palette.Card);
                }
            } else {
                if (cardGrad != null) {
                    Color baseBg = themeKey == ThemeTokens6.Mica ? palette.Tokens.OpaqueWindow : palette.Card;
                    Color c1 = ThemeTokens6.Composite(cardGrad.Start, baseBg);
                    Color c2 = ThemeTokens6.Composite(cardGrad.End, baseBg);
                    using (var path = VisualDesign.RoundRect(bounds.X, bounds.Y, bounds.Width, bounds.Height, corner))
                    using (var br = new LinearGradientBrush(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), c1, c2, cardGrad.AngleDegrees - 90f, false)) {
                        g.FillPath(br, path);
                    }
                } else {
                    CompactRenderer.Fill(g, bounds, palette.Card, corner);
                }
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

                if (themeKey == ThemeTokens6.Retro) {
                    float lipH = Math.Max(2f, 2f * uiScale);
                    Color lipColor = dark ? Color.FromArgb(16, 19, 22) : Color.FromArgb(157, 167, 166);
                    using (var lipBrush = new SolidBrush(lipColor)) {
                        g.FillRectangle(lipBrush, 0f, ClientSize.Height - lipH, ClientSize.Width, lipH);
                    }
                }
                if (themeKey == ThemeTokens6.Mica || themeKey == ThemeTokens6.Leica || themeKey == ThemeTokens6.Retro) {
                    int hiAlpha = themeKey == ThemeTokens6.Leica ? (dark ? 30 : 235)
                        : themeKey == ThemeTokens6.Mica ? (dark ? 48 : 225)
                        : (dark ? 26 : 215);
                    float hiInset = dwmRounded ? 1f : Math.Max(1f, corner);
                    if (ClientSize.Width > hiInset * 2f + 2f) {
                        using (var hiPen = new Pen(Color.FromArgb(hiAlpha, Color.White), 1f)) {
                            g.DrawLine(hiPen, hiInset, 1f, ClientSize.Width - hiInset, 1f);
                        }
                    }
                }
                if (themeKey == ThemeTokens6.Neumorphic) {
                    Color hiEdge = dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(225, 255, 255, 255);
                    Color shEdge = dark ? Color.FromArgb(92, 0, 0, 0) : Color.FromArgb(62, 138, 154, 178);
                    float edgeInset = dwmRounded ? 0.5f : Math.Max(1f, corner * 0.6f);
                    using (var pHi = new Pen(hiEdge, 1.2f))
                    using (var pSh = new Pen(shEdge, 1.2f)) {
                        g.DrawLine(pHi, edgeInset, 0.5f, ClientSize.Width - edgeInset, 0.5f);
                        g.DrawLine(pHi, 0.5f, edgeInset, 0.5f, ClientSize.Height - edgeInset);
                        g.DrawLine(pSh, edgeInset, ClientSize.Height - 0.8f, ClientSize.Width - edgeInset, ClientSize.Height - 0.8f);
                        g.DrawLine(pSh, ClientSize.Width - 0.8f, edgeInset, ClientSize.Width - 0.8f, ClientSize.Height - edgeInset);
                    }
                }
            }

            if (!dwmRounded) {
                Color border = ToastBorderColor(palette, accent);
                using (var borderPath = VisualDesign.RoundRect(bounds.X, bounds.Y, bounds.Width, bounds.Height, corner))
                using (var borderPen = new Pen(border, 1f)) {
                    g.DrawPath(borderPen, borderPath);
                }
            } else if (!VisualDesign.HighContrast && themeKey == ThemeTokens6.Nothing) {
                Color border = ToastBorderColor(palette, accent);
                using (var borderPen = new Pen(border, 1f)) {
                    g.DrawRectangle(borderPen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
                }
            }

            PaintHeroRingBadge(g, palette, accent);

            int padX = S(16);
            float titleRight = !statusPillRect.IsEmpty ? statusPillRect.Left - S(8) : closeHitRect.Left - S(8);
            float titleW = Math.Max(S(64), titleRight - contentX);
            using (CompactRenderer.BeginControlTextSurface(g)) {
                CompactRenderer.DrawLabel(g, request.Title ?? "外设电量提醒", new RectangleF(contentX, S(14), titleW, S(24)), 14f * uiScale, true, palette.Foreground, StringAlignment.Near);

                float btnRadius = ButtonRadiusPx(palette);
                if (!statusPillRect.IsEmpty && !String.IsNullOrEmpty(statusPillText)) {
                    float pillRadius = Math.Min(S(9), Math.Max(btnRadius, S(3)));
                    Color pillFill = palette.StatusFill(accent);
                    CompactRenderer.Fill(g, statusPillRect, pillFill, pillRadius);
                    Color pillBorder = VisualDesign.HighContrast
                        ? palette.Foreground
                        : Color.FromArgb(dark ? 78 : 55, accent);
                    using (var pillPath = VisualDesign.RoundRect(statusPillRect.X, statusPillRect.Y, statusPillRect.Width, statusPillRect.Height, pillRadius))
                    using (var pillPen = new Pen(pillBorder, 1f)) {
                        g.DrawPath(pillPen, pillPath);
                    }
                    CompactRenderer.DrawLabel(g, statusPillText, statusPillRect, 11f * uiScale, true, AccessibleAccentText(palette, accent), StringAlignment.Center, StringTrimming.None);
                }

                // Close button with circular hover wash, eased through the shared spring driver
                float closeP = Clamp01(closeHoverT.Value);
                float closePressP = pressedAction == 99 ? Clamp01(pressT.Value) : 0f;
                GraphicsState closeState = null;
                try {
                    if (closePressP > 0.005f) {
                        closeState = g.Save();
                        float closeCx = closeHitRect.X + closeHitRect.Width / 2f;
                        float closeCy = closeHitRect.Y + closeHitRect.Height / 2f;
                        float closeScale = 1f - 0.018f * closePressP;
                        g.TranslateTransform(closeCx, closeCy);
                        g.ScaleTransform(closeScale, closeScale);
                        g.TranslateTransform(-closeCx, -closeCy);
                    }
                    if (closeP > 0.001f) {
                        Color wash = palette.Interaction(false);
                        using (var closeBg = new SolidBrush(closeP >= 1f ? wash : SharedMotionDriver.LerpColor(Color.FromArgb(0, wash), wash, closeP))) {
                            g.FillEllipse(closeBg, closeHitRect);
                        }
                    }
                    Color closeInk = closeP <= 0.001f ? palette.Muted : closeP >= 1f ? palette.Foreground : SharedMotionDriver.LerpColor(palette.Muted, palette.Foreground, closeP);
                    using (var closePen = new Pen(closeInk, 1.4f * uiScale) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        float cx = closeHitRect.X + closeHitRect.Width / 2f;
                        float cy = closeHitRect.Y + closeHitRect.Height / 2f;
                        float r = S(4);
                        g.DrawLine(closePen, cx - r, cy - r, cx + r, cy + r);
                        g.DrawLine(closePen, cx + r, cy - r, cx - r, cy + r);
                    }
                } finally {
                    if (closeState != null) g.Restore(closeState);
                }

                float bodyMaxH = Math.Max(S(18), dividerY - bodyY - S(8));
                float bodyMaxW = Math.Max(S(120), ClientSize.Width - contentX - padX);
                Color bodyInk = VisualDesign.HighContrast
                    ? palette.Foreground
                    : ThemePalette.Blend(palette.Foreground, palette.Muted, dark ? 95 : 110);
                CompactRenderer.DrawWrappedLabel(g, request.Body ?? "", new RectangleF(contentX, bodyY, bodyMaxW, bodyMaxH), 12.5f * uiScale, bodyInk, StringTrimming.EllipsisWord);

                Color lineCol = VisualDesign.HighContrast
                    ? palette.Border
                    : Color.FromArgb(dark ? 22 : 14, palette.Foreground);
                using (var linePen = new Pen(lineCol, 1f)) {
                    g.DrawLine(linePen, padX, dividerY, ClientSize.Width - padX, dividerY);
                }

                for (int i = 0; i < buttonHits.Count; i++) {
                    var btn = buttonHits[i];
                    float hoverP = i < actionHoverT.Length ? Clamp01(actionHoverT[i].Value) : (hoveredAction == i ? 1f : 0f);
                    float pressP = pressedAction == i ? Clamp01(pressT.Value) : 0f;
                    Color bg;
                    Color fg;
                    if (btn.Primary) {
                        Color restBg, restFg, hotBg, hotFg;
                        PrimaryButtonColors(palette, accent, false, out restBg, out restFg);
                        PrimaryButtonColors(palette, accent, true, out hotBg, out hotFg);
                        bg = hoverP <= 0f ? restBg : hoverP >= 1f ? hotBg : SharedMotionDriver.LerpColor(restBg, hotBg, hoverP);
                        fg = hoverP <= 0f ? restFg : hoverP >= 1f ? hotFg : SharedMotionDriver.LerpColor(restFg, hotFg, hoverP);
                    } else {
                        Color restBg = VisualDesign.HighContrast ? palette.Card : Color.FromArgb(dark ? 14 : 7, palette.Foreground);
                        Color hotBg = VisualDesign.HighContrast ? palette.Selected : Color.FromArgb(dark ? 28 : 16, palette.Foreground);
                        bg = hoverP <= 0f ? restBg : hoverP >= 1f ? hotBg : SharedMotionDriver.LerpColor(restBg, hotBg, hoverP);
                        fg = palette.Foreground;
                    }
                    // Subtle press scale around the action button, matching the dialog buttons.
                    GraphicsState btnState = null;
                    try {
                        if (pressP > 0.005f) {
                            btnState = g.Save();
                            float btnCx = btn.Rect.X + btn.Rect.Width / 2f;
                            float btnCy = btn.Rect.Y + btn.Rect.Height / 2f;
                            float btnScale = 1f - 0.018f * pressP;
                            g.TranslateTransform(btnCx, btnCy);
                            g.ScaleTransform(btnScale, btnScale);
                            g.TranslateTransform(-btnCx, -btnCy);
                        }
                        RectangleF face = btn.Rect;
                        if (!VisualDesign.HighContrast && themeKey == ThemeTokens6.Retro && btn.Rect.Height >= S(12)) {
                            float lip = Math.Max(1.5f, 1.5f * uiScale);
                            face = new RectangleF(btn.Rect.X, btn.Rect.Y, btn.Rect.Width, btn.Rect.Height - lip);
                            var lipRect = new RectangleF(btn.Rect.X, btn.Rect.Y + lip, btn.Rect.Width, face.Height);
                            Color lipColor = btn.Primary
                                ? ThemePalette.Blend(bg, Color.Black, dark ? 110 : 78)
                                : (dark ? Color.FromArgb(16, 19, 22) : Color.FromArgb(168, 178, 177));
                            CompactRenderer.Fill(g, lipRect, lipColor, btnRadius);
                        }
                        CompactRenderer.Fill(g, face, bg, btnRadius);
                        if (!VisualDesign.HighContrast) {
                            if ((themeKey == ThemeTokens6.Leica || themeKey == ThemeTokens6.Mica || themeKey == ThemeTokens6.Retro) && face.Width > btnRadius * 2f + 2f) {
                                int hiAlpha = btn.Primary ? (dark ? 44 : 80) : (dark ? 28 : 185);
                                using (var hiPen = new Pen(Color.FromArgb(hiAlpha, Color.White), 1f)) {
                                    g.DrawLine(hiPen, face.X + btnRadius, face.Y + 1f, face.Right - btnRadius, face.Y + 1f);
                                }
                            }
                            if (themeKey == ThemeTokens6.Neumorphic) {
                                var btnClip = g.Save();
                                try {
                                    using (var p = VisualDesign.RoundRect(face.X, face.Y, face.Width, face.Height, btnRadius)) {
                                        g.SetClip(p, CombineMode.Intersect);
                                        Color hiEdge = btn.Primary ? Color.FromArgb(dark ? 48 : 85, Color.White) : Color.FromArgb(dark ? 40 : 195, Color.White);
                                        Color shEdge = btn.Primary ? Color.FromArgb(dark ? 90 : 58, Color.Black) : Color.FromArgb(dark ? 92 : 60, dark ? Color.Black : Color.FromArgb(148, 162, 182));
                                        using (var pHi = new Pen(hiEdge, 1f))
                                        using (var pSh = new Pen(shEdge, 1f)) {
                                            g.DrawLine(pHi, face.X + 1f, face.Y + 0.5f, face.Right - 2f, face.Y + 0.5f);
                                            g.DrawLine(pHi, face.X + 0.5f, face.Y + 1f, face.X + 0.5f, face.Bottom - 2f);
                                            g.DrawLine(pSh, face.X + 2f, face.Bottom - 0.5f, face.Right - 1f, face.Bottom - 0.5f);
                                            g.DrawLine(pSh, face.Right - 0.5f, face.Y + 2f, face.Right - 0.5f, face.Bottom - 1f);
                                        }
                                    }
                                } finally {
                                    g.Restore(btnClip);
                                }
                            } else if (!btn.Primary || themeKey == ThemeTokens6.Nothing || themeKey == ThemeTokens6.Leica || themeKey == ThemeTokens6.Retro) {
                                Color edge = btn.Primary
                                    ? ThemePalette.Blend(bg, themeKey == ThemeTokens6.Nothing ? palette.Foreground : Color.Black, dark ? 56 : 48)
                                    : (themeKey == ThemeTokens6.Nothing ? ToastBorderColor(palette, accent) : palette.Border);
                                using (var p = VisualDesign.RoundRect(face.X + 0.5f, face.Y + 0.5f, face.Width - 1f, face.Height - 1f, Math.Max(0f, btnRadius - 0.5f)))
                                using (var pen = new Pen(edge, 1f)) {
                                    g.DrawPath(pen, p);
                                }
                            }
                        } else if (!btn.Primary) {
                            using (var p = VisualDesign.RoundRect(face.X, face.Y, face.Width, face.Height, btnRadius))
                            using (var pen = new Pen(palette.Foreground, 1f)) {
                                g.DrawPath(pen, p);
                            }
                        }
                        CompactRenderer.DrawLabel(g, btn.Label, face, 12f * uiScale, false, fg, StringAlignment.Center, StringTrimming.None);
                    } finally {
                        if (btnState != null) g.Restore(btnState);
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
            bool hadInteraction = hoveredAction != -1 || pressedAction != -1;
            if (hoveredAction != -1) {
                hoveredAction = -1;
                Cursor = Cursors.Default;
            }
            pressedAction = -1;
            if (hadInteraction) SyncMotionTargets();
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
                SyncMotionTargets();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int hit = -1;
            if (closeHitRect.Contains(e.Location)) hit = 99;
            else {
                for (int i = 0; i < buttonHits.Count; i++) {
                    if (buttonHits[i].Rect.Contains(e.Location)) {
                        hit = i;
                        break;
                    }
                }
            }
            if (hit >= 0) {
                pressedAction = hit;
                hoveredAction = hit;
                SyncMotionTargets();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e) {
            base.OnMouseUp(e);
            if (pressedAction != -1) {
                pressedAction = -1;
                SyncMotionTargets();
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e) {
            if (pressedAction != -1) {
                pressedAction = -1;
                SyncMotionTargets();
            }
            base.OnMouseCaptureChanged(e);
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
                if (motionHandle != null) {
                    SharedMotionDriver.Unsubscribe(motionHandle);
                    motionHandle = null;
                }
            }
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing) {
            if (!disposed) {
                disposed = true;
                if (disposing) {
                    autoCloseTimer.Stop();
                    autoCloseTimer.Dispose();
                    if (motionHandle != null) {
                        SharedMotionDriver.Unsubscribe(motionHandle);
                        motionHandle = null;
                    }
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
