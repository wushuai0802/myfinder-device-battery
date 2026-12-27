using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Shared zero-DLL UI foundation (v2.3), C# 5 only. See ThemeTokens6.cs for the compile contract.
namespace MyFinder.SharedUi {
    // Context menus opened from WS_EX_NOACTIVATE windows (taskbar overlay, desktop widget, plugin
    // skins/companions). Such owners never become foreground, so ToolStrip's AutoClose never sees the
    // app deactivate and the menu would linger after an outside click. This mirrors the main app's
    // ThemedContextMenu.ShowFromNoActivateWindow semantics (foreground the menu hwnd) and adds a
    // defensive outside-click watcher plus the D2 top-bar-safe placement contract.
    internal static class NoActivateMenuHost {
        internal const int WsExNoActivate = 0x08000000;
        internal const int WsExToolWindow = 0x00000080;
        internal const int WsExTopmost = 0x00000008;
        // D2: safe lower edge = bar.Bottom + 4px; top-strip icons (<= 48px) push menus 16px below the cursor.
        internal const int TopBarGap = 4;
        internal const int TopBarMaxHeight = 96;
        internal const int TopStripCursorBand = 48;
        internal const int TopStripCursorOffset = 16;
        const int GwlExStyle = -20;
        const uint GaRoot = 2;
        const uint SwpNoSize = 0x0001;
        const uint SwpNoMove = 0x0002;
        const uint SwpNoActivate = 0x0010;
        const uint SwpNoOwnerZOrder = 0x0200;
        const int VkLButton = 0x01;
        const int VkRButton = 0x02;
        const int VkMButton = 0x04;
        static readonly IntPtr HwndTopMost = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        struct NativeRect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct NativePoint { public int X, Y; }

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr WindowFromPoint(NativePoint point);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetWindowLong(IntPtr hWnd, int index);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern short GetAsyncKeyState(int vKey);

        // Test seams (production defaults call user32).
        internal static Action<IntPtr> ForegroundActivator = delegate(IntPtr hwnd) {
            if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
        };
        internal static Func<bool> MouseButtonProbe = delegate {
            return (GetAsyncKeyState(VkLButton) & 0x8000) != 0
                || (GetAsyncKeyState(VkRButton) & 0x8000) != 0
                || (GetAsyncKeyState(VkMButton) & 0x8000) != 0;
        };
        internal static Action<string> Diagnostic = delegate(string message) {
            System.Diagnostics.Debug.WriteLine("NoActivateMenuHost: " + message);
        };

        static readonly object Gate = new object();
        static readonly Dictionary<ContextMenuStrip, OutsideClickWatcher> Watchers = new Dictionary<ContextMenuStrip, OutsideClickWatcher>();
        static readonly HashSet<ContextMenuStrip> Attached = new HashSet<ContextMenuStrip>();

        internal static CreateParams ApplyNoActivate(CreateParams cp) {
            if (cp != null) cp.ExStyle |= WsExNoActivate;
            return cp;
        }

        internal static bool HasNoActivateStyle(IntPtr hwnd) {
            if (hwnd == IntPtr.Zero) return false;
            return (GetWindowLong(hwnd, GwlExStyle) & WsExNoActivate) != 0;
        }

        // A full-width strip hugging the top of the screen (MyDockFinder / top taskbar), <= 96px tall.
        internal static bool IsPlausibleTopBar(Rectangle bar, Rectangle screenBounds) {
            return bar.Height > 0 && bar.Height <= TopBarMaxHeight
                && bar.Width >= screenBounds.Width / 2
                && Math.Abs(bar.Top - screenBounds.Top) <= 8;
        }

