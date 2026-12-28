using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MyFinderSkinWidget {
    // Event-driven fullscreen detection: WinEvent hooks only, no polling timer.
    internal sealed class FullscreenWatcher : IDisposable {
        delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        const uint EventForeground = 0x0003;
        const uint EventLocationChange = 0x800B;
        const uint SkipOwnProcess = 0x0002;
        const int GwlStyle = -16;
        const int WsCaption = 0x00C00000;
        const int EdgeTolerance = 4;
        const int D3dFullscreen = 3;

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsZoomed(IntPtr hwnd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetWindowLong32(IntPtr hwnd, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetClassName(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("shell32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int SHQueryUserNotificationState(out int state);

        readonly WinEventProc callback;
        IntPtr foregroundHook;
        IntPtr locationHook;
        IntPtr tracked;

        internal event Action Changed;
        internal Rectangle FullscreenBounds { get; private set; }
        internal bool Running { get { return foregroundHook != IntPtr.Zero; } }

        internal FullscreenWatcher() {
            callback = OnWinEvent;
        }

        internal void Start() {
            if (Running) return;
            foregroundHook = SetWinEventHook(EventForeground, EventForeground, IntPtr.Zero, callback, 0, 0, SkipOwnProcess);
            Track(GetForegroundWindow());
            Evaluate();
        }

        internal void Stop() {
            if (locationHook != IntPtr.Zero) UnhookWinEvent(locationHook);
            if (foregroundHook != IntPtr.Zero) UnhookWinEvent(foregroundHook);
            locationHook = IntPtr.Zero;
            foregroundHook = IntPtr.Zero;
            tracked = IntPtr.Zero;
            FullscreenBounds = Rectangle.Empty;
        }

        // Follows only the foreground window's own thread, so F11 / Alt+Enter toggles are seen without global traffic.
        void Track(IntPtr hwnd) {
            if (locationHook != IntPtr.Zero) UnhookWinEvent(locationHook);
            locationHook = IntPtr.Zero;
            tracked = hwnd;
            if (hwnd == IntPtr.Zero) return;
            uint pid;
            uint tid = GetWindowThreadProcessId(hwnd, out pid);
            if (tid != 0) locationHook = SetWinEventHook(EventLocationChange, EventLocationChange, IntPtr.Zero, callback, pid, tid, SkipOwnProcess);
        }

        void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time) {
            if (!Running) return;
            if (eventType == EventForeground) Track(hwnd);
            else if (hwnd != tracked || idObject != 0) return;
            Evaluate();
        }

        void Evaluate() {
            Rectangle next = Rectangle.Empty;
            IntPtr hwnd = tracked;
            RECT rc;
            if (hwnd != IntPtr.Zero && hwnd != GetShellWindow() && GetWindowRect(hwnd, out rc)) {
                Rectangle window = Rectangle.FromLTRB(rc.Left, rc.Top, rc.Right, rc.Bottom);
                Rectangle monitor = Screen.FromRectangle(window).Bounds;
                var cls = new StringBuilder(64);
                GetClassName(hwnd, cls, cls.Capacity);
                string name = cls.ToString();
                bool shell = name == "Progman" || name == "WorkerW" || name == "Shell_TrayWnd";
                bool maximized = IsZoomed(hwnd) && (GetWindowLong32(hwnd, GwlStyle) & WsCaption) == WsCaption;
                int state;
                bool d3d = SHQueryUserNotificationState(out state) == 0 && state == D3dFullscreen;
                if (IsFullscreen(window, monitor, shell || !IsWindowVisible(hwnd) || IsIconic(hwnd), maximized, d3d)) next = monitor;
            }
            Apply(next);
        }

        internal static bool IsFullscreen(Rectangle window, Rectangle monitor, bool ignored, bool ordinaryMaximized, bool d3dFullscreen) {
            if (ignored) return false;
            if (d3dFullscreen) return true;
            if (ordinaryMaximized || monitor.IsEmpty) return false;
            return window.Left <= monitor.Left + EdgeTolerance && window.Top <= monitor.Top + EdgeTolerance
                && window.Right >= monitor.Right - EdgeTolerance && window.Bottom >= monitor.Bottom - EdgeTolerance;
        }

        internal void Apply(Rectangle next) {
            if (next == FullscreenBounds) return;
            FullscreenBounds = next;
            var handler = Changed;
            if (handler != null) handler();
        }

        public void Dispose() {
            Stop();
        }
    }

    internal abstract class CompanionWindow : Form {
        const int GwlExStyle = -20;
        const int WsExTransparent = 0x20;
        const int WmTimeChange = 0x001E;
        const int WmMouseActivate = 0x0021;
        const int WmDisplayChange = 0x007E;
        const int WmPowerBroadcast = 0x0218;
        const int WmDpiChanged = 0x02E0;

        [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetWindowLong32(IntPtr hWnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int SetWindowLong32(IntPtr hWnd, int index, int value);

        readonly DibLayeredSurface surface = new DibLayeredSurface();
        // The unchanging part of the current look; released with the window or when the widget is switched off.
        protected readonly ChassisCache Chassis = new ChassisCache();
        internal int ChassisBuilds { get { return Chassis.BuildCount; } }
        readonly System.Windows.Forms.Timer trialTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly ContextMenuStrip menu;
        bool allowClose;
        bool disposed;
        bool dragging;
        bool pressing;
        bool locked;
        byte masterAlpha = 255;
        Point pressCursor;
        Point pressLocation;
        Point dragLocation;

        internal readonly CompanionSettings Config;
        internal CompanionViewState State = new CompanionViewState();
        internal CompanionEntitlement Entitlement;
        internal Rectangle PhysicalBounds { get; private set; }
        internal float DpiScale { get; private set; }
        internal bool Frozen { get; private set; }
        internal int RenderCount { get; private set; }
        internal Func<PluginAppearance> AppearanceSource;
        // Stands in for the window manager's answer in tests (null in production).
        internal Func<bool> CommitResultForTest;
        internal PluginAppearance Look { get; private set; }
        readonly CommitRetry commitRetry;
        internal Func<DateTime> UtcNow = delegate { return DateTime.UtcNow; };
        internal event Action ConfigChanged;

        protected CompanionWindow(ContextMenuStrip sharedMenu, CompanionSettings config) {
            menu = sharedMenu;
            Config = config;
            Look = new PluginAppearance(true, false);
            commitRetry = new CommitRetry(RenderNow);
            DpiScale = 1f;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            Name = "MyFinderCompanion_" + config.Id;
            Text = CompanionIds.Label(config.Id);
            trialTimer.Tick += delegate { RefreshView(); };
        }

        internal abstract Size Measure(int variantRank);
        protected abstract void PaintContent(Graphics g, SizeF size);
        // The layout family actually drawn. Usually the entitled variant; forms whose v2.3 shell carries the
        // richer layout for every paid tier (P4 clock, P6 console) widen it while that shell is available.
        internal virtual int LayoutRank { get { return Entitlement.VariantRank; } }
        // Clicks stay enabled under click-through for forms whose whole purpose is to be clicked.
        protected virtual bool AlwaysInteractive { get { return false; } }
        protected virtual bool BeginPress(PointF logical) { return false; }
        protected virtual void MovePress(PointF logical) { }
        protected virtual void EndPress(PointF logical, bool cancelled) { }
        protected virtual void ClickAt(PointF logical) { }
        protected virtual void SyncOwnTimers(bool active) { }
        internal virtual int ActiveTimerCount { get { return (trialTimer.Enabled ? 1 : 0) + (commitRetry.Pending ? 1 : 0); } }

        internal bool Active { get { return !disposed && !IsDisposed && Visible && !Frozen; } }
        internal void AllowClose() { allowClose = true; }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000; // LAYERED | TOOLWINDOW | NOACTIVATE
                if (TopMost) cp.ExStyle |= 0x00000008;
                if (locked && !AlwaysInteractive) cp.ExStyle |= WsExTransparent;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);
            SyncClickThrough();
        }

        protected override void OnVisibleChanged(EventArgs e) {
            base.OnVisibleChanged(e);
            RefreshView();
        }

        protected override void OnFormClosing(FormClosingEventArgs e) {
            if (!allowClose && e.CloseReason == CloseReason.UserClosing) {
                e.Cancel = true;
                return;
            }
            base.OnFormClosing(e);
        }

        void SyncClickThrough() {
            if (!IsHandleCreated) return;
            int style = GetWindowLong32(Handle, GwlExStyle);
            int next = locked && !AlwaysInteractive ? style | WsExTransparent : style & ~WsExTransparent;
            if (next != style) SetWindowLong32(Handle, GwlExStyle, next);
        }

        internal void ApplyOptions(bool clickThrough, bool topMost, int opacityPercent) {
            locked = clickThrough;
            if (TopMost != topMost) TopMost = topMost;
            masterAlpha = (byte)Math.Round(Math.Max(25, Math.Min(100, opacityPercent)) * 2.55);
            SyncClickThrough();
            RefreshView();
        }

        internal void UpdateState(CompanionViewState state) {
            State = state ?? new CompanionViewState();
            OnStateUpdated();
            RefreshView();
        }

        protected virtual void OnStateUpdated() { }
        protected virtual void OnEntitlementOrStateRefreshed() { }

        protected void CancelActivePress() {
            bool wasPressing = pressing;
            pressing = false;
            dragging = false;
            if (Capture) Capture = false;
            if (wasPressing) EndPress(PointF.Empty, true);
        }

        internal void SetFrozen(bool frozen) {
            if (Frozen == frozen) return;
            Frozen = frozen;
            RefreshView();
        }

        // Re-evaluates the ticket on every pass, so an expired trial or lost connection downgrades immediately.
        internal void RefreshView() {
            if (disposed || IsDisposed) return;
            Entitlement = CompanionEntitlement.Resolve(Config.Id, State.Snapshot, State.Connection, UtcNow());
            Look = ResolveLook();
            OnEntitlementOrStateRefreshed();
            bool active = Active;
            SetTimer(trialTimer, active && Entitlement.IsTrial);
            SyncOwnTimers(active);
            if (active) RenderNow();
        }

        PluginAppearance ResolveLook() {
            var source = AppearanceSource;
            return source != null ? source() : PluginThemeResolver.Resolve(null, State.Snapshot, State.Connection);
        }

        // Windows sends these messages for many unrelated settings, so only an actual change of look costs a repaint.
        internal void SyncAppearance() {
            if (disposed || IsDisposed || ResolveLook().SameAs(Look)) return;
            RefreshView();
        }

        protected static void SetTimer(System.Windows.Forms.Timer timer, bool run) {
            if (run && !timer.Enabled) timer.Start();
            else if (!run && timer.Enabled) timer.Stop();
        }

        protected void NotifyConfigChanged() {
            var handler = ConfigChanged;
            if (handler != null) handler();
        }

        internal Bitmap RenderPreview(float scale) {
            return DibLayeredSurface.RenderToBitmap(Measure(LayoutRank), scale, PaintAll);
        }

        void PaintAll(Graphics g, SizeF size) {
            PaintContent(g, size);
            if (Entitlement.IsTrial) CompanionPaint.TrialWatermark(g, size, Entitlement.TrialBadge, Look);
        }

        protected void RenderNow() {
            if (!Active || !IsHandleCreated) return;
            Size logical = Measure(LayoutRank);
            Screen screen = ResolveScreen();
            Rectangle area = screen.WorkingArea;
            DpiScale = NativeDpi.ScaleAt(dragging ? dragLocation : new Point(area.Left + area.Width / 2, area.Top + area.Height / 2));
            Size physical = DibLayeredSurface.ComputePhysicalSize(logical, DpiScale);
            Point pos = dragLocation;
            if (!dragging) {
                pos = LayeredSkinWindow.ClampToWorkArea(new Point(
                    area.Left + (int)Math.Round(Math.Max(0, area.Width - physical.Width) * Config.AnchorXRatio),
                    area.Top + (int)Math.Round(Math.Max(0, area.Height - physical.Height) * Config.AnchorYRatio)), physical, area);
            }
            bool committed = false;
            try {
                committed = surface.Commit(Handle, pos, logical, DpiScale, masterAlpha, PaintAll);
                if (CommitResultForTest != null) committed = committed && CommitResultForTest();
            } catch (Exception ex) {
                SkinPluginContext.LogPluginError("companion_render_" + Config.Id, ex);
            }
            // A refused frame leaves the previous one on screen, so its bounds stay the ones that count.
            if (committed) {
                PhysicalBounds = new Rectangle(pos, physical);
                RenderCount++;
            }
            commitRetry.Report(committed);
        }

        Screen ResolveScreen() {
            var screens = Screen.AllScreens;
            for (int i = 0; i < screens.Length; i++) {
                if (String.Equals(screens[i].DeviceName, Config.MonitorDeviceName, StringComparison.OrdinalIgnoreCase)) return screens[i];
            }
            return Screen.PrimaryScreen ?? screens[0];
        }

        internal Rectangle MonitorBounds { get { return ResolveScreen().Bounds; } }

        PointF ToLogical(Point client) {
            return new PointF(client.X / DpiScale, client.Y / DpiScale);
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right && menu != null) {
                PluginContextMenu.ShowFromNoActivate(menu, Cursor.Position, State.Snapshot != null ? State.Snapshot.SafeTopInsetPx : 0);
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            pressing = BeginPress(ToLogical(e.Location));
            pressCursor = Cursor.Position;
            pressLocation = PhysicalBounds.Location;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            base.OnMouseMove(e);
            if (!Capture || e.Button != MouseButtons.Left) return;
            if (pressing) {
                MovePress(ToLogical(e.Location));
                return;
            }
            if (locked) return;
            Point now = Cursor.Position;
            int dx = now.X - pressCursor.X, dy = now.Y - pressCursor.Y;
            if (!dragging && Math.Abs(dx) <= 3 && Math.Abs(dy) <= 3) return;
            dragging = true;
            dragLocation = new Point(pressLocation.X + dx, pressLocation.Y + dy);
            RenderNow();
        }

        protected override void OnMouseUp(MouseEventArgs e) {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            bool wasPressing = pressing, wasDragging = dragging;
            pressing = false;
            dragging = false;
            Capture = false;
            if (wasPressing) {
                EndPress(ToLogical(e.Location), false);
            } else if (wasDragging) {
                Screen screen = Screen.FromPoint(Cursor.Position);
                Rectangle area = screen.WorkingArea;
                Point pos = LayeredSkinWindow.ClampToWorkArea(dragLocation, PhysicalBounds.Size, area);
                Config.AnchorXRatio = Math.Min(1.0, (pos.X - area.Left) / (double)Math.Max(1, area.Width - PhysicalBounds.Width));
                Config.AnchorYRatio = Math.Min(1.0, (pos.Y - area.Top) / (double)Math.Max(1, area.Height - PhysicalBounds.Height));
                Config.MonitorDeviceName = screen.DeviceName ?? "";
                NotifyConfigChanged();
            } else {
                ClickAt(ToLogical(e.Location));
            }
            RefreshView();
        }

        protected override void OnMouseCaptureChanged(EventArgs e) {
            base.OnMouseCaptureChanged(e);
            if (Capture || (!pressing && !dragging)) return;
            if (pressing) EndPress(PointF.Empty, true);
            pressing = false;
            dragging = false;
            RefreshView();
        }

        protected override void WndProc(ref Message m) {
            if (m.Msg == WmMouseActivate) {
                m.Result = new IntPtr(3); // MA_NOACTIVATE
                return;
            }
            if (m.Msg == WmDpiChanged) {
                m.Result = IntPtr.Zero;
                if (!dragging) RefreshView();
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == WmDisplayChange || m.Msg == WmTimeChange || m.Msg == WmPowerBroadcast) RefreshView();
            else if (PluginThemeResolver.IsAppearanceMessage(m.Msg)) SyncAppearance();
        }

        protected override void Dispose(bool disposing) {
            if (disposed) return;
            disposed = true;
            if (disposing) {
                trialTimer.Dispose();
                commitRetry.Dispose();
                Chassis.Dispose();
                surface.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class FlipClockWindow : CompanionWindow {
        internal const int FlipMilliseconds = 220;
        // One-shot wake at the next minute boundary; the only timer a visible, idle clock owns.
        readonly System.Windows.Forms.Timer minuteTimer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer flipTimer = new System.Windows.Forms.Timer { Interval = 16 };
        readonly Stopwatch flipClock = new Stopwatch();
        string shownTime;
        string previousTime;

        internal FlipClockWindow(ContextMenuStrip menu, CompanionSettings config) : base(menu, config) {
            minuteTimer.Tick += delegate {
                minuteTimer.Stop();
                RefreshView();
            };
            flipTimer.Tick += delegate {
                if (flipClock.ElapsedMilliseconds >= FlipMilliseconds) StopFlip();
                RenderNow();
            };
        }

        internal bool IsFlipping { get { return flipTimer.Enabled; } }
        internal bool IsMinuteWakeArmed { get { return minuteTimer.Enabled; } }
        internal override int ActiveTimerCount { get { return base.ActiveTimerCount + (minuteTimer.Enabled ? 1 : 0) + (flipTimer.Enabled ? 1 : 0); } }
        internal override Size Measure(int variantRank) { return FlipClockRenderer.Measure(variantRank); }
        // The v2.3 P4 chassis (leica / walnut / obsidian) for the verified tier, or null for the vector clock.
        internal ShellSpec Shell { get { return shell; } }
        internal override int LayoutRank { get { return shell != null ? 2 : Entitlement.VariantRank; } }
        ShellSpec shell;

        protected override void OnEntitlementOrStateRefreshed() {
            shell = ShellCatalog.Available(ShellCatalog.ClockFor(Entitlement.TierRank));
        }

        internal static int MillisecondsToNextMinute(DateTime now) {
            return Math.Max(1, 60000 - now.Second * 1000 - now.Millisecond + 15);
        }

        void StopFlip() {
            flipTimer.Stop();
            flipClock.Reset();
            previousTime = null;
        }

        protected override void SyncOwnTimers(bool active) {
            if (!active) {
                minuteTimer.Stop();
                StopFlip();
                shownTime = null;
                return;
            }
            DateTime local = UtcNow().ToLocalTime();
            string now = FlipClockRenderer.TimeText(local);
            if (shownTime != null && shownTime != now && LayoutRank >= 2 && State.MicroAnimations) {
                previousTime = shownTime;
                flipClock.Restart();
                flipTimer.Start();
            }
            if (LayoutRank < 2 && flipTimer.Enabled) StopFlip();
            shownTime = now;
            minuteTimer.Stop();
            minuteTimer.Interval = MillisecondsToNextMinute(local);
            minuteTimer.Start();
        }

        protected override void PaintContent(Graphics g, SizeF size) {
            float progress = flipTimer.Enabled ? SkinAnimationMath.EaseInOutSine(SkinAnimationMath.Clamp01(flipClock.ElapsedMilliseconds / (float)FlipMilliseconds)) : 1f;
            FlipClockRenderer.Paint(g, size, State, LayoutRank, UtcNow().ToLocalTime(), previousTime, progress, Look, Chassis, shell, Entitlement.TierRank);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                minuteTimer.Dispose();
                flipTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class FigurineWindow : CompanionWindow {
        readonly PedestalCache cache = new PedestalCache();
        Bitmap deviceImage;
        string imageSignature = "";

        internal FigurineWindow(ContextMenuStrip menu, CompanionSettings config) : base(menu, config) { }

        internal int CompositeBuilds { get { return cache.BuildCount; } }
        internal string ImageSignature { get { return imageSignature; } }
        internal override Size Measure(int variantRank) { return PedestalRenderer.LogicalSize; }
        // The v2.3 P5 card frame (titanium / walnut / obsidian) for the verified tier, or null for the vector vitrine.
        internal ShellSpec Shell { get { return shell; } }
        ShellSpec shell;

        protected override void OnEntitlementOrStateRefreshed() {
            shell = ShellCatalog.Available(ShellCatalog.PedestalFor(Entitlement.TierRank));
        }

        // Takes ownership of the bitmap; null falls back to the embedded studio render.
        internal void SetDeviceImage(Bitmap image, string signature) {
            if (deviceImage != null && !ReferenceEquals(deviceImage, image)) deviceImage.Dispose();
            deviceImage = image;
            imageSignature = image == null ? "" : signature ?? "";
            RefreshView();
        }

        protected override void PaintContent(Graphics g, SizeF size) {
            float scale;
            using (var m = g.Transform) scale = m.Elements[0];
            var dev = State.Connected ? State.Primary : null;
            Bitmap art = cache.Get(PedestalRenderer.LogicalSize, scale, Entitlement.VariantRank, dev == null ? null : dev.Kind, deviceImage, imageSignature, PedestalRenderer.RimLevel(State.Audio), Look, shell, Entitlement.TierRank);
            PedestalRenderer.Paint(g, art, dev, Entitlement.VariantRank, Look, shell);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                cache.Dispose();
                if (deviceImage != null) deviceImage.Dispose();
                deviceImage = null;
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class AcousticConsoleWindow : CompanionWindow {
        ConsoleRegion pressed;
        int? previewVolume;
        long previewRevision;
        int wheelRemainder;
        bool audioDenied;
        ConsoleLayout layout = ConsoleLayout.For(0, null);

        internal event Action<string, int?> ActionRequested;

        internal AcousticConsoleWindow(ContextMenuStrip menu, CompanionSettings config) : base(menu, config) { }

        protected override bool AlwaysInteractive { get { return true; } }
        internal int? PreviewVolume { get { return previewVolume; } }
        internal bool ShowsAudioDenied { get { return audioDenied && State.Connected; } }
        // Geometry shared by painting and hit-testing: the free console, the vector desk or the v2.3 P6 five-cavity shell.
        internal ConsoleLayout DeskLayout { get { return layout; } }
        internal override int LayoutRank { get { return layout.VariantRank; } }
        // The round key always shows the active output; it is clickable at every tier when the host can switch between two present outputs.
        internal bool OutputSwitchOffered { get { return State.Connected && ConsoleRenderer.OutputSwitchOffered(State.Snapshot); } }
        internal bool OutputSwitchEnabled { get { return OutputSwitchOffered && ConsoleRenderer.OutputSwitchEnabled(State.Snapshot); } }

        // Whether the main app withholds the audio-control grant; the panel then says why clicks have no effect.
        internal void SetAudioDenied(bool denied) {
            if (audioDenied == denied) return;
            audioDenied = denied;
            RefreshView();
        }
        internal override Size Measure(int variantRank) { return ConsoleRenderer.Measure(variantRank); }

        ConsoleRegion HitAt(PointF logical) { return ConsoleRenderer.HitTest(logical, layout, OutputSwitchOffered); }

        protected override bool BeginPress(PointF logical) {
            if (!State.Connected || State.Audio == null) return false;
            ConsoleRegion hit = HitAt(logical);
            if (hit == ConsoleRegion.None) return false;
            if (hit == ConsoleRegion.OutputMute && !State.Audio.Available) return false;
            if (hit == ConsoleRegion.MicMute && !State.Audio.MicAvailable) return false;
            if (hit == ConsoleRegion.OutputSwitch && !OutputSwitchEnabled) return false;
            if (hit == ConsoleRegion.Fader) {
                int initialVol;
                if (!State.Audio.Available || !State.Audio.VolumePercent.HasValue
                    || !ConsoleRenderer.TryVolumeAt(logical.X, layout, out initialVol)) {
                    return false;
                }
                pressed = ConsoleRegion.Fader;
                previewVolume = initialVol;
                RenderNow();
                return true;
            }
            pressed = hit;
            RenderNow();
            return true;
        }

        protected override void MovePress(PointF logical) {
            if (pressed != ConsoleRegion.Fader) return;
            int next;
            if (!State.Connected || State.Audio == null || !State.Audio.Available
                || !ConsoleRenderer.TryVolumeAt(logical.X, layout, out next)) {
                CancelActivePress();
                return;
            }
            if (previewVolume == next) return;
            previewVolume = next;
            RenderNow();
        }

        protected override void EndPress(PointF logical, bool cancelled) {
            ConsoleRegion region = pressed;
            pressed = ConsoleRegion.None;
            if (region == ConsoleRegion.Fader) {
                if (cancelled || !State.Connected || State.Audio == null || !State.Audio.Available) {
                    previewVolume = null;
                    return;
                }
                int releaseVol;
                // A fast drag can release past the last move message, so the release position decides;
                // if the fader rect vanished on downgrade, cancel cleanly instead of submitting 0%.
                if (!ConsoleRenderer.TryVolumeAt(logical.X, layout, out releaseVol)) {
                    previewVolume = null;
                    return;
                }
                previewVolume = releaseVol;
                if (previewVolume == State.Audio.VolumePercent) { previewVolume = null; return; }
                previewRevision = State.Audio.Revision;
                Raise("set_volume", previewVolume);
            } else if (!cancelled && State.Connected && State.Audio != null && region != ConsoleRegion.None
                && HitAt(logical) == region) {
                if (region == ConsoleRegion.MicMute && !State.Audio.MicAvailable) return;
                if (region == ConsoleRegion.OutputMute && !State.Audio.Available) return;
                if (region == ConsoleRegion.OutputSwitch) {
                    if (OutputSwitchEnabled) Raise("output_toggle", null);
                    return;
                }
                Raise(region == ConsoleRegion.MicMute ? "mic_mute_toggle" : "mute_toggle", null);
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e) {
            base.OnMouseWheel(e);
            WheelBy(e.Delta);
        }

        // Accumulate fractional notches per window and send at most one action per event.
        internal bool WheelBy(int wheelDelta) {
            if (wheelDelta == 0 || pressed != ConsoleRegion.None || !State.Connected || State.Audio == null
                || !State.Audio.Available || !State.Audio.VolumePercent.HasValue) {
                return false;
            }
            int current = previewVolume ?? State.Audio.VolumePercent.Value;
            int next = ConsoleRenderer.StepVolumeByWheel(current, wheelDelta, ref wheelRemainder);
            if (next == current) return false;
            previewVolume = next;
            previewRevision = State.Audio.Revision;
            RenderNow();
            Raise("set_volume", next);
            return true;
        }

        void Raise(string action, int? volume) {
            var handler = ActionRequested;
            if (handler != null) handler(action, volume);
        }

        // Drops the optimistic fader position once the host reports a result, or when the request was refused.
        internal void OnActionFinished(bool accepted) {
            if (accepted) return;
            previewVolume = null;
            RefreshView();
        }

        protected override void OnEntitlementOrStateRefreshed() {
            layout = ConsoleLayout.For(Entitlement.VariantRank, ShellCatalog.Available(ShellCatalog.ConsoleFor(Entitlement.TierRank)));
            bool faderAvailable = State.Connected && State.Audio != null && State.Audio.Available
                && State.Audio.VolumePercent.HasValue
                && !layout.Bounds(ConsoleRegion.Fader).IsEmpty;
            if (!State.Connected || State.Audio == null || !State.Audio.Available || !State.Audio.VolumePercent.HasValue) wheelRemainder = 0;
            if (pressed != ConsoleRegion.None) {
                bool invalidPress = !State.Connected || State.Audio == null
                    || (pressed == ConsoleRegion.Fader && !faderAvailable)
                    || (pressed == ConsoleRegion.OutputMute && !State.Audio.Available)
                    || (pressed == ConsoleRegion.MicMute && !State.Audio.MicAvailable)
                    || (pressed == ConsoleRegion.OutputSwitch && !OutputSwitchEnabled);
                if (invalidPress) {
                    CancelActivePress();
                    return;
                }
            }
            if (pressed == ConsoleRegion.Fader) return;
            if (!State.Connected || State.Audio == null || State.Audio.Revision != previewRevision || State.Audio.VolumePercent == previewVolume) previewVolume = null;
        }

        protected override void OnStateUpdated() {
            if (!State.Connected || State.Audio == null) {
                if (pressed != ConsoleRegion.None) CancelActivePress();
                previewVolume = null;
            }
        }

        protected override void PaintContent(Graphics g, SizeF size) {
            ConsoleRenderer.Paint(g, size, State, layout, previewVolume, pressed, ShowsAudioDenied, OutputSwitchOffered, OutputSwitchEnabled, Look, Chassis);
        }
    }

    internal sealed class PixelCompanionWindow : CompanionWindow {
        internal const int AnimationFrameMs = 120;
        // Two passes over a 4-frame sheet row, then back to the static rest frame.
        internal const int AnimationTicks = 8;
        readonly System.Windows.Forms.Timer animTimer = new System.Windows.Forms.Timer { Interval = AnimationFrameMs };
        int animTick;
        bool reacting;
        bool moodReactionPending;
        PixelMood? lastMood;

        internal PixelCompanionWindow(ContextMenuStrip menu, CompanionSettings config) : base(menu, config) {
            animTimer.Tick += delegate { StepAnimation(); };
        }

        internal bool IsAnimating { get { return animTimer.Enabled; } }
        internal int AnimationFrame { get { return animTick <= 0 ? 0 : animTick % PixelCompanionRenderer.SheetFrames; } }
        internal override int ActiveTimerCount { get { return base.ActiveTimerCount + (animTimer.Enabled ? 1 : 0); } }
        internal override Size Measure(int variantRank) { return PixelCompanionRenderer.LogicalSize; }

        // 0 slime, 1 panda, 2 crab are free; 3 dino needs supporter, 4 felikit coffee, 5 drakling founder.
        internal static bool IsUnlocked(int character, int tierRank) {
            if (character < 0 || character > CompanionSettings.MaxCharacterIndex) return false;
            return character <= 2 || tierRank >= character - 2;
        }

        // A saved character the current tier no longer covers shows the slime until the tier returns.
        internal int EffectiveCharacter { get { return IsUnlocked(Config.Character, Entitlement.TierRank) ? Config.Character : 0; } }

        protected override void ClickAt(PointF logical) {
            ToggleCharacter();
            StartAnimation(true);
        }

        protected override void OnMouseEnter(EventArgs e) {
            base.OnMouseEnter(e);
            if (StartAnimation(true)) RenderNow();
        }

        // Steps forward through the unlocked part of the six-character roster.
        internal void ToggleCharacter() {
            int count = CompanionSettings.MaxCharacterIndex + 1;
            int current = EffectiveCharacter, next = current;
            for (int step = 1; step <= count; step++) {
                int candidate = (current + step) % count;
                if (IsUnlocked(candidate, Entitlement.TierRank)) {
                    next = candidate;
                    break;
                }
            }
            if (next == Config.Character) return;
            Config.Character = next;
            NotifyConfigChanged();
            RefreshView();
        }

        // Event-driven only (hover, click, mood change); never while reduced motion is requested or no sheet exists.
        bool StartAnimation(bool reaction) {
            if (!Active || !State.MicroAnimations || PixelCompanionRenderer.Sheet(EffectiveCharacter) == null) return false;
            reacting = reaction;
            animTick = 1;
            if (!animTimer.Enabled) animTimer.Start();
            return true;
        }

        void StepAnimation() {
            if (!Active) {
                StopAnimation();
                return;
            }
            animTick++;
            if (animTick > AnimationTicks) {
                StopAnimation();
                RenderNow();
                return;
            }
            RenderNow();
        }

        void StopAnimation() {
            animTimer.Stop();
            animTick = 0;
            reacting = false;
        }

        protected override void OnStateUpdated() {
            PixelMood mood = PixelCompanionRenderer.ResolveMood(State);
            if (lastMood.HasValue && lastMood.Value != mood) moodReactionPending = true;
            lastMood = mood;
        }

        protected override void SyncOwnTimers(bool active) {
            if (!active) {
                StopAnimation();
                moodReactionPending = false;
                return;
            }
            if (moodReactionPending) {
                moodReactionPending = false;
                StartAnimation(false);
            }
        }

        protected override void PaintContent(Graphics g, SizeF size) {
            PixelCompanionRenderer.Paint(g, size, State, Entitlement.TierRank, EffectiveCharacter, Look, Chassis, AnimationFrame, reacting);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                animTimer.Stop();
                animTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // Owns every companion window. All members run on the plugin UI thread; blocking loopback work goes to the thread pool.
    internal sealed class CompanionHost : IDisposable {
        const double ImageRefreshSeconds = 30.0;
        readonly ContextMenuStrip menu;
        readonly Func<LocalApiClient> client;
        readonly Func<Action, bool> marshal;
        readonly Func<PluginAppearance> appearance;
        readonly Dictionary<string, CompanionWindow> windows = new Dictionary<string, CompanionWindow>(StringComparer.Ordinal);
        readonly FullscreenWatcher fullscreen = new FullscreenWatcher();
        CompanionViewState state = new CompanionViewState();
        string imageDeviceId;
        DateTime imageCheckedUtc = DateTime.MinValue;
        long imageLoadGeneration;
        long activeLoadGeneration;
        volatile bool grantCheckPending;
        bool disposed;

        internal event Action ConfigChanged;
        internal FullscreenWatcher Fullscreen { get { return fullscreen; } }
        internal ICollection<CompanionWindow> Windows { get { return windows.Values; } }

        internal CompanionHost(ContextMenuStrip menu, Func<LocalApiClient> client, Func<Action, bool> marshal, Func<PluginAppearance> appearance = null) {
            this.appearance = appearance;
            this.menu = menu;
            this.client = client;
            this.marshal = marshal;
            fullscreen.Changed += SyncFrozen;
        }

        internal CompanionWindow Find(string id) {
            CompanionWindow window;
            return windows.TryGetValue(id, out window) ? window : null;
        }

        internal static CompanionWindow Create(ContextMenuStrip menu, CompanionSettings config) {
            if (config.Id == CompanionIds.FlipClock) return new FlipClockWindow(menu, config);
            if (config.Id == CompanionIds.Figurine) return new FigurineWindow(menu, config);
            if (config.Id == CompanionIds.AcousticConsole) return new AcousticConsoleWindow(menu, config);
            return new PixelCompanionWindow(menu, config);
        }

        internal void ApplySettings(PluginSettings settings) {
            if (disposed) return;
            for (int i = 0; i < settings.Companions.Count; i++) {
                CompanionSettings config = settings.Companions[i];
                CompanionWindow window = Find(config.Id);
                if (!config.Enabled) {
                    if (window != null) Close(window);
                    continue;
                }
                if (window == null) {
                    window = Create(menu, config);
                    window.AppearanceSource = appearance;
                    windows[config.Id] = window;
                    window.ConfigChanged += delegate {
                        var handler = ConfigChanged;
                        if (handler != null) handler();
                    };
                    var console = window as AcousticConsoleWindow;
                    if (console != null) console.ActionRequested += delegate(string action, int? volume) { SendAudioAction(console, action, volume); };
                    if (window is FigurineWindow) imageDeviceId = null;
                    window.UpdateState(state);
                    window.ApplyOptions(settings.ClickThrough, settings.TopMost, settings.OpacityPercent);
                    window.Show();
                } else {
                    window.ApplyOptions(settings.ClickThrough, settings.TopMost, settings.OpacityPercent);
                }
            }
            if (windows.Count > 0) fullscreen.Start(); else fullscreen.Stop();
            SyncFrozen();
            SyncDeviceImage();
            SyncAudioGrant();
        }

        internal void UpdateState(ApiSnapshot snapshot, ApiConnectionState connection) {
            if (disposed) return;
            state = new CompanionViewState { Snapshot = snapshot, Connection = connection };
            foreach (var window in windows.Values) window.UpdateState(state);
            SyncDeviceImage();
            SyncAudioGrant();
        }

        internal void SyncAppearance() {
            if (disposed) return;
            foreach (var window in windows.Values) window.SyncAppearance();
        }

        void SyncFrozen() {
            Rectangle covered = fullscreen.FullscreenBounds;
            foreach (var window in windows.Values) window.SetFrozen(!covered.IsEmpty && covered.IntersectsWith(window.MonitorBounds));
        }

        void SendAudioAction(AcousticConsoleWindow console, string action, int? volume) {
            LocalApiClient api = client();
            if (api == null) { console.OnActionFinished(false); return; }
            ThreadPool.QueueUserWorkItem(delegate {
                bool accepted = api.TryPostAudioAction(action, volume);
                bool? granted = accepted ? true : ReadAudioGrant(api.SessionFilePath);
                marshal(delegate {
                    if (console.IsDisposed) return;
                    if (granted.HasValue) console.SetAudioDenied(!granted.Value);
                    console.OnActionFinished(accepted);
                });
            });
        }

        // The session file carries an audio token only while the user allows volume control; null means it cannot be read.
        internal static bool? ReadAudioGrant(string sessionFilePath) {
            ApiSessionInfo session;
            string error;
            if (!LocalApiClient.TryReadSessionFile(sessionFilePath, out session, out error)) return null;
            return !String.IsNullOrEmpty(session.AudioToken);
        }

        void SyncAudioGrant() {
            var console = Find(CompanionIds.AcousticConsole) as AcousticConsoleWindow;
            if (console == null || !state.Connected) return;
            if (state.Snapshot.AudioControlAuthorized.HasValue) {
                console.SetAudioDenied(!state.Snapshot.AudioControlAuthorized.Value);
                return;
            }
            // Main apps that do not publish the permission: look for the token in the session file.
            LocalApiClient api = grantCheckPending ? null : client();
            if (api == null) return;
            string path = api.SessionFilePath;
            grantCheckPending = true;
            ThreadPool.QueueUserWorkItem(delegate {
                bool? granted = ReadAudioGrant(path);
                bool queued = marshal(delegate {
                    grantCheckPending = false;
                    if (!console.IsDisposed && granted.HasValue) console.SetAudioDenied(!granted.Value);
                });
                if (!queued) grantCheckPending = false;
            });
        }

        bool IsCurrentImageTarget(string expectedDeviceId) {
            if (String.IsNullOrEmpty(expectedDeviceId)) return false;
            if (!state.Connected || state.Snapshot == null || state.Snapshot.VisualPreferences == null || !state.Snapshot.VisualPreferences.ShowDevicePhotos) return false;
            var dev = state.Primary;
            return dev != null && String.Equals(dev.Id ?? "", expectedDeviceId, StringComparison.Ordinal);
        }

        // Identifies one picture on one connection. A main app without revisions gets the old timed re-check instead.
        static string ImageTargetKey(ApiSnapshot snapshot, ApiDeviceSnapshot dev) {
            if (dev == null || String.IsNullOrEmpty(dev.Id)) return "";
            return dev.Id + (dev.ImageRevision.HasValue ? "|" + dev.ImageRevision.Value + "|" + snapshot.SessionGeneration : "");
        }

        void SyncDeviceImage() {
            var figurine = Find(CompanionIds.Figurine) as FigurineWindow;
            if (figurine == null) {
                imageLoadGeneration++;
                activeLoadGeneration = 0;
                return;
            }
            var prefs = state.Snapshot == null ? null : state.Snapshot.VisualPreferences;
            var dev = state.Connected && prefs != null && prefs.ShowDevicePhotos ? state.Primary : null;
            string id = dev == null || dev.ImageRevision == 0 ? "" : dev.Id ?? "";
            string key = id.Length == 0 ? "" : ImageTargetKey(state.Snapshot, dev);
            DateTime now = DateTime.UtcNow;
            bool changed = !String.Equals(key, imageDeviceId, StringComparison.Ordinal);
            if (!changed) {
                if (activeLoadGeneration == imageLoadGeneration && activeLoadGeneration != 0) return;
                if (dev != null && dev.ImageRevision.HasValue && figurine.ImageSignature.Length > 0) return;
                if (Math.Abs((now - imageCheckedUtc).TotalSeconds) < ImageRefreshSeconds) return;
            }
            imageDeviceId = key;
            imageCheckedUtc = now;
            if (changed) {
                imageLoadGeneration++;
                if (figurine.ImageSignature.Length > 0) figurine.SetDeviceImage(null, "");
            }
            LocalApiClient api = client();
            if (id.Length == 0 || api == null) {
                if (!changed) imageLoadGeneration++;
                activeLoadGeneration = 0;
                if (figurine.ImageSignature.Length > 0) figurine.SetDeviceImage(null, "");
                return;
            }
            long gen = ++imageLoadGeneration;
            activeLoadGeneration = gen;
            string current = figurine.ImageSignature;
            ThreadPool.QueueUserWorkItem(delegate {
                Bitmap loaded = null;
                string signature = "";
                try {
                    string path = api.TryFetchDeviceImagePath(id);
                    string error = null;
                    if (!String.IsNullOrEmpty(path) && CompanionImageLoader.IsAcceptablePath(path, out error)) {
                        signature = path + "|" + File.GetLastWriteTimeUtc(path).Ticks + "|" + new FileInfo(path).Length;
                        if (signature != current && !CompanionImageLoader.TryLoad(path, out loaded, out error)) signature = "";
                    }
                    if (!String.IsNullOrEmpty(error)) Debug.WriteLine("companion_image: " + error);
                } catch (Exception ex) {
                    Debug.WriteLine("companion_image: " + ex.GetType().Name);
                    signature = "";
                }
                Bitmap ready = loaded;
                bool queued = marshal(delegate {
                    if (activeLoadGeneration == gen) activeLoadGeneration = 0;
                    if (disposed || figurine.IsDisposed || gen != imageLoadGeneration || !IsCurrentImageTarget(id)
                        || !String.Equals(ImageTargetKey(state.Snapshot, state.Primary), key, StringComparison.Ordinal)) {
                        if (ready != null) ready.Dispose();
                        return;
                    }
                    if (ready != null || signature.Length == 0) figurine.SetDeviceImage(ready, signature);
                });
                if (!queued && ready != null) ready.Dispose();
            });
        }

        void Close(CompanionWindow window) {
            windows.Remove(window.Config.Id);
            window.AllowClose();
            window.Close();
            window.Dispose();
        }

        public void Dispose() {
            if (disposed) return;
            disposed = true;
            fullscreen.Dispose();
            foreach (var window in new List<CompanionWindow>(windows.Values)) Close(window);
        }
    }
}
