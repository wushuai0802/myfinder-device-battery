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
    }

    // Focus-safe (WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW) custom-drawn themed alert card.
    // Works identically in portable ZIP and installed modes without start-menu AUMID/COM registration.
    internal sealed class ThemedToastPopup : Form {
        const int WS_EX_TOPMOST = 0x00000008;
        const int WS_EX_TOOLWINDOW = 0x00000080;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;

#if MYFINDER_TESTS
        internal static bool SuppressLiveShow = true;
#else
        internal static bool SuppressLiveShow = false;
#endif

        readonly ThemedToastRequest request;
        readonly Action<ToastActionKind, ThemedToastRequest> onAction;
        readonly Timer autoCloseTimer;
        readonly List<ActionButtonHit> buttonHits = new List<ActionButtonHit>();
        RectangleF closeHitRect;
        int hoveredAction = -1;
        bool dark;
        float uiScale = 1f;
        bool mouseInside;
        bool actionTriggered;
        bool disposed;

        internal sealed class ActionButtonHit {
            internal ToastActionKind Kind;
            internal string Label;
            internal RectangleF Rect;
            internal bool Primary;
        }

        internal ThemedToastPopup(ThemedToastRequest req, bool darkTheme, float scale, Action<ToastActionKind, ThemedToastRequest> handler) {
            request = req ?? new ThemedToastRequest { Severity = BatteryAlertSeverity.Warning, Title = "外设电量提醒", Body = "" };
            dark = darkTheme;
            uiScale = Math.Max(1f, Math.Min(3f, scale));
            onAction = handler;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

            RebuildLayout();

            autoCloseTimer = new Timer { Interval = 8000 };
            autoCloseTimer.Tick += delegate {
                if (mouseInside) return;
                autoCloseTimer.Stop();
                TriggerAction(ToastActionKind.Dismiss);
            };
        }

        protected override bool ShowWithoutActivation {
            get { return true; }
        }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
                return cp;
            }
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

        internal void UpdateAppearance(bool darkTheme, float scale) {
            if (disposed || IsDisposed) return;
            dark = darkTheme;
            uiScale = Math.Max(1f, Math.Min(3f, scale));
            RebuildLayout();
            Invalidate();
        }

        internal void RebuildLayout() {
            if (disposed || IsDisposed) return;
            int width = S(348);
            int padX = S(16);
            int topY = S(14);
            int closeSize = S(24);
            closeHitRect = new RectangleF(width - S(12) - closeSize, S(10), closeSize, closeSize);

            float bodyHeight = S(22);
            if (!String.IsNullOrEmpty(request.Body)) {
                using (var bmp = new Bitmap(1, 1))
                using (var g = Graphics.FromImage(bmp))
                using (var font = new Font("Microsoft YaHei UI", 12.5f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel)) {
                    var measured = g.MeasureString(request.Body, font, new SizeF(width - padX * 2 - S(8), S(120)));
                    bodyHeight = Math.Max(S(20), (float)Math.Ceiling(measured.Height) + S(2));
                }
            }

            float actionsTop = topY + S(24) + S(4) + bodyHeight + S(12);
            int btnHeight = S(28);
            buttonHits.Clear();

            bool includeSnooze = request.Severity == BatteryAlertSeverity.Warning || request.Severity == BatteryAlertSeverity.Critical;
            var specs = new List<ActionButtonHit>();
            if (includeSnooze) {
                specs.Add(new ActionButtonHit { Kind = ToastActionKind.SnoozeOneHour, Label = "1 小时后提醒", Primary = false });
            }
            specs.Add(new ActionButtonHit { Kind = ToastActionKind.MuteToday, Label = "今日免打扰", Primary = false });
            specs.Add(new ActionButtonHit { Kind = ToastActionKind.ViewDetails, Label = "查看详情", Primary = true });

            using (var bmp = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(bmp))
            using (var btnFont = new Font("Microsoft YaHei UI", 11.5f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel)) {
                float x = padX;
                float gap = S(8);
                for (int i = 0; i < specs.Count; i++) {
                    var item = specs[i];
                    float textW = (float)Math.Ceiling(g.MeasureString(item.Label, btnFont).Width);
                    float w = Math.Max(S(74), textW + S(18));
                    item.Rect = new RectangleF(x, actionsTop, w, btnHeight);
                    buttonHits.Add(item);
                    x += w + gap;
                }
                if (x + padX - gap > width) {
                    width = (int)Math.Ceiling(x + padX - gap);
                    closeHitRect = new RectangleF(width - S(12) - closeSize, S(10), closeSize, closeSize);
                }
            }

            int totalHeight = (int)Math.Ceiling(actionsTop + btnHeight + S(14));
            ClientSize = new Size(width, totalHeight);
            ApplyRoundedRegion();
        }

        void ApplyRoundedRegion() {
            if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
            using (var path = VisualDesign.RoundRect(0, 0, ClientSize.Width, ClientSize.Height, S(10))) {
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
                float dpiScale = NativeDisplay.ScaleAt(screen.WorkingArea.Location);
                if (Math.Abs(dpiScale - uiScale) > 0.02f) {
                    uiScale = Math.Max(1f, Math.Min(3f, dpiScale));
                    RebuildLayout();
                }
                PositionInWorkArea(screen.WorkingArea);
            }
            if (!SuppressLiveShow) {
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
            autoCloseTimer.Stop();
            var cb = onAction;
            if (!IsDisposed) Close();
            if (cb != null) cb(kind, request);
        }

        Color SeverityColor(ThemePalette palette) {
            if (VisualDesign.HighContrast) return palette.Accent;
            if (request.Severity == BatteryAlertSeverity.Critical) return ThemePalette.LevelColor(10, dark);
            if (request.Severity == BatteryAlertSeverity.Warning) return ThemePalette.LevelColor(20, dark);
            if (request.Severity == BatteryAlertSeverity.FullCharge) return ThemePalette.LevelColor(90, dark);
            return palette.Accent;
        }

        protected override void OnPaint(PaintEventArgs e) {
            if (disposed || IsDisposed || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            var palette = ThemePalette.Current(dark);
            Color accent = SeverityColor(palette);

            var bounds = new RectangleF(0.5f, 0.5f, ClientSize.Width - 1f, ClientSize.Height - 1f);
            CompactRenderer.Fill(g, bounds, palette.Card, S(10));
            using (var borderPath = VisualDesign.RoundRect(bounds.X, bounds.Y, bounds.Width, bounds.Height, S(10)))
            using (var borderPen = new Pen(VisualDesign.HighContrast ? palette.Foreground : palette.Border, 1f)) {
                g.DrawPath(borderPen, borderPath);
            }

            // Left semantic accent pill
            var barRect = new RectangleF(S(6), S(14), S(3), Math.Max(S(24), ClientSize.Height - S(28)));
            CompactRenderer.Fill(g, barRect, accent, S(2));

            int padX = S(16);
            float titleW = Math.Max(S(80), closeHitRect.Left - padX - S(6));
            using (var titleFont = new Font("Microsoft YaHei UI", 13.5f * uiScale, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var titleBrush = new SolidBrush(palette.Foreground))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                g.DrawString(request.Title ?? "外设电量提醒", titleFont, titleBrush, new RectangleF(padX, S(13), titleW, S(22)), sf);
            }

            // Close button
            bool closeHot = hoveredAction == 99;
            if (closeHot) {
                CompactRenderer.Fill(g, closeHitRect, palette.Interaction(false), S(6));
            }
            using (var closePen = new Pen(closeHot ? palette.Foreground : palette.Muted, 1.5f * uiScale) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                float cx = closeHitRect.X + closeHitRect.Width / 2f;
                float cy = closeHitRect.Y + closeHitRect.Height / 2f;
                float r = S(4);
                g.DrawLine(closePen, cx - r, cy - r, cx + r, cy + r);
                g.DrawLine(closePen, cx + r, cy - r, cx - r, cy + r);
            }

            float bodyTop = S(39);
            float bodyMaxH = (buttonHits.Count > 0 ? buttonHits[0].Rect.Top : ClientSize.Height) - bodyTop - S(8);
            using (var bodyFont = new Font("Microsoft YaHei UI", 12.5f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var bodyBrush = new SolidBrush(palette.Muted))
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter }) {
                g.DrawString(request.Body ?? "", bodyFont, bodyBrush, new RectangleF(padX, bodyTop, ClientSize.Width - padX * 2, Math.Max(S(18), bodyMaxH)), sf);
            }

            using (var btnFont = new Font("Microsoft YaHei UI", 11.5f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap }) {
                for (int i = 0; i < buttonHits.Count; i++) {
                    var btn = buttonHits[i];
                    bool hot = hoveredAction == i;
                    Color bg = btn.Primary
                        ? (hot ? ControlPaint.Light(palette.Accent, 0.08f) : palette.Accent)
                        : (hot ? palette.Interaction(false) : palette.Card);
                    Color fg = btn.Primary
                        ? (VisualDesign.HighContrast ? palette.SelectedForeground : Color.White)
                        : palette.Foreground;
                    CompactRenderer.Fill(g, btn.Rect, bg, S(6));
                    if (!btn.Primary) {
                        using (var p = VisualDesign.RoundRect(btn.Rect.X, btn.Rect.Y, btn.Rect.Width, btn.Rect.Height, S(6)))
                        using (var pen = new Pen(palette.Border, 1f)) {
                            g.DrawPath(pen, p);
                        }
                    }
                    using (var b = new SolidBrush(fg)) {
                        g.DrawString(btn.Label, btnFont, b, btn.Rect, sf);
                    }
                }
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

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
        }
    }
}