        // Pure geometry, same contract as AtkBatteryTray.ThemedContextMenu.ComputeSafeTopLevelLocation:
        // clamp inside the work area (2px margin, 4px bottom margin), stay below a detected top bar
        // (bar.Bottom + 4) and below a top-strip cursor (cursor.Y + 16). When the menu is taller than
        // the remaining space, fitting on-screen wins over the top-bar floor.
        internal static Point ComputeSafeTopLevelLocation(
            Rectangle menuBounds,
            Point cursorPos,
            Rectangle screenBounds,
            Rectangle workArea,
            Rectangle? detectedTopBar,
            bool openedNearCursor) {
            int menuW = Math.Max(0, menuBounds.Width);
            int menuH = Math.Max(0, menuBounds.Height);
            int minX = workArea.Left + 2;
            int maxX = Math.Max(minX, workArea.Right - menuW - 2);
            int targetX = Math.Max(minX, Math.Min(menuBounds.Left, maxX));

            int hardTop = workArea.Top + 2;
            int minY = hardTop;
            if (detectedTopBar.HasValue && IsPlausibleTopBar(detectedTopBar.Value, screenBounds)) {
                minY = Math.Max(minY, detectedTopBar.Value.Bottom + TopBarGap);
            }
            if (openedNearCursor && cursorPos.Y >= screenBounds.Top && cursorPos.Y - screenBounds.Top <= TopStripCursorBand && menuBounds.Top <= cursorPos.Y + 2) {
                minY = Math.Max(minY, cursorPos.Y + TopStripCursorOffset);
            }
            int fitBottomMaxY = Math.Max(hardTop, workArea.Bottom - menuH - 4);
            int effectiveMinY = Math.Min(minY, fitBottomMaxY);
            int targetY = Math.Max(effectiveMinY, Math.Min(menuBounds.Top, fitBottomMaxY));
            return new Point(targetX, targetY);
        }

        internal static Rectangle? TryDetectTopBarBounds(IntPtr menuHwnd, Point cursorPos, Rectangle screenBounds) {
            if (cursorPos.Y < screenBounds.Top || cursorPos.Y - screenBounds.Top > TopBarMaxHeight) return null;
            int probeX = Math.Max(screenBounds.Left + 4, Math.Min(cursorPos.X, screenBounds.Right - 4));
            foreach (int probeY in new[] { screenBounds.Top + 2, cursorPos.Y }) {
                try {
                    var pt = new NativePoint();
                    pt.X = probeX;
                    pt.Y = probeY;
                    IntPtr hit = WindowFromPoint(pt);
                    if (hit == IntPtr.Zero) continue;
                    IntPtr root = GetAncestor(hit, GaRoot);
                    if (root == IntPtr.Zero) root = hit;
                    if (root == menuHwnd) continue;
                    NativeRect nr;
                    if (!GetWindowRect(root, out nr)) continue;
                    var rect = new Rectangle(nr.Left, nr.Top, nr.Right - nr.Left, nr.Bottom - nr.Top);
                    if (IsPlausibleTopBar(rect, screenBounds)) return rect;
                } catch (Exception ex) {
                    Diagnostic("topbar_probe:" + ex.GetType().Name);
                }
            }
            return null;
        }

        // True when p lies outside every open menu surface (top-level + open submenus).
        internal static bool IsOutside(Point p, IEnumerable<Rectangle> openBounds) {
            if (openBounds == null) return true;
            foreach (Rectangle r in openBounds) {
                if (r.Contains(p)) return false;
            }
            return true;
        }

        internal static List<Rectangle> CollectOpenBounds(ToolStripDropDown menu) {
            var list = new List<Rectangle>();
            Collect(menu, list, 0);
            return list;
        }

        static void Collect(ToolStripDropDown menu, List<Rectangle> into, int depth) {
            if (menu == null || menu.IsDisposed || !menu.Visible || depth > 8) return;
            into.Add(menu.Bounds);
            foreach (ToolStripItem item in menu.Items) {
                var mi = item as ToolStripMenuItem;
                if (mi != null && mi.HasDropDownItems && mi.DropDown.Visible) Collect(mi.DropDown, into, depth + 1);
            }
        }

        // Idempotent: clamps placement on open, re-asserts topmost, watches for outside clicks.
        internal static void Attach(ContextMenuStrip menu) {
            if (menu == null || menu.IsDisposed) return;
            lock (Gate) {
                if (Attached.Contains(menu)) return;
                Attached.Add(menu);
            }
            menu.Opened += HandleOpened;
            menu.Closed += HandleClosed;
            menu.Disposed += HandleDisposed;
        }

        internal static bool IsAttached(ContextMenuStrip menu) {
            lock (Gate) return menu != null && Attached.Contains(menu);
        }

        internal static int ActiveWatcherCount { get { lock (Gate) return Watchers.Count; } }

        internal static void ShowFromNoActivateWindow(ContextMenuStrip menu, Point screenPoint) {
            if (menu == null || menu.IsDisposed || menu.Disposing) return;
            Attach(menu);
            menu.AutoClose = true;
            menu.Show(screenPoint);
            if (!menu.IsDisposed && menu.IsHandleCreated) {
                try {
                    ForegroundActivator(menu.Handle);
                } catch (Exception ex) {
                    Diagnostic("activate:" + ex.GetType().Name);
                }
            }
        }

        static void HandleOpened(object sender, EventArgs e) {
            var menu = sender as ContextMenuStrip;
            if (menu == null || menu.IsDisposed || menu.Disposing || !menu.IsHandleCreated) return;
            try {
                Point cursor = Cursor.Position;
                Rectangle bounds = menu.Bounds;
                bool nearCursor = Math.Abs(bounds.Top - cursor.Y) <= 56 && cursor.X >= bounds.Left - 64 && cursor.X <= bounds.Right + 64;
                Screen screen = Screen.FromPoint(nearCursor ? cursor : bounds.Location);
                if (screen != null && screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0) {
                    Rectangle? topBar = nearCursor ? TryDetectTopBarBounds(menu.Handle, cursor, screen.Bounds) : null;
                    Point safe = ComputeSafeTopLevelLocation(bounds, cursor, screen.Bounds, screen.WorkingArea, topBar, nearCursor);
                    uint flags = SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder;
                    if (safe.X == bounds.Left && safe.Y == bounds.Top) flags |= SwpNoMove;
                    SetWindowPos(menu.Handle, HwndTopMost, safe.X, safe.Y, 0, 0, flags);
                }
            } catch (Exception ex) {
                Diagnostic("opened_clamp:" + ex.GetType().Name);
            }
            StartWatcher(menu);
        }

        static void HandleClosed(object sender, ToolStripDropDownClosedEventArgs e) {
            StopWatcher(sender as ContextMenuStrip);
        }

        static void HandleDisposed(object sender, EventArgs e) {
            var menu = sender as ContextMenuStrip;
            StopWatcher(menu);
            if (menu == null) return;
            lock (Gate) Attached.Remove(menu);
            menu.Opened -= HandleOpened;
            menu.Closed -= HandleClosed;
            menu.Disposed -= HandleDisposed;
        }

        static void StartWatcher(ContextMenuStrip menu) {
            OutsideClickWatcher stale = null;
            var watcher = new OutsideClickWatcher(menu);
            lock (Gate) {
                Watchers.TryGetValue(menu, out stale);
                Watchers[menu] = watcher;
            }
            if (stale != null) stale.Dispose();
            watcher.Start();
        }

        static void StopWatcher(ContextMenuStrip menu) {
            if (menu == null) return;
            OutsideClickWatcher watcher;
            lock (Gate) {
                if (!Watchers.TryGetValue(menu, out watcher)) return;
                Watchers.Remove(menu);
            }
            watcher.Dispose();
        }

        // Polls the async mouse state while the menu is open; closes it on a fresh press outside all
        // open menu surfaces. The press that opened the menu is ignored (edge-triggered).
        sealed class OutsideClickWatcher : IDisposable {
            readonly ContextMenuStrip menu;
            readonly Timer timer = new Timer();
            bool wasDown;

            internal OutsideClickWatcher(ContextMenuStrip menu) {
                this.menu = menu;
                timer.Interval = 40;
                timer.Tick += OnTick;
            }

            internal void Start() {
                wasDown = SafeProbe();
                timer.Start();
            }

            static bool SafeProbe() {
                try {
                    return MouseButtonProbe();
                } catch (Exception ex) {
                    Diagnostic("probe:" + ex.GetType().Name);
                    return false;
                }
            }

            void OnTick(object sender, EventArgs e) {
                if (menu.IsDisposed || menu.Disposing || !menu.Visible) {
                    timer.Stop();
                    return;
                }
                bool down = SafeProbe();
                if (down && !wasDown && IsOutside(Cursor.Position, CollectOpenBounds(menu))) {
                    timer.Stop();
                    menu.Close(ToolStripDropDownCloseReason.AppClicked);
                }
                wasDown = down;
            }

            public void Dispose() {
                timer.Stop();
                timer.Tick -= OnTick;
                timer.Dispose();
            }
        }
    }

    internal enum VisualTactileTier { Minimal = 0, Standard = 1, Vivid = 2 }

    // Motion budget shared by the main app and plugin windows. Effective tier is Minimal whenever the
    // user asked for reduced motion or Windows "Show animations in Windows" is off
    // (SPI_GETCLIENTAREAANIMATION); otherwise the requested VisualTactilePolicy mode applies.
    internal sealed class MotionPolicy {
        internal const string ModeMinimal = "minimal";
        internal const string ModeStandard = "standard";
        internal const string ModeVivid = "vivid";
        const uint SpiGetClientAreaAnimation = 0x1042;

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SystemParametersInfo(uint action, uint param, ref int value, uint winIni);

        // Test seam; null means "ask Windows".
        internal static Func<bool> SystemAnimationProbe = null;

        readonly VisualTactileTier requested;
        readonly bool reducedMotion;
        readonly bool systemAnimations;

        MotionPolicy(VisualTactileTier requested, bool reducedMotion, bool systemAnimations) {
            this.requested = requested;
            this.reducedMotion = reducedMotion;
            this.systemAnimations = systemAnimations;
        }

        internal static MotionPolicy Create(string tactileMode, bool reducedMotion, bool systemAnimationsEnabled) {
            return new MotionPolicy(ParseTier(tactileMode), reducedMotion, systemAnimationsEnabled);
        }

        internal static MotionPolicy Resolve(string tactileMode, bool reducedMotion) {
            return Create(tactileMode, reducedMotion, QueryClientAreaAnimation());
        }

        // SPI_GETCLIENTAREAANIMATION; defaults to true (animations on) if the query is unavailable.
        internal static bool QueryClientAreaAnimation() {
            Func<bool> probe = SystemAnimationProbe;
            if (probe != null) return probe();
            int value = 1;
            try {
                if (!SystemParametersInfo(SpiGetClientAreaAnimation, 0, ref value, 0)) return true;
            } catch (EntryPointNotFoundException) {
                return true;
            } catch (DllNotFoundException) {
                return true;
            }
            return value != 0;
        }

        // null / empty / unknown -> Standard (the main app's default VisualTactileMode).
        internal static VisualTactileTier ParseTier(string mode) {
            if (string.IsNullOrEmpty(mode)) return VisualTactileTier.Standard;
            switch (mode.Trim().ToLowerInvariant()) {
                case ModeMinimal: return VisualTactileTier.Minimal;
                case ModeVivid: return VisualTactileTier.Vivid;
                default: return VisualTactileTier.Standard;
            }
        }

        internal static string KeyOf(VisualTactileTier tier) {
            switch (tier) {
                case VisualTactileTier.Minimal: return ModeMinimal;
                case VisualTactileTier.Vivid: return ModeVivid;
                default: return ModeStandard;
            }
        }

        internal VisualTactileTier RequestedTier { get { return requested; } }
        internal bool ReducedMotion { get { return reducedMotion; } }
        internal bool SystemAnimationsEnabled { get { return systemAnimations; } }

        internal VisualTactileTier EffectiveTier {
            get { return reducedMotion || !systemAnimations ? VisualTactileTier.Minimal : requested; }
        }

        internal string EffectiveKey { get { return KeyOf(EffectiveTier); } }
        internal bool AllowsMotion { get { return EffectiveTier != VisualTactileTier.Minimal; } }
        // Particles, sweeps, ambient loops: vivid only.
        internal bool AllowsAmbientEffects { get { return EffectiveTier == VisualTactileTier.Vivid; } }

        // Transition duration for a base duration: 0 (instant) when motion is not allowed.
        internal int DurationMs(int baseMs) {
            if (!AllowsMotion || baseMs <= 0) return 0;
            return baseMs;
        }

        // Animation timer cadence: 0 = do not run animation timers.
        internal int FrameIntervalMs {
            get {
                switch (EffectiveTier) {
                    case VisualTactileTier.Vivid: return 16;
                    case VisualTactileTier.Standard: return 33;
                    default: return 0;
                }
            }
        }
    }
}
