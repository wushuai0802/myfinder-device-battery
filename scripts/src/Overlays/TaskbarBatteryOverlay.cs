using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // Clean-room experimental taskbar battery overlay.
    // Design constraints:
    // - NEVER calls SetParent into Shell_TrayWnd or injects DLLs/hooks into explorer.exe.
    // - Renders as an independent WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE overlay
    //   positioned adjacent to the notification tray on the primary taskbar (bottom/top/left/right).
    // - Strict environment gating & self-recovery: auto-hide taskbar, missing/third-party shell,
    //   fullscreen obstruction, insufficient free space, or persistent commit/Z-order failures degrade
    //   cleanly by hiding the overlay, auto-restoring the tray icon, and surfacing explicit diagnostics.
    internal enum TaskbarCrowdTier {
        Normal = 0,
        StackedNarrow = 1,
        RingCompact = 2,
        HiddenTrayFallback = 3
    }

    internal sealed class TaskbarEnvironmentSnapshot {
        internal bool HasTaskbarWindow;
        internal IntPtr TaskbarHwnd;
        internal bool IsSecondaryTaskbar;
        internal bool IsThirdPartyTaskbar;
        internal string MonitorDeviceName;
        internal bool TaskbarVisible;
        internal bool AutoHideEnabled;
        internal bool AutoHideRevealed;
        internal int TaskbarEdge; // Win32 ABE_LEFT=0, ABE_TOP=1, ABE_RIGHT=2, ABE_BOTTOM=3, -1=unknown
        internal Rectangle TaskbarRect;
        internal bool HasTrayNotifyRect;
        internal Rectangle TrayNotifyRect;
        internal Rectangle PrimaryMonitorBounds;
        internal DisplayObstruction Obstruction;
        internal bool TaskbarCoveredByFullscreen;
        internal int NotificationState; // SHQueryUserNotificationState: 2=BUSY, 3=D3D_FULLSCREEN, 4=PRESENTATION, 5=ACCEPTS
        internal bool SelfBehindTaskbar; // True when selfHandle sits below Shell_TrayWnd in EnumWindows top-to-bottom Z-order
        internal bool SelfCloaked; // True when DWMWA_CLOAKED reports non-zero on selfHandle
        internal bool ShellFlyoutActive; // True when a transient Windows shell flyout (Quick Settings WiFi/Volume, Start, Overflow) owns foreground
        internal bool TaskbarForeground; // True when Shell_TrayWnd / Shell_SecondaryTrayWnd currently owns foreground focus (#1701)
        internal bool AlignmentKnown;
        internal bool CenteredAlignment;
        internal bool HasAppButtonBounds;
        internal bool HasLeftReservedBounds;
        internal int AppButtonsRightEdgePx; // Right edge of horizontal taskbar app buttons (0 = unknown/use default 1/3 guard)
        internal int? AppButtonsLeftEdgePx; // Left edge of centered horizontal taskbar app buttons (null = unknown/use default left-dock right guard)
        internal int? LeftReservedRightEdgePx; // Right edge of left-pinned taskbar widgets/buttons when docking on the left edge (null = none)
        internal List<Rectangle> OccupiedRects;
    }

    internal sealed class TaskbarOverlayPlacement {
        internal bool CanDisplay;
        internal string StatusCode;
        internal string StatusMessage;
        internal Point PhysicalLocation;
        internal TaskbarCrowdTier CrowdTier;
        internal string EffectiveLayoutMode;
        internal string EffectiveStyle;
    }

    internal static class TaskbarEnvironmentProbe {
        const uint ABM_GETSTATE = 0x00000004;
        const uint ABM_GETTASKBARPOS = 0x00000005;
        const int ABS_AUTOHIDE = 0x0000001;
        internal const int EdgeLeft = 0;
        internal const int EdgeTop = 1;
        internal const int EdgeRight = 2;
        internal const int EdgeBottom = 3;

        [StructLayout(LayoutKind.Sequential)]
        struct NativeRect {
            internal int Left, Top, Right, Bottom;
            internal Rectangle ToRectangle() { return Rectangle.FromLTRB(Left, Top, Right, Bottom); }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct APPBARDATA {
            internal int cbSize;
            internal IntPtr hWnd;
            internal uint uCallbackMessage;
            internal uint uEdge;
            internal NativeRect rc;
            internal IntPtr lParam;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr FindWindow(string className, string windowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string windowName);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

        const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        const int DWMWA_CLOAKED = 14;
        const int GWL_EXSTYLE = -20;
        const int WS_EX_TRANSPARENT = 0x00000020;
        const int WS_EX_LAYERED = 0x00080000;
        const int WS_EX_NOACTIVATE = 0x08000000;

        delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetShellWindow();

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetDesktopWindow();

        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetCurrentProcessId();

        [DllImport("dwmapi.dll", PreserveSig = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll", PreserveSig = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out NativeRect pvAttribute, int cbAttribute);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern UIntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

        static readonly HashSet<string> ShellWindowClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW",
            "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland",
            "Windows.UI.Core.CoreWindow", "ControlCenterWindow",
            "XamlExplorerHostIslandWindow", "Shell_InputSwitchTopLevelWindow",
            "Shell_InputSwitchDismissOverlayWindow", "MultitaskingViewFrame",
            "#32768", "Xaml_WindowedPopupClass", "Microsoft.UI.Content.PopupWindowSiteBridge",
            "Microsoft.UI.Content.DesktopChildSiteBridge"
        };

        static readonly HashSet<string> ExplorerNativeChildClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "Shell_TrayWnd", "ReBarWindow32", "MSTaskSwWClass", "MSTaskListWClass",
            "TrayNotifyWnd", "Start", "TrayButton", "TrayShowDesktopButtonWClass",
            "TrayDummySearchControl", "InputIndicatorButton",
            "Windows.UI.Composition.DesktopWindowContentBridge", "DesktopWindowXamlSource",
            "SysPager", "ToolbarWindow32", "Button", "ClockButton", "TrayClockWClass", "CiceroUIWndFrame"
        };

        static string ReadClassName(IntPtr hwnd) {
            var sb = new System.Text.StringBuilder(256);
            int len = GetClassName(hwnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString() : "";
        }

        static bool IsWindowCloaked(IntPtr hwnd) {
            try {
                int cloaked = 0;
                return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out cloaked, 4) == 0 && cloaked != 0;
            } catch (DllNotFoundException) {
                return false;
            } catch (EntryPointNotFoundException) {
                return false;
            }
        }

        static bool TryReadVisibleRect(IntPtr hwnd, out Rectangle rect) {
            rect = Rectangle.Empty;
            NativeRect nr = new NativeRect();
            try {
                if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out nr, Marshal.SizeOf(typeof(NativeRect))) == 0 &&
                    nr.Right > nr.Left && nr.Bottom > nr.Top) {
                    rect = nr.ToRectangle();
                    return true;
                }
            } catch (DllNotFoundException ex) {
                SafeDiagnostic.Transition("taskbar_overlay", "dwm_missing:" + ex.GetType().Name);
            } catch (EntryPointNotFoundException ex) {
                SafeDiagnostic.Transition("taskbar_overlay", "dwm_entry:" + ex.GetType().Name);
            }
            if (!GetWindowRect(hwnd, out nr)) return false;
            rect = nr.ToRectangle();
            return rect.Width > 0 && rect.Height > 0;
        }

        static bool IsPassiveOverlayStyle(IntPtr hwnd) {
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            if ((ex & WS_EX_NOACTIVATE) != 0) return true;
            if ((ex & WS_EX_TRANSPARENT) != 0 && (ex & WS_EX_LAYERED) != 0) return true;
            return false;
        }

        internal static bool IsVerticalEdge(int edge) {
            return edge == EdgeLeft || edge == EdgeRight;
        }

        internal static bool IsHorizontalEdge(int edge) {
            return edge == EdgeBottom || edge == EdgeTop;
        }

        internal static bool IsAutoHideBarRevealed(Rectangle taskbarRect, Rectangle monitorBounds, int taskbarEdge) {
            if (taskbarRect.Width <= 0 || taskbarRect.Height <= 0 || monitorBounds.Width <= 0 || monitorBounds.Height <= 0) return false;
            Rectangle visible = Rectangle.Intersect(taskbarRect, monitorBounds);
            if (visible.Width <= 0 || visible.Height <= 0) return false;
            if (IsHorizontalEdge(taskbarEdge)) {
                int barThickness = taskbarRect.Height;
                int visThickness = visible.Height;
                return barThickness >= 24 && visThickness >= 24 && visThickness >= barThickness - 4;
            }
            if (IsVerticalEdge(taskbarEdge)) {
                int barThickness = taskbarRect.Width;
                int visThickness = visible.Width;
                return barThickness >= 40 && visThickness >= 40 && visThickness >= barThickness - 4;
            }
            return false;
        }

        internal static int ResolveTaskbarEdge(int appBarEdge, Rectangle taskbarRect, Rectangle monitorBounds) {
            if (taskbarRect.Width > 0 && taskbarRect.Height > 0 && monitorBounds.Width > 0 && monitorBounds.Height > 0) {
                if (taskbarRect.Width > taskbarRect.Height) {
                    bool nearTop = taskbarRect.Top <= monitorBounds.Top + 4 && taskbarRect.Bottom < monitorBounds.Bottom - 4;
                    bool nearBottom = taskbarRect.Bottom >= monitorBounds.Bottom - 4 && taskbarRect.Top > monitorBounds.Top + 4;
                    if (nearTop && !nearBottom) return EdgeTop;
                    if (nearBottom && !nearTop) return EdgeBottom;
                } else if (taskbarRect.Height > taskbarRect.Width) {
                    bool nearLeft = taskbarRect.Left <= monitorBounds.Left + 4 && taskbarRect.Right < monitorBounds.Right - 4;
                    bool nearRight = taskbarRect.Right >= monitorBounds.Right - 4 && taskbarRect.Left > monitorBounds.Left + 4;
                    if (nearLeft && !nearRight) return EdgeLeft;
                    if (nearRight && !nearLeft) return EdgeRight;
                }
            }
            return appBarEdge;
        }

        internal static bool IsFullscreenCoveringTaskbar(Rectangle windowRect, Rectangle monitorBounds, Rectangle taskbarRect) {
            if (monitorBounds.Width <= 0 || monitorBounds.Height <= 0 || taskbarRect.Width <= 0 || taskbarRect.Height <= 0) return false;
            bool coversFullMonitor =
                windowRect.Left <= monitorBounds.Left + 4 &&
                windowRect.Top <= monitorBounds.Top + 4 &&
                windowRect.Right >= monitorBounds.Right - 4 &&
                windowRect.Bottom >= monitorBounds.Bottom - 4;
            if (coversFullMonitor) return true;

            Rectangle barOverlap = Rectangle.Intersect(windowRect, taskbarRect);
            Rectangle monOverlap = Rectangle.Intersect(windowRect, monitorBounds);
            if (taskbarRect.Height > taskbarRect.Width) {
                return barOverlap.Height >= (taskbarRect.Height * 3) / 4 &&
                       barOverlap.Width >= Math.Max(1, taskbarRect.Width - 8) &&
                       monOverlap.Width >= (monitorBounds.Width * 3) / 4;
            }
            return barOverlap.Width >= (taskbarRect.Width * 3) / 4 &&
                   barOverlap.Height >= Math.Max(1, taskbarRect.Height - 8) &&
                   monOverlap.Height >= (monitorBounds.Height * 3) / 4;
        }

        static void ProbeTaskbarWindows(IntPtr trayWnd, IntPtr selfHandle, Rectangle monitorBounds, Rectangle bar, bool hasTrayNotify, Rectangle trayNotifyRect, List<Rectangle> occupied, out bool taskbarCoveredByFullscreen, out bool selfBehindTaskbar) {
            taskbarCoveredByFullscreen = false;
            selfBehindTaskbar = false;
            if (trayWnd == IntPtr.Zero || bar.Width <= 0 || bar.Height <= 0 || occupied == null) return;
            bool verticalBar = bar.Height > bar.Width;
            uint currentPid = GetCurrentProcessId();
            IntPtr shellWnd = GetShellWindow();
            IntPtr desktopWnd = GetDesktopWindow();
            bool reachedTaskbar = false;
            bool covered = false;
            bool behind = false;
            try {
                EnumWindows(delegate(IntPtr hwnd, IntPtr lParam) {
                    if (hwnd == IntPtr.Zero) return true;
                    if (selfHandle != IntPtr.Zero && hwnd == selfHandle) {
                        if (reachedTaskbar) behind = true;
                        return true;
                    }
                    if (hwnd == trayWnd) {
                        reachedTaskbar = true;
                        return true;
                    }
                    if (hwnd == shellWnd || hwnd == desktopWnd) return true;
                    uint pid = 0;
                    GetWindowThreadProcessId(hwnd, out pid);
                    if (pid == currentPid) return true;
                    if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsWindowCloaked(hwnd)) return true;
                    string cls = ReadClassName(hwnd);
                    if (ShellWindowClasses.Contains(cls) || DesktopDisplayWatch.IsShellClassName(cls) || DesktopDisplayWatch.IsShellFlyoutProcess(hwnd)) return true;
                    Rectangle r;
                    if (!TryReadVisibleRect(hwnd, out r)) return true;

                    // Any interactive top-level window sitting above Shell_TrayWnd in Z-order that covers
                    // the primary monitor (or covers the taskbar while spanning most of the screen) is a
                    // fullscreen game/video/presentation and must hide our topmost taskbar overlay.
                    if (!reachedTaskbar && !covered && !IsPassiveOverlayStyle(hwnd) && IsFullscreenCoveringTaskbar(r, monitorBounds, bar)) {
                        covered = true;
                    }

                    if (!reachedTaskbar &&
                        r.Bottom > bar.Top && r.Top < bar.Bottom &&
                        r.Right > bar.Left && r.Left < bar.Right) {
                        bool isPluginBand = verticalBar
                            ? (r.Width > 0 && r.Width <= bar.Width + 16 && r.Height >= 16 && r.Height <= (bar.Height * 2) / 3)
                            : (r.Height > 0 && r.Height <= bar.Height + 16 && r.Width >= 16 && r.Width <= (bar.Width * 2) / 3);
                        if (isPluginBand) occupied.Add(r);
                    }
                    return true;
                }, IntPtr.Zero);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("taskbar_overlay", "enum_fullscreen_err:" + ex.GetType().Name);
            }
            taskbarCoveredByFullscreen = reachedTaskbar && covered;
            selfBehindTaskbar = reachedTaskbar && behind;

            try {
                int horizontalGuardStart = bar.Left + bar.Width / 3;
                int verticalGuardStart = bar.Top + bar.Height / 3;
                EnumChildWindows(trayWnd, delegate(IntPtr hwnd, IntPtr lParam) {
                    if (hwnd == IntPtr.Zero || hwnd == selfHandle) return true;
                    if (!IsWindowVisible(hwnd)) return true;
                    string cls = ReadClassName(hwnd);
                    if (ExplorerNativeChildClasses.Contains(cls)) return true;
                    NativeRect nr;
                    if (!GetWindowRect(hwnd, out nr)) return true;
                    Rectangle r = nr.ToRectangle();
                    if (verticalBar) {
                        if (hasTrayNotify && r.Top >= trayNotifyRect.Top - 4) return true;
                        if (r.Width > 0 && r.Width <= bar.Width + 4 &&
                            r.Height >= 16 && r.Height <= (bar.Height * 2) / 3 &&
                            r.Bottom > verticalGuardStart && r.Top < bar.Bottom) {
                            occupied.Add(r);
                        }
                    } else {
                        if (hasTrayNotify && r.Left >= trayNotifyRect.Left - 4) return true;
                        if (r.Height > 0 && r.Height <= bar.Height + 4 &&
                            r.Width >= 16 && r.Width <= (bar.Width * 2) / 3 &&
                            r.Right > bar.Left && r.Left < bar.Right) {
                            occupied.Add(r);
                        }
                    }
                    return true;
                }, IntPtr.Zero);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("taskbar_overlay", "enum_siblings_err:" + ex.GetType().Name);
            }
        }

        internal static IntPtr FindTaskbarWindow(string monitorDeviceName, out bool isSecondaryTaskbar) {
            isSecondaryTaskbar = false;
            string requested = String.IsNullOrWhiteSpace(monitorDeviceName) ? null : monitorDeviceName.Trim();
            Screen primary = Screen.PrimaryScreen;
            if (!String.IsNullOrEmpty(requested) &&
                (primary == null || !String.Equals(primary.DeviceName, requested, StringComparison.OrdinalIgnoreCase))) {
                IntPtr cur = IntPtr.Zero;
                for (int i = 0; i < 16; i++) {
                    cur = FindWindowEx(IntPtr.Zero, cur, "Shell_SecondaryTrayWnd", null);
                    if (cur == IntPtr.Zero) break;
                    Screen s = Screen.FromHandle(cur);
                    if (s != null && String.Equals(s.DeviceName, requested, StringComparison.OrdinalIgnoreCase)) {
                        isSecondaryTaskbar = true;
                        return cur;
                    }
                }
                return IntPtr.Zero;
            }
            return FindWindow("Shell_TrayWnd", null);
        }

        static readonly string[] KnownThirdPartyTaskbarMarkers = new[] {
            "dftaskbar", "displayfusion", "startallback", "explorerpatcher", "retrobar", "nexus"
        };

        internal static bool IsKnownThirdPartyTaskbarClass(string className) {
            if (String.IsNullOrWhiteSpace(className)) return false;
            string lower = className.Trim().ToLowerInvariant();
            if (lower == "shell_traywnd" || lower == "shell_secondarytraywnd" || lower == "progman" || lower == "workerw") return false;
            for (int i = 0; i < KnownThirdPartyTaskbarMarkers.Length; i++) {
                if (lower.IndexOf(KnownThirdPartyTaskbarMarkers[i], StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        internal static bool InferWorkAreaReservedStrip(Rectangle monitorBounds, Rectangle workingArea, out Rectangle strip, out int edge) {
            strip = Rectangle.Empty;
            edge = -1;
            if (monitorBounds.Width < 320 || monitorBounds.Height < 320) return false;
            Rectangle work = Rectangle.Intersect(monitorBounds, workingArea);
            if (work.Width <= 0 || work.Height <= 0) return false;
            int left = work.Left - monitorBounds.Left;
            int top = work.Top - monitorBounds.Top;
            int right = monitorBounds.Right - work.Right;
            int bottom = monitorBounds.Bottom - work.Bottom;
            int maxVert = Math.Min(220, (monitorBounds.Width * 35) / 100);
            int maxHorz = Math.Min(220, (monitorBounds.Height * 35) / 100);
            int count = 0;
            Rectangle candidate = Rectangle.Empty;
            int candidateEdge = -1;
            if (left >= 24 && left <= maxVert) { count++; candidateEdge = EdgeLeft; candidate = new Rectangle(monitorBounds.Left, monitorBounds.Top, left, monitorBounds.Height); }
            if (right >= 24 && right <= maxVert) { count++; candidateEdge = EdgeRight; candidate = new Rectangle(work.Right, monitorBounds.Top, right, monitorBounds.Height); }
            if (top >= 24 && top <= maxHorz) { count++; candidateEdge = EdgeTop; candidate = new Rectangle(monitorBounds.Left, monitorBounds.Top, monitorBounds.Width, top); }
            if (bottom >= 24 && bottom <= maxHorz) { count++; candidateEdge = EdgeBottom; candidate = new Rectangle(monitorBounds.Left, work.Bottom, monitorBounds.Width, bottom); }
            if (count == 1) {
                strip = candidate;
                edge = candidateEdge;
                return true;
            }
            return false;
        }

        static bool RectNearEdge(Rectangle a, Rectangle b, int tol) {
            return Math.Abs(a.Left - b.Left) <= tol && Math.Abs(a.Top - b.Top) <= tol &&
                   Math.Abs(a.Right - b.Right) <= tol && Math.Abs(a.Bottom - b.Bottom) <= tol;
        }

        internal static bool MatchThirdPartyTaskbarCandidate(Rectangle monitorBounds, Rectangle workingArea, string className, Rectangle windowRect, bool isVisible, bool isCloaked, out int matchedEdge) {
            matchedEdge = -1;
            if (!isVisible || isCloaked) return false;
            if (monitorBounds.Width < 320 || monitorBounds.Height < 320) return false;
            if (windowRect.Width <= 0 || windowRect.Height <= 0) return false;
            Rectangle inter = Rectangle.Intersect(monitorBounds, windowRect);
            long winArea = (long)windowRect.Width * windowRect.Height;
            long monArea = (long)monitorBounds.Width * monitorBounds.Height;
            long interArea = (long)Math.Max(0, inter.Width) * Math.Max(0, inter.Height);
            if (winArea <= 0 || monArea <= 0 || interArea * 100 < winArea * 85) return false;
            if (interArea * 100 > monArea * 45) return false;

            string cls = (className ?? "").Trim();
            if (ShellWindowClasses.Contains(cls) || DesktopDisplayWatch.IsShellClassName(cls)) return false;

            bool isHorzStrip = windowRect.Width >= (monitorBounds.Width * 55) / 100 &&
                               windowRect.Height >= 24 && windowRect.Height <= 220 &&
                               (Math.Abs(windowRect.Top - monitorBounds.Top) <= 8 || Math.Abs(windowRect.Bottom - monitorBounds.Bottom) <= 8);
            bool isVertStrip = windowRect.Height >= (monitorBounds.Height * 55) / 100 &&
                               windowRect.Width >= 24 && windowRect.Width <= 220 &&
                               (Math.Abs(windowRect.Left - monitorBounds.Left) <= 8 || Math.Abs(windowRect.Right - monitorBounds.Right) <= 8);
            if (!isHorzStrip && !isVertStrip) return false;

            if (IsKnownThirdPartyTaskbarClass(cls)) {
                int edge = ResolveTaskbarEdge(-1, windowRect, monitorBounds);
                if (IsHorizontalEdge(edge) || IsVerticalEdge(edge)) {
                    matchedEdge = edge;
                    return true;
                }
                return false;
            }

            Rectangle reservedStrip;
            int reservedEdge;
            if (InferWorkAreaReservedStrip(monitorBounds, workingArea, out reservedStrip, out reservedEdge) &&
                RectNearEdge(windowRect, reservedStrip, 8)) {
                matchedEdge = reservedEdge;
                return true;
            }
            // Multi-edge reserved working area fallback (e.g. dock + vertical taskbar on same monitor)
            Rectangle work = Rectangle.Intersect(monitorBounds, workingArea);
            if (work.Width > 0 && work.Height > 0) {
                int left = work.Left - monitorBounds.Left;
                int right = monitorBounds.Right - work.Right;
                int top = work.Top - monitorBounds.Top;
                int bottom = monitorBounds.Bottom - work.Bottom;
                if (isVertStrip && left >= 24 && left <= 220 && RectNearEdge(windowRect, new Rectangle(monitorBounds.Left, monitorBounds.Top, left, monitorBounds.Height), 8)) { matchedEdge = EdgeLeft; return true; }
                if (isVertStrip && right >= 24 && right <= 220 && RectNearEdge(windowRect, new Rectangle(work.Right, monitorBounds.Top, right, monitorBounds.Height), 8)) { matchedEdge = EdgeRight; return true; }
                if (isHorzStrip && top >= 24 && top <= 220 && RectNearEdge(windowRect, new Rectangle(monitorBounds.Left, monitorBounds.Top, monitorBounds.Width, top), 8)) { matchedEdge = EdgeTop; return true; }
                if (isHorzStrip && bottom >= 24 && bottom <= 220 && RectNearEdge(windowRect, new Rectangle(monitorBounds.Left, work.Bottom, monitorBounds.Width, bottom), 8)) { matchedEdge = EdgeBottom; return true; }
            }
            return false;
        }

        internal static IntPtr FindThirdPartyTaskbarWindow(string monitorDeviceName, IntPtr selfHandle, out bool isSecondaryTaskbar, out int detectedEdge) {
            isSecondaryTaskbar = false;
            detectedEdge = -1;
            Screen target = null;
            string requested = String.IsNullOrWhiteSpace(monitorDeviceName) ? null : monitorDeviceName.Trim();
            Screen[] allScreens = Screen.AllScreens;
            if (!String.IsNullOrEmpty(requested)) {
                for (int i = 0; i < allScreens.Length; i++) {
                    if (String.Equals(allScreens[i].DeviceName, requested, StringComparison.OrdinalIgnoreCase)) {
                        target = allScreens[i];
                        break;
                    }
                }
                if (target == null) return IntPtr.Zero;
            } else {
                target = Screen.PrimaryScreen;
                if (target == null) return IntPtr.Zero;
            }

            bool targetIsSecondary = Screen.PrimaryScreen != null &&
                !String.Equals(target.DeviceName, Screen.PrimaryScreen.DeviceName, StringComparison.OrdinalIgnoreCase);
            Rectangle monBounds = target.Bounds;
            Rectangle workArea = target.WorkingArea;
            uint currentPid = GetCurrentProcessId();
            IntPtr shellWnd = GetShellWindow();
            IntPtr desktopWnd = GetDesktopWindow();

            IntPtr knownMatch = IntPtr.Zero;
            int knownEdge = -1;
            IntPtr stripMatch = IntPtr.Zero;
            int stripEdge = -1;

            try {
                EnumWindows(delegate(IntPtr hwnd, IntPtr lParam) {
                    if (hwnd == IntPtr.Zero || hwnd == selfHandle || hwnd == shellWnd || hwnd == desktopWnd) return true;
                    uint pid = 0;
                    GetWindowThreadProcessId(hwnd, out pid);
                    if (pid == currentPid) return true;
                    bool vis = IsWindowVisible(hwnd);
                    if (!vis || IsIconic(hwnd)) return true;
                    bool cloaked = IsWindowCloaked(hwnd);
                    if (cloaked) return true;
                    NativeRect nr;
                    if (!GetWindowRect(hwnd, out nr)) return true;
                    string cls = ReadClassName(hwnd);
                    int edge;
                    if (!MatchThirdPartyTaskbarCandidate(monBounds, workArea, cls, nr.ToRectangle(), vis, cloaked, out edge)) return true;
                    if (IsKnownThirdPartyTaskbarClass(cls)) {
                        knownMatch = hwnd;
                        knownEdge = edge;
                        return false;
                    }
                    if (stripMatch == IntPtr.Zero) {
                        stripMatch = hwnd;
                        stripEdge = edge;
                    }
                    return true;
                }, IntPtr.Zero);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("taskbar_probe", "third_party_enum_err:" + ex.GetType().Name);
            }

            IntPtr picked = knownMatch != IntPtr.Zero ? knownMatch : stripMatch;
            if (picked != IntPtr.Zero) {
                isSecondaryTaskbar = targetIsSecondary;
                detectedEdge = knownMatch != IntPtr.Zero ? knownEdge : stripEdge;
            }
            return picked;
        }

        [DllImport("oleacc.dll",PreserveSig=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int AccessibleObjectFromWindow(IntPtr hwnd,uint objectId,ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out Accessibility.IAccessible accessible);
        [DllImport("oleacc.dll",PreserveSig=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int AccessibleChildren(Accessibility.IAccessible container,int start,int count,[Out,MarshalAs(UnmanagedType.LPArray,SizeParamIndex=2)] object[] children,out int obtained);
        sealed class ButtonBounds {
            internal IntPtr Hwnd;internal Rectangle Bar;internal int TrayLeft;internal bool Centered;
            internal long CapturedMs;internal List<Rectangle> Buttons=new List<Rectangle>();
            internal List<Rectangle> Reserved=new List<Rectangle>();
        }
        internal static bool ShouldUseTaskListContainerFallback(Rectangle containerRect,Rectangle bar,int trayLeft,int accessibleButtonsAdded) {
            if(accessibleButtonsAdded>0)return false;
            if(containerRect.Width<=0||containerRect.Width>bar.Width*2/3)return false;
            // On Win10 left-aligned bars, MSTaskListWClass stretches across empty space up to TrayNotifyWnd (#3462).
            if(containerRect.Right>=trayLeft-24)return false;
            return true;
        }
        static readonly object buttonProbeGate=new object();
        static readonly System.Diagnostics.Stopwatch buttonProbeClock=System.Diagnostics.Stopwatch.StartNew();
        static readonly System.Threading.AutoResetEvent buttonProbeSignal=new System.Threading.AutoResetEvent(false);
        static ButtonBounds buttonBounds;
        static ButtonBounds buttonProbePendingRequest;
        static System.Threading.Thread buttonProbeWorker;
        static bool buttonProbeBusy;
        static bool buttonBoundsDirty=true;
        static long buttonProbeStartedMs=-10000;
        static int buttonProbeThreadSpawnCount;
        static int buttonProbeRunCount;

        internal static event Action ButtonBoundsUpdated;
        internal static int ButtonProbeThreadSpawnCountForTest { get { lock(buttonProbeGate) return buttonProbeThreadSpawnCount; } }
        internal static int ButtonProbeRunCountForTest { get { lock(buttonProbeGate) return buttonProbeRunCount; } }

        internal static void InvalidateButtonBoundsCache() {
            lock(buttonProbeGate) {
                buttonBoundsDirty=true;
            }
        }

        internal static void ResetButtonProbeStatsForTest() {
            lock(buttonProbeGate) {
                buttonBounds=null;
                buttonBoundsDirty=true;
                buttonProbeStartedMs=-10000;
                buttonProbeRunCount=0;
            }
        }

        static void EnsureButtonProbeWorkerLocked() {
            if(buttonProbeWorker!=null&&buttonProbeWorker.IsAlive)return;
            var worker=new System.Threading.Thread(ButtonProbeWorkerLoop);
            worker.Name="MyFinderTaskbarOleaccWorker";
            worker.IsBackground=true;
            worker.SetApartmentState(System.Threading.ApartmentState.STA);
            try {
                worker.Start();
                buttonProbeWorker=worker;
                buttonProbeThreadSpawnCount++;
            } catch(Exception ex) {
                buttonProbeWorker=null;
                buttonProbeBusy=false;
                SafeDiagnostic.Transition("taskbar_overlay","buttons_worker:"+ex.GetType().Name);
            }
        }

        static void ButtonProbeWorkerLoop() {
            while(true) {
                buttonProbeSignal.WaitOne();
                while(true) {
                    ButtonBounds result;
                    lock(buttonProbeGate) {
                        result=buttonProbePendingRequest;
                        buttonProbePendingRequest=null;
                        if(result==null) {
                            buttonProbeBusy=false;
                            break;
                        }
                    }
                    try {
                        var watch=System.Diagnostics.Stopwatch.StartNew();int windows=0;
                        EnumChildWindows(result.Hwnd,delegate(IntPtr hwnd,IntPtr unused) {
                            if(++windows>256||watch.ElapsedMilliseconds>180)return false;
                            if(!IsWindowVisible(hwnd))return true;
                            string cls=ReadClassName(hwnd);NativeRect nr;
                            if((cls=="Start"||cls=="Widgets")&&GetWindowRect(hwnd,out nr)) {
                                Rectangle rect=nr.ToRectangle();
                                if(result.Centered&&rect.Right<=result.Bar.Left+result.Bar.Width/4)result.Reserved.Add(rect);else result.Buttons.Add(rect);
                            }
                            if(cls!="MSTaskListWClass"&&cls!="Windows.UI.Input.InputSite.WindowClass")return true;
                            int beforeCount=result.Buttons.Count;
                            Accessibility.IAccessible acc=null;
                            try {
                                Guid iid=new Guid("618736e0-3c3d-11cf-810c-00aa00389b71");
                                int hr=AccessibleObjectFromWindow(hwnd,0xFFFFFFFC,ref iid,out acc);
                                if(hr>=0&&acc!=null){int budget=256;ReadAccessibleButtons(acc,0,0,result,ref budget,watch);}
                                else SafeDiagnostic.Transition("taskbar_overlay","accessible_unavailable:"+hr);
                            } catch(Exception ex){SafeDiagnostic.Transition("taskbar_overlay","accessible_probe:"+ex.GetType().Name);}
                            finally {if(acc!=null&&Marshal.IsComObject(acc))Marshal.ReleaseComObject(acc);}
                            int added=result.Buttons.Count-beforeCount;
                            if(cls=="MSTaskListWClass"&&GetWindowRect(hwnd,out nr)&&ShouldUseTaskListContainerFallback(nr.ToRectangle(),result.Bar,result.TrayLeft,added))
                                result.Buttons.Add(nr.ToRectangle());
                            return true;
                        },IntPtr.Zero);
                        result.CapturedMs=buttonProbeClock.ElapsedMilliseconds;
                        lock(buttonProbeGate) {
                            buttonBounds=result;
                            buttonBoundsDirty=false;
                            buttonProbeRunCount++;
                        }
                        Action updatedHandler=ButtonBoundsUpdated;
                        if(updatedHandler!=null) {
                            foreach(Action listener in updatedHandler.GetInvocationList()) {
                                try { listener(); }
                                catch(Exception ex) { SafeDiagnostic.Transition("taskbar_overlay","bounds_notify:"+ex.GetType().Name); }
                            }
                        }
                    } catch(Exception ex){SafeDiagnostic.Transition("taskbar_overlay","buttons_probe:"+ex.GetType().Name);}
                }
            }
        }
        internal static bool ResolveCenteredAlignment(int build,object alignment) {
            return build>=22000&&(alignment==null||Convert.ToString(alignment,System.Globalization.CultureInfo.InvariantCulture)=="1");
        }
        static bool ReadCenteredAlignment() {
            try {
                Version version;
                int build=Version.TryParse(WindowsVersion.Read(),out version)?version.Build:0;
                using(var key=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",false))
                    return ResolveCenteredAlignment(build,key==null?null:key.GetValue("TaskbarAl"));
            } catch(Exception ex){SafeDiagnostic.Transition("taskbar_overlay","alignment:"+ex.GetType().Name);return false;}
        }
        internal static void ApplyButtonBounds(TaskbarEnvironmentSnapshot snap,IList<Rectangle> buttons,IList<Rectangle> reserved) {
            Rectangle bar=snap.TaskbarRect;int trayLeft=snap.HasTrayNotifyRect?snap.TrayNotifyRect.Left:bar.Right;
            var valid=new List<Rectangle>();
            if(buttons!=null)foreach(var r in buttons) {
                if(r.Width<=0||r.Height<=0||r.Left<bar.Left||r.Right>trayLeft||r.Top<bar.Top||r.Bottom>bar.Bottom||r.Width>bar.Width*2/3)continue;
                valid.Add(r);
            }
            if(valid.Count>0) {
                valid.Sort(delegate(Rectangle a,Rectangle b){int cmp=a.Left.CompareTo(b.Left);return cmp!=0?cmp:a.Right.CompareTo(b.Right);});
                int gapThreshold=Math.Max(140,bar.Width/8);
                var clusters=new List<Rectangle>();
                Rectangle cur=valid[0];
                for(int i=1;i<valid.Count;i++) {
                    Rectangle next=valid[i];
                    if(next.Left-cur.Right<=gapThreshold) {
                        cur=Rectangle.Union(cur,next);
                    } else {
                        clusters.Add(cur);
                        cur=next;
                    }
                }
                clusters.Add(cur);

                int mainIndex=-1;
                if(snap.CenteredAlignment) {
                    int centerX=bar.Left+bar.Width/2;
                    int bestDist=Int32.MaxValue;
                    for(int i=0;i<clusters.Count;i++) {
                        Rectangle c=clusters[i];
                        int dist=(centerX>=c.Left&&centerX<=c.Right)?0:Math.Min(Math.Abs(centerX-c.Left),Math.Abs(centerX-c.Right));
                        if(dist<bestDist){bestDist=dist;mainIndex=i;}
                    }
                } else {
                    if(clusters[0].Left<=bar.Left+bar.Width/3)mainIndex=0;
                }

                if(mainIndex>=0) {
                    Rectangle main=clusters[mainIndex];
                    snap.AppButtonsLeftEdgePx=main.Left;
                    snap.AppButtonsRightEdgePx=main.Right;
                    snap.HasAppButtonBounds=true;
                    for(int i=0;i<clusters.Count;i++) {
                        if(i==mainIndex)continue;
                        Rectangle c=clusters[i];
                        if(snap.CenteredAlignment) {
                            if(c.Left>main.Right+gapThreshold) {
                                if(snap.OccupiedRects==null)snap.OccupiedRects=new List<Rectangle>();
                                snap.OccupiedRects.Add(c);
                            }
                        } else if(i>mainIndex) {
                            if(snap.OccupiedRects==null)snap.OccupiedRects=new List<Rectangle>();
                            snap.OccupiedRects.Add(c);
                        }
                    }
                } else {
                    if(snap.OccupiedRects==null)snap.OccupiedRects=new List<Rectangle>();
                    for(int i=0;i<clusters.Count;i++)snap.OccupiedRects.Add(clusters[i]);
                }
            }
            if(reserved!=null)foreach(var r in reserved) {
                if(r.Width<=0||r.Height<=0||r.Left<bar.Left||r.Right>bar.Left+bar.Width/3||r.Top<bar.Top||r.Bottom>bar.Bottom)continue;
                if(snap.HasAppButtonBounds&&r.Right>snap.AppButtonsLeftEdgePx.Value)continue;
                snap.LeftReservedRightEdgePx=Math.Max(snap.LeftReservedRightEdgePx??bar.Left,r.Right);snap.HasLeftReservedBounds=true;
            }
        }
        static void ReadAccessibleButtons(Accessibility.IAccessible accessible,object child,int depth,ButtonBounds result,ref int budget,System.Diagnostics.Stopwatch watch) {
            if(accessible==null||depth>4||budget--<=0||watch.ElapsedMilliseconds>180)return;
            try {
                int x,y,w,h;
                accessible.accLocation(out x,out y,out w,out h,child);
                int role=Convert.ToInt32(accessible.get_accRole(child),System.Globalization.CultureInfo.InvariantCulture);
                int state=Convert.ToInt32(accessible.get_accState(child),System.Globalization.CultureInfo.InvariantCulture);
                if((state&0x18000)==0&&(role==43||role==37)&&w>0&&h>0) {
                    var rect=new Rectangle(x,y,w,h);
                    if(result.Centered&&rect.Right<=result.Bar.Left+result.Bar.Width/4)result.Reserved.Add(rect);
                    else result.Buttons.Add(rect);
                }
                if(!(child is int)||((int)child)!=0)return;
                int count=Math.Min(128,Math.Max(0,accessible.accChildCount));
                if(count==0)return;
                var children=new object[count];int obtained=0;
                try {
                    if(AccessibleChildren(accessible,0,count,children,out obtained)<0)return;
                    int limit=Math.Min(count,Math.Max(0,obtained));
                    for(int i=0;i<limit&&budget>0&&watch.ElapsedMilliseconds<=180;i++) {
                        var nested=children[i] as Accessibility.IAccessible;
                        if(nested!=null) {
                            children[i]=null;
                            try {ReadAccessibleButtons(nested,0,depth+1,result,ref budget,watch);}
                            finally {if(Marshal.IsComObject(nested))Marshal.ReleaseComObject(nested);}
                        } else if(children[i] is int)ReadAccessibleButtons(accessible,children[i],depth+1,result,ref budget,watch);
                    }
                } finally {
                    for(int i=0;i<children.Length;i++) {
                        var leftover=children[i];
                        if(leftover!=null&&Marshal.IsComObject(leftover))Marshal.ReleaseComObject(leftover);
                    }
                }
            } catch(Exception ex){SafeDiagnostic.Transition("taskbar_overlay","accessible_read:"+ex.GetType().Name);}
        }
        static void ProbeButtonBounds(TaskbarEnvironmentSnapshot snap) {
            snap.CenteredAlignment=ReadCenteredAlignment();
            snap.AlignmentKnown=true;
            if(snap.TaskbarHwnd==IntPtr.Zero||!IsHorizontalEdge(snap.TaskbarEdge))return;
            int trayLeft=snap.HasTrayNotifyRect?snap.TrayNotifyRect.Left:snap.TaskbarRect.Right;
            ButtonBounds cached;
            long nowMs=buttonProbeClock.ElapsedMilliseconds;
            bool shouldWake=false;
            lock(buttonProbeGate) {
                cached=buttonBounds;
                bool geometryChanged=cached==null||cached.Hwnd!=snap.TaskbarHwnd||cached.Bar!=snap.TaskbarRect||cached.TrayLeft!=trayLeft||cached.Centered!=snap.CenteredAlignment;
                bool needRefresh=geometryChanged||buttonBoundsDirty;
                // Event-driven & geometry-change debounced: reuse a single persistent STA worker thread
                // instead of allocating a new Thread every 2s while idle.
                if(needRefresh&&!buttonProbeBusy&&(geometryChanged||nowMs-buttonProbeStartedMs>=2000)) {
                    buttonProbeBusy=true;
                    buttonProbeStartedMs=nowMs;
                    buttonProbePendingRequest=new ButtonBounds {Hwnd=snap.TaskbarHwnd,Bar=snap.TaskbarRect,TrayLeft=trayLeft,Centered=snap.CenteredAlignment};
                    EnsureButtonProbeWorkerLocked();
                    shouldWake=buttonProbeWorker!=null;
                    if(!shouldWake){buttonProbePendingRequest=null;buttonProbeBusy=false;}
                } else if(buttonProbeBusy&&nowMs-buttonProbeStartedMs>2000) {
                    SafeDiagnostic.Transition("taskbar_overlay","accessible_pending_using_fallback");
                }
            }
            if(shouldWake)buttonProbeSignal.Set();
            if(cached!=null&&cached.Hwnd==snap.TaskbarHwnd&&cached.Bar==snap.TaskbarRect&&cached.Centered==snap.CenteredAlignment)
                ApplyButtonBounds(snap,cached.Buttons,cached.Reserved);
        }

        internal static TaskbarEnvironmentSnapshot Capture() {
            return Capture(IntPtr.Zero, null);
        }

        internal static TaskbarEnvironmentSnapshot Capture(IntPtr selfHandle, string monitorDeviceName = null) {
            var snap = new TaskbarEnvironmentSnapshot {
                TaskbarEdge = -1,
                PrimaryMonitorBounds = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.Bounds : new Rectangle(0, 0, 1920, 1080),
                Obstruction = DisplayObstruction.None,
                NotificationState = 5,
                AppButtonsRightEdgePx = 0,
                AppButtonsLeftEdgePx = null,
                LeftReservedRightEdgePx = null,
                OccupiedRects = new List<Rectangle>()
            };

            bool isSecondary;
            bool isThirdParty = false;
            int thirdPartyEdge = -1;
            IntPtr trayWnd = FindTaskbarWindow(monitorDeviceName, out isSecondary);
            if (trayWnd == IntPtr.Zero) {
                trayWnd = FindThirdPartyTaskbarWindow(monitorDeviceName, selfHandle, out isSecondary, out thirdPartyEdge);
                if (trayWnd != IntPtr.Zero) isThirdParty = true;
            }
            if (trayWnd == IntPtr.Zero) return snap;
            snap.HasTaskbarWindow = true;
            snap.TaskbarHwnd = trayWnd;
            snap.IsSecondaryTaskbar = isSecondary;
            snap.IsThirdPartyTaskbar = isThirdParty;
            snap.TaskbarVisible = IsWindowVisible(trayWnd);

            Screen taskbarScreen = Screen.FromHandle(trayWnd) ?? Screen.PrimaryScreen;
            snap.MonitorDeviceName = taskbarScreen != null ? taskbarScreen.DeviceName : null;
            IntPtr trayMon;
            Rectangle liveMonBounds, liveMonWork;
            if (DesktopDisplayWatch.TryGetMonitorRects(trayWnd, out trayMon, out liveMonBounds, out liveMonWork)) {
                snap.PrimaryMonitorBounds = liveMonBounds;
            } else if (taskbarScreen != null) {
                snap.PrimaryMonitorBounds = taskbarScreen.Bounds;
            }

            NativeRect barRect = new NativeRect();
            if (GetWindowRect(trayWnd, out barRect)) {
                snap.TaskbarRect = barRect.ToRectangle();
            }

            if (!isThirdParty) {
                IntPtr notifyWnd = isSecondary
                    ? FindWindowEx(trayWnd, IntPtr.Zero, "ClockButton", null)
                    : FindWindowEx(trayWnd, IntPtr.Zero, "TrayNotifyWnd", null);
                if (isSecondary && notifyWnd == IntPtr.Zero) {
                    notifyWnd = FindWindowEx(trayWnd, IntPtr.Zero, "TrayClockWClass", null);
                }
                if (notifyWnd != IntPtr.Zero) {
                    NativeRect notifyRect = new NativeRect();
                    if (GetWindowRect(notifyWnd, out notifyRect)) {
                        snap.HasTrayNotifyRect = true;
                        snap.TrayNotifyRect = notifyRect.ToRectangle();
                    }
                }

                var abd = new APPBARDATA { cbSize = Marshal.SizeOf(typeof(APPBARDATA)), hWnd = trayWnd };
                try {
                    ulong state = SHAppBarMessage(ABM_GETSTATE, ref abd).ToUInt64();
                    snap.AutoHideEnabled = (state & ABS_AUTOHIDE) != 0;
                } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_probe", "appbar_state_err:" + ex.GetType().Name); }

                var posData = new APPBARDATA { cbSize = Marshal.SizeOf(typeof(APPBARDATA)), hWnd = trayWnd };
                try {
                    if (SHAppBarMessage(ABM_GETTASKBARPOS, ref posData) != UIntPtr.Zero) {
                        snap.TaskbarEdge = (int)posData.uEdge;
                        if (!isSecondary && (snap.TaskbarRect.Width <= 0 || snap.TaskbarRect.Height <= 0)) {
                            snap.TaskbarRect = posData.rc.ToRectangle();
                        }
                    }
                } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_probe", "appbar_pos_err:" + ex.GetType().Name); }
            } else {
                snap.TaskbarEdge = thirdPartyEdge;
            }

            if (snap.TaskbarRect.Width > 0 && snap.TaskbarRect.Height > 0) {
                snap.TaskbarEdge = ResolveTaskbarEdge(snap.TaskbarEdge, snap.TaskbarRect, snap.PrimaryMonitorBounds);
            }
            if (snap.AutoHideEnabled) {
                snap.AutoHideRevealed = snap.TaskbarVisible && !IsWindowCloaked(trayWnd) && IsAutoHideBarRevealed(snap.TaskbarRect, snap.PrimaryMonitorBounds, snap.TaskbarEdge);
            }

            try {
                var fg = DesktopDisplayWatch.Capture(taskbarScreen);
                snap.NotificationState = fg.NotificationState;
                snap.Obstruction = DesktopDisplayWatch.Evaluate(fg);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("taskbar_overlay", "obstruction_err:" + ex.GetType().Name);
            }

            bool coveredByFullscreen;
            bool selfBehindTaskbar;
            ProbeTaskbarWindows(trayWnd, selfHandle, snap.PrimaryMonitorBounds, snap.TaskbarRect, snap.HasTrayNotifyRect, snap.TrayNotifyRect, snap.OccupiedRects, out coveredByFullscreen, out selfBehindTaskbar);
            snap.TaskbarCoveredByFullscreen = coveredByFullscreen;
            snap.SelfBehindTaskbar = selfBehindTaskbar;
            snap.SelfCloaked = selfHandle != IntPtr.Zero && IsWindowCloaked(selfHandle);
            snap.ShellFlyoutActive = DesktopDisplayWatch.IsShellFlyoutForeground();
            snap.TaskbarForeground = DesktopDisplayWatch.IsTaskbarForeground();

            if (!isThirdParty) {
                try {ProbeButtonBounds(snap);}
                catch(Exception ex){SafeDiagnostic.Transition("taskbar_overlay","buttons_fallback:"+ex.GetType().Name);}
            }
            return snap;
        }
    }

    internal static class TaskbarOverlayEvaluator {
        internal const int MinOffsetX = -1200;
        internal const int MaxOffsetX = 1200;
        const int GapBeforeNotifyPx = 10;
        const int GapBetweenPluginsPx = 8;
        const int MaxAvoidanceIterations = 16;
        const int MinLeftGuardRatioDenominator = 3; // Reserve left/top 1/3 for Start/search/pinned apps
        const int LeftDockRightGuardRatioPercent = 42; // Reserve centered/right area when docking on the horizontal left edge

        internal static bool ShouldFallbackLeftDockToRight(TaskbarEnvironmentSnapshot snap, string dockSide) {
            return snap != null && snap.AlignmentKnown && !snap.CenteredAlignment &&
                String.Equals(TaskbarOverlaySettings.NormalizeDockSide(dockSide), "left", StringComparison.Ordinal);
        }

        internal static bool TryComputeHorizontalBounds(TaskbarEnvironmentSnapshot snap, Size overlayPhysicalSize, out int safeMinX, out int maxAllowedX, out int y, out TaskbarOverlayPlacement failure, string dockSide = "right") {
            bool isVertical;
            if (!TryComputeBounds(snap, overlayPhysicalSize, out isVertical, out safeMinX, out maxAllowedX, out y, out failure, dockSide)) {
                return false;
            }
            if (isVertical) {
                safeMinX = 0;
                maxAllowedX = 0;
                y = 0;
                failure = Fail("non_horizontal_taskbar", Localization.T("taskbar.status.vertical_mode", "当前任务栏为垂直侧边模式。"));
                return false;
            }
            return true;
        }

        internal static bool TryComputeBounds(TaskbarEnvironmentSnapshot snap, Size overlayPhysicalSize, out bool isVertical, out int safeMinAxis, out int maxAllowedAxis, out int crossPos, out TaskbarOverlayPlacement failure, string dockSide = "right") {
            isVertical = false;
            safeMinAxis = 0;
            maxAllowedAxis = 0;
            crossPos = 0;
            if (snap == null || !snap.HasTaskbarWindow) {
                failure = Fail("no_explorer_taskbar", Localization.T("taskbar.status.no_explorer", "未检测到 Windows 任务栏（可能使用第三方 Shell），已自动隐藏。"));
                return false;
            }
            if (!snap.TaskbarVisible) {
                failure = Fail("taskbar_hidden", Localization.T("taskbar.status.taskbar_hidden", "当前任务栏不可见，叠加层已自动隐藏。"));
                return false;
            }
            if (snap.AutoHideEnabled && !snap.AutoHideRevealed) {
                failure = Fail("auto_hide_taskbar", Localization.T("taskbar.status.auto_hide", "系统已开启自动隐藏任务栏，任务栏收起时已避让隐藏；鼠标移至边缘滑出任务栏时将自动显示。"));
                return false;
            }
            bool horizontal = TaskbarEnvironmentProbe.IsHorizontalEdge(snap.TaskbarEdge);
            bool vertical = TaskbarEnvironmentProbe.IsVerticalEdge(snap.TaskbarEdge);
            if (!horizontal && !vertical) {
                failure = Fail("unsupported_taskbar_edge", Localization.T("taskbar.status.unsupported_edge", "未识别的任务栏停靠边缘，已自动降级隐藏。"));
                return false;
            }
            isVertical = vertical;
            Rectangle bar = snap.TaskbarRect;
            if (vertical) {
                if (bar.Height < 320 || bar.Width < 40 || bar.Width > 220) {
                    failure = Fail("invalid_taskbar_bounds", Localization.T("taskbar.status.invalid_bounds_side", "当前侧边任务栏尺寸异常，已自动隐藏以防止错位。"));
                    return false;
                }
            } else {
                if (bar.Width < 320 || bar.Height < 24 || bar.Height > 220) {
                    failure = Fail("invalid_taskbar_bounds", Localization.T("taskbar.status.invalid_bounds", "当前任务栏尺寸异常，已自动隐藏以防止错位。"));
                    return false;
                }
            }
            bool globalFullscreenState = !snap.IsSecondaryTaskbar && (snap.NotificationState == 3 || snap.NotificationState == 4);
            // Global QUNS_BUSY (2) fires on multi-monitor / animated wallpaper setups even for normal windows (#3432).
            bool uncertainFullscreenHides = snap.Obstruction == DisplayObstruction.UncertainFullscreen && snap.NotificationState != 2;
            if (snap.Obstruction == DisplayObstruction.Fullscreen ||
                uncertainFullscreenHides ||
                snap.TaskbarCoveredByFullscreen ||
                globalFullscreenState) {
                failure = Fail("fullscreen_hidden", Localization.T("taskbar.status.fullscreen_hidden", "检测到全屏应用或游戏，任务栏电量已自动隐藏。"));
                return false;
            }

            int w = Math.Max(1, overlayPhysicalSize.Width);
            int h = Math.Max(1, overlayPhysicalSize.Height);
            if (vertical) {
                if (w > bar.Width) {
                    failure = Fail("invalid_taskbar_bounds", Localization.T("taskbar.status.side_too_narrow", "侧边任务栏宽度不足以容纳电量条，已自动隐藏。"));
                    return false;
                }
                int bottomAnchor = (snap.HasTrayNotifyRect && snap.TrayNotifyRect.Top > bar.Top + 80 && snap.TrayNotifyRect.Top < bar.Bottom)
                    ? snap.TrayNotifyRect.Top - GapBeforeNotifyPx
                    : (snap.IsThirdPartyTaskbar
                        ? bar.Bottom - Math.Max(56, Math.Min(120, bar.Height / 10))
                        : bar.Bottom - Math.Max(120, bar.Height / 6));
                safeMinAxis = bar.Top + Math.Max(120, bar.Height / MinLeftGuardRatioDenominator);
                maxAllowedAxis = bottomAnchor - h;
                if (maxAllowedAxis < safeMinAxis) {
                    failure = Fail("insufficient_space", Localization.T("taskbar.status.side_no_space", "侧边任务栏通知区上方空间不足，已自动隐藏以避免遮挡图标。"));
                    return false;
                }
                crossPos = bar.Left + (bar.Width - w) / 2;
            } else {
                if (h > bar.Height) {
                    failure = Fail("invalid_taskbar_bounds", Localization.T("taskbar.status.bar_too_short", "任务栏高度不足以容纳电量条，已自动隐藏。"));
                    return false;
                }
                int rightAnchor = (snap.HasTrayNotifyRect && snap.TrayNotifyRect.Left > bar.Left + 80 && snap.TrayNotifyRect.Left < bar.Right)
                    ? snap.TrayNotifyRect.Left - GapBeforeNotifyPx
                    : bar.Right - Math.Max(140, bar.Width / 8);
                bool fallbackLeftToRight = ShouldFallbackLeftDockToRight(snap, dockSide);
                bool dockLeft = String.Equals(TaskbarOverlaySettings.NormalizeDockSide(dockSide), "left", StringComparison.Ordinal) && !fallbackLeftToRight;
                if (dockLeft) {
                    int leftAnchor = bar.Left + GapBeforeNotifyPx;
                    if (snap.LeftReservedRightEdgePx.HasValue && snap.LeftReservedRightEdgePx.Value > leftAnchor && snap.LeftReservedRightEdgePx.Value < bar.Right) {
                        leftAnchor = snap.LeftReservedRightEdgePx.Value + GapBetweenPluginsPx;
                    }
                    int rightGuard = Math.Min(rightAnchor, bar.Left + Math.Max(220, (bar.Width * LeftDockRightGuardRatioPercent) / 100));
                    if (snap.AppButtonsLeftEdgePx.HasValue && snap.AppButtonsLeftEdgePx.Value > bar.Left && snap.AppButtonsLeftEdgePx.Value < rightAnchor) {
                        rightGuard = Math.Min(rightGuard, snap.AppButtonsLeftEdgePx.Value - GapBetweenPluginsPx);
                    }
                    safeMinAxis = leftAnchor;
                    maxAllowedAxis = rightGuard - w;
                    if (maxAllowedAxis < safeMinAxis) {
                        failure = Fail("insufficient_space", Localization.T("taskbar.status.left_no_space", "任务栏左侧可用空间不足，已自动隐藏以避免遮挡居中图标。"));
                        return false;
                    }
                } else {
                    safeMinAxis = bar.Left + Math.Max(120, bar.Width / MinLeftGuardRatioDenominator);
                    if (snap.AppButtonsRightEdgePx > safeMinAxis && snap.AppButtonsRightEdgePx < bar.Right) {
                        safeMinAxis = snap.AppButtonsRightEdgePx + GapBetweenPluginsPx;
                    }
                    maxAllowedAxis = rightAnchor - w;
                    if (maxAllowedAxis < safeMinAxis) {
                        failure = Fail("insufficient_space", Localization.T("taskbar.status.notify_left_no_space", "任务栏通知区左侧空间不足，已自动隐藏以避免遮挡图标。"));
                        return false;
                    }
                }
                crossPos = bar.Top + (bar.Height - h) / 2;
            }

            failure = null;
            return true;
        }

        internal static TaskbarOverlayPlacement Evaluate(TaskbarEnvironmentSnapshot snap, Size overlayPhysicalSize, int offsetX, string dockSide = "right") {
            bool isVertical;
            int safeMinAxis, maxAllowedAxis, crossPos;
            TaskbarOverlayPlacement failure;
            if (!TryComputeBounds(snap, overlayPhysicalSize, out isVertical, out safeMinAxis, out maxAllowedAxis, out crossPos, out failure, dockSide)) {
                return failure;
            }

            int span = Math.Max(1, isVertical ? overlayPhysicalSize.Height : overlayPhysicalSize.Width);
            bool fallbackLeftToRight = !isVertical && ShouldFallbackLeftDockToRight(snap, dockSide);
            bool dockLeft = !isVertical && String.Equals(TaskbarOverlaySettings.NormalizeDockSide(dockSide), "left", StringComparison.Ordinal) && !fallbackLeftToRight;
            int pos;
            if (dockLeft) {
                int clampedOffset = Math.Max(0, Math.Min(MaxOffsetX, offsetX));
                pos = Math.Max(safeMinAxis, Math.Min(maxAllowedAxis, safeMinAxis + clampedOffset));
            } else {
                int clampedOffset = Math.Max(MinOffsetX, Math.Min(0, offsetX));
                pos = maxAllowedAxis + clampedOffset;
                pos = Math.Max(safeMinAxis, Math.Min(maxAllowedAxis, pos));
            }

            bool avoided = false;
            if (snap.OccupiedRects != null && snap.OccupiedRects.Count > 0) {
                int maxIters = Math.Max(MaxAvoidanceIterations, snap.OccupiedRects.Count + 1);
                for (int iter = 0; iter < maxIters; iter++) {
                    bool hit = false;
                    for (int i = 0; i < snap.OccupiedRects.Count; i++) {
                        Rectangle occ = snap.OccupiedRects[i];
                        if (occ.Width <= 0 || occ.Height <= 0) continue;
                        int startBound = (isVertical ? occ.Top : occ.Left) - GapBetweenPluginsPx;
                        int endBound = (isVertical ? occ.Bottom : occ.Right) + GapBetweenPluginsPx;
                        if (pos < endBound && (pos + span) > startBound) {
                            pos = dockLeft
                                ? (occ.Right + GapBetweenPluginsPx)
                                : ((isVertical ? occ.Top : occ.Left) - GapBetweenPluginsPx - span);
                            avoided = true;
                            hit = true;
                            break;
                        }
                    }
                    if (!hit || (dockLeft ? pos > maxAllowedAxis : pos < safeMinAxis)) break;
                }
                if (dockLeft ? pos > maxAllowedAxis : pos < safeMinAxis) {
                    return Fail("plugin_conflict", isVertical
                        ? Localization.T("taskbar.status.conflict_side", "检测到侧边任务栏其他插件占用空间且上方余量不足，已自动避让隐藏。")
                        : (dockLeft
                            ? Localization.T("taskbar.status.conflict_left", "检测到任务栏左侧其他插件占用空间且右侧余量不足，已自动避让隐藏。")
                            : Localization.T("taskbar.status.conflict_right", "检测到任务栏其他插件占用空间且左侧余量不足，已自动避让隐藏。")));
                }
            }

            string edgeText = snap.TaskbarEdge == TaskbarEnvironmentProbe.EdgeTop ? Localization.T("taskbar.edge.top", "顶部")
                : snap.TaskbarEdge == TaskbarEnvironmentProbe.EdgeLeft ? Localization.T("taskbar.edge.left", "左侧")
                : snap.TaskbarEdge == TaskbarEnvironmentProbe.EdgeRight ? Localization.T("taskbar.edge.right", "右侧")
                : Localization.T("taskbar.edge.bottom", "底部");
            string anchorText = isVertical ? Localization.T("taskbar.anchor.above_notify", "通知区上方") : (dockLeft ? Localization.T("taskbar.anchor.left_edge", "左侧边缘") : Localization.T("taskbar.anchor.left_of_notify", "通知区左侧"));
            string statusCode = (avoided || fallbackLeftToRight) ? "ready_avoided" : "ready";
            string statusMessage;
            if (fallbackLeftToRight) {
                statusMessage = avoided
                    ? Localization.T("taskbar.status.ready_left_fallback_avoided", "运行正常 · 当前任务栏为左对齐，已自动改在通知区左侧并避让其他插件")
                    : Localization.T("taskbar.status.ready_left_fallback", "运行正常 · 当前任务栏为左对齐，已自动改在通知区左侧显示（任务栏左侧仅居中对齐适用）");
            } else if (snap.IsThirdPartyTaskbar) {
                string screenLabel = snap.IsSecondaryTaskbar ? Localization.T("taskbar.screen.secondary", "副屏") : Localization.T("taskbar.screen.primary", "主屏");
                statusMessage = avoided
                    ? Localization.Format("taskbar.status.ready_third_party_avoided", "运行正常 · 已适配{0}第三方{1}任务栏并避让其他插件", screenLabel, edgeText)
                    : Localization.Format("taskbar.status.ready_third_party", "运行正常 · 已适配{0}第三方{1}任务栏（独立无焦点层）", screenLabel, edgeText);
            } else {
                statusMessage = avoided
                    ? Localization.Format("taskbar.status.ready_avoided", "运行正常 · 已自动避让{0}任务栏其他插件", edgeText)
                    : Localization.Format("taskbar.status.ready", "运行正常 · 已贴合在主屏{0}任务栏{1}（独立无焦点层）", edgeText, anchorText);
            }
            return new TaskbarOverlayPlacement {
                CanDisplay = true,
                StatusCode = statusCode,
                StatusMessage = statusMessage,
                PhysicalLocation = isVertical ? new Point(crossPos, pos) : new Point(pos, crossPos)
            };
        }

        internal const int CrowdRecoveryHysteresisPx = 24;
        internal const int MinVerticalLogicalWidth = 18;

        // Clamps vertical taskbar overlay width safely inside narrow bars (e.g. DisplayFusion 48px vertical @ 200% DPI -> <= 23 logical px).
        internal static int ResolveClampedVerticalLogicalWidth(int requestedLogicalWidth, int taskbarPhysicalWidth, float dpiScale) {
            float safeScale = (Single.IsNaN(dpiScale) || Single.IsInfinity(dpiScale) || dpiScale < 1f) ? 1f : dpiScale;
            int minW = MinVerticalLogicalWidth;
            int req = Math.Max(minW, requestedLogicalWidth);
            if (taskbarPhysicalWidth <= 0) return req;
            int maxPhys = Math.Max(16, taskbarPhysicalWidth - 2);
            int maxLogical = Math.Max(minW, (int)Math.Floor(maxPhys / safeScale));
            int clamped = Math.Min(req, maxLogical);
            while (clamped > minW && LayeredSurface.ComputePhysicalSize(new Size(clamped, 1), safeScale).Width > taskbarPhysicalWidth) {
                clamped--;
            }
            if (LayeredSurface.ComputePhysicalSize(new Size(clamped, 1), safeScale).Width > taskbarPhysicalWidth) {
                clamped = Math.Max(12, (int)Math.Floor(taskbarPhysicalWidth / safeScale));
            }
            return clamped;
        }

        internal static TaskbarOverlayPlacement EvaluateFittingItems(
            TaskbarEnvironmentSnapshot snap,
            List<TaskbarOverlayRenderer.Item> allItems,
            bool showIcons,
            bool vertical,
            float taskbarLogicalThickness,
            float dpiScale,
            int offsetX,
            out List<TaskbarOverlayRenderer.Item> fittedItems,
            out Size logicalSize,
            out Size physicalSize) {
            return EvaluateFittingItems(snap, allItems, showIcons, vertical, taskbarLogicalThickness, dpiScale, offsetX, "standard", out fittedItems, out logicalSize, out physicalSize);
        }

        internal static TaskbarOverlayPlacement EvaluateFittingItems(
            TaskbarEnvironmentSnapshot snap,
            List<TaskbarOverlayRenderer.Item> allItems,
            bool showIcons,
            bool vertical,
            float taskbarLogicalThickness,
            float dpiScale,
            int offsetX,
            string layoutMode,
            out List<TaskbarOverlayRenderer.Item> fittedItems,
            out Size logicalSize,
            out Size physicalSize,
            string dockSide = "right",
            string style = "native") {
            fittedItems = allItems != null ? new List<TaskbarOverlayRenderer.Item>(allItems) : new List<TaskbarOverlayRenderer.Item>();
            float safeScale = (Single.IsNaN(dpiScale) || Single.IsInfinity(dpiScale) || dpiScale < 1f) ? 1f : dpiScale;
            while (true) {
                logicalSize = TaskbarOverlayRenderer.ComputeLogicalSize(fittedItems, showIcons, vertical, taskbarLogicalThickness, layoutMode, style);
                physicalSize = LayeredSurface.ComputePhysicalSize(logicalSize, safeScale);
                if (vertical && snap != null && snap.TaskbarRect.Width > 0 && physicalSize.Width > snap.TaskbarRect.Width - 2) {
                    int clampedLogicalW = ResolveClampedVerticalLogicalWidth(logicalSize.Width, snap.TaskbarRect.Width, safeScale);
                    logicalSize = new Size(clampedLogicalW, logicalSize.Height);
                    physicalSize = LayeredSurface.ComputePhysicalSize(logicalSize, safeScale);
                }
                var placement = Evaluate(snap, physicalSize, offsetX, dockSide);
                if (placement.CanDisplay) {
                    if (allItems != null && fittedItems.Count < allItems.Count) {
                        placement.StatusMessage = (placement.StatusMessage ?? "") + Localization.Format("taskbar.status.trimmed_suffix", "（任务栏空间有限，已自动展示前 {0} / {1} 台）", fittedItems.Count, allItems.Count);
                    }
                    placement.EffectiveLayoutMode = layoutMode ?? "standard";
                    return placement;
                }
                if (fittedItems.Count <= 1 || (placement.StatusCode != "insufficient_space" && placement.StatusCode != "plugin_conflict")) {
                    placement.EffectiveLayoutMode = layoutMode ?? "standard";
                    return placement;
                }
                fittedItems.RemoveAt(fittedItems.Count - 1);
            }
        }

        // Graded crowding fallback (Wave A3):
        // Normal -> StackedNarrow (icon above percent, ~half width) -> RingCompact (micro-ring) -> HiddenTrayFallback (auto-restore tray icon).
        // Applies +CrowdRecoveryHysteresisPx recovery margin before upgrading back to a wider tier to prevent flicker.
        internal static TaskbarOverlayPlacement EvaluateWithCrowdFallback(
            TaskbarEnvironmentSnapshot snap,
            List<TaskbarOverlayRenderer.Item> allItems,
            bool showIcons,
            bool vertical,
            float taskbarLogicalThickness,
            float dpiScale,
            int offsetX,
            string desiredLayoutMode,
            string desiredStyle,
            bool autoCrowdFallback,
            TaskbarCrowdTier previousTier,
            out List<TaskbarOverlayRenderer.Item> fittedItems,
            out Size logicalSize,
            out Size physicalSize,
            out string effectiveLayoutMode,
            out string effectiveStyle,
            out TaskbarCrowdTier crowdTier,
            string dockSide = "right") {
            string normLayout = TaskbarOverlaySettings.NormalizeLayoutMode(desiredLayoutMode);
            string normStyle = MicroAnimationEngine.NormalizeStyle(desiredStyle);
            string normDockSide = TaskbarOverlaySettings.NormalizeDockSide(dockSide);
            effectiveLayoutMode = normLayout;
            effectiveStyle = normStyle;
            crowdTier = TaskbarCrowdTier.Normal;
            float safeScale = (Single.IsNaN(dpiScale) || Single.IsInfinity(dpiScale) || dpiScale < 1f) ? 1f : dpiScale;

            if (!autoCrowdFallback || vertical) {
                var direct = EvaluateFittingItems(snap, allItems, showIcons, vertical, taskbarLogicalThickness, safeScale, offsetX, normLayout, out fittedItems, out logicalSize, out physicalSize, normDockSide, normStyle);
                direct.CrowdTier = direct.CanDisplay ? TaskbarCrowdTier.Normal : TaskbarCrowdTier.HiddenTrayFallback;
                direct.EffectiveLayoutMode = normLayout;
                direct.EffectiveStyle = normStyle;
                crowdTier = direct.CrowdTier;
                return direct;
            }

            // Tier 0: Try desired layout with ALL items (with recovery buffer if previously degraded).
            var fullItems = allItems != null ? new List<TaskbarOverlayRenderer.Item>(allItems) : new List<TaskbarOverlayRenderer.Item>();
            Size normalLogical = TaskbarOverlayRenderer.ComputeLogicalSize(fullItems, showIcons, false, taskbarLogicalThickness, normLayout, normStyle);
            Size normalPhys = LayeredSurface.ComputePhysicalSize(normalLogical, safeScale);
            Size normalProbePhys = previousTier > TaskbarCrowdTier.Normal
                ? new Size(normalPhys.Width + CrowdRecoveryHysteresisPx, normalPhys.Height)
                : normalPhys;
            var p0 = Evaluate(snap, normalProbePhys, offsetX, normDockSide);
            if (p0.CanDisplay) {
                var exact0 = previousTier > TaskbarCrowdTier.Normal ? Evaluate(snap, normalPhys, offsetX, normDockSide) : p0;
                if (exact0.CanDisplay) {
                    fittedItems = fullItems;
                    logicalSize = normalLogical;
                    physicalSize = normalPhys;
                    exact0.CrowdTier = TaskbarCrowdTier.Normal;
                    exact0.EffectiveLayoutMode = normLayout;
                    exact0.EffectiveStyle = normStyle;
                    return exact0;
                }
            }
            // Non-space failures (auto-hide, fullscreen, missing shell) degrade directly without crowd tiers.
            if (p0.StatusCode != "insufficient_space" && p0.StatusCode != "plugin_conflict") {
                fittedItems = fullItems;
                logicalSize = normalLogical;
                physicalSize = normalPhys;
                p0.CrowdTier = TaskbarCrowdTier.HiddenTrayFallback;
                p0.EffectiveLayoutMode = normLayout;
                p0.EffectiveStyle = normStyle;
                crowdTier = TaskbarCrowdTier.HiddenTrayFallback;
                return p0;
            }

            // Tier 1: StackedNarrow (icon over percentage, ~half horizontal width) with all items first.
            Size stackedLogical = TaskbarOverlayRenderer.ComputeLogicalSize(fullItems, showIcons, false, taskbarLogicalThickness, "stacked");
            Size stackedPhys = LayeredSurface.ComputePhysicalSize(stackedLogical, safeScale);
            Size stackedProbePhys = previousTier > TaskbarCrowdTier.StackedNarrow
                ? new Size(stackedPhys.Width + CrowdRecoveryHysteresisPx, stackedPhys.Height)
                : stackedPhys;
            var p1 = Evaluate(snap, stackedProbePhys, offsetX, normDockSide);
            if (p1.CanDisplay) {
                var exact1 = previousTier > TaskbarCrowdTier.StackedNarrow ? Evaluate(snap, stackedPhys, offsetX, normDockSide) : p1;
                if (exact1.CanDisplay) {
                    fittedItems = fullItems;
                    logicalSize = stackedLogical;
                    physicalSize = stackedPhys;
                    effectiveLayoutMode = "stacked";
                    effectiveStyle = normStyle;
                    crowdTier = TaskbarCrowdTier.StackedNarrow;
                    exact1.StatusCode = "ready_crowded_stacked";
                    exact1.StatusMessage = Localization.T("taskbar.status.crowded_stacked", "任务栏较拥挤 · 已自动退避为上下窄版（空间空出后自动恢复）");
                    exact1.CrowdTier = crowdTier;
                    exact1.EffectiveLayoutMode = effectiveLayoutMode;
                    exact1.EffectiveStyle = effectiveStyle;
                    return exact1;
                }
            }

            // Tier 2: RingCompact (ultra-compact micro-ring, trimming items down to 1 if needed).
            var ringItems = new List<TaskbarOverlayRenderer.Item>(fullItems);
            while (ringItems.Count >= 1) {
                Size ringLogical = TaskbarOverlayRenderer.ComputeLogicalSize(ringItems, showIcons, false, taskbarLogicalThickness, "ring_compact");
                Size ringPhys = LayeredSurface.ComputePhysicalSize(ringLogical, safeScale);
                Size ringProbePhys = previousTier > TaskbarCrowdTier.RingCompact
                    ? new Size(ringPhys.Width + CrowdRecoveryHysteresisPx, ringPhys.Height)
                    : ringPhys;
                var p2 = Evaluate(snap, ringProbePhys, offsetX, normDockSide);
                if (p2.CanDisplay) {
                    var exact2 = previousTier > TaskbarCrowdTier.RingCompact ? Evaluate(snap, ringPhys, offsetX, normDockSide) : p2;
                    if (exact2.CanDisplay) {
                        fittedItems = ringItems;
                        logicalSize = ringLogical;
                        physicalSize = ringPhys;
                        effectiveLayoutMode = "ring_compact";
                        effectiveStyle = "ring";
                        crowdTier = TaskbarCrowdTier.RingCompact;
                        exact2.StatusCode = "ready_crowded_compact";
                        exact2.StatusMessage = Localization.T("taskbar.status.crowded_compact", "任务栏拥挤 · 已自动退避为极简微环") + (ringItems.Count < fullItems.Count ? Localization.Format("taskbar.status.crowded_compact_trimmed", "（显示前 {0} / {1} 台）", ringItems.Count, fullItems.Count) : "");
                        exact2.CrowdTier = crowdTier;
                        exact2.EffectiveLayoutMode = effectiveLayoutMode;
                        exact2.EffectiveStyle = effectiveStyle;
                        return exact2;
                    }
                }
                if (ringItems.Count <= 1) break;
                ringItems.RemoveAt(ringItems.Count - 1);
            }

            // Tier 3: Crowded hidden -> hide overlay on this screen and fall back to tray icon; auto-recovers once space frees up.
            fittedItems = new List<TaskbarOverlayRenderer.Item>();
            logicalSize = normalLogical;
            physicalSize = normalPhys;
            effectiveLayoutMode = normLayout;
            effectiveStyle = normStyle;
            crowdTier = TaskbarCrowdTier.HiddenTrayFallback;
            return new TaskbarOverlayPlacement {
                CanDisplay = false,
                StatusCode = "crowded_hidden",
                StatusMessage = Localization.T("taskbar.status.crowded_hidden", "任务栏应用图标较拥挤，电量浮层已自动隐藏并回落托盘通知区图标（空间空出后自动恢复）。"),
                PhysicalLocation = Point.Empty,
                CrowdTier = TaskbarCrowdTier.HiddenTrayFallback,
                EffectiveLayoutMode = normLayout,
                EffectiveStyle = normStyle
            };
        }

        static TaskbarOverlayPlacement Fail(string code, string msg) {
            return new TaskbarOverlayPlacement { CanDisplay = false, StatusCode = code, StatusMessage = msg, PhysicalLocation = Point.Empty };
        }
    }

    internal static class TaskbarOverlayRenderer {
        internal sealed class Item {
            internal string Id;
            internal string Name;
            internal string Kind;
            internal int? Percent;
            internal bool Fresh;
            internal bool Charging;
            internal bool WiredCharging;
            internal bool Low;
            internal int WarningThreshold = 20;
            internal int CriticalThreshold = 15;
            internal WirelessBudsInfo Buds;
            internal bool IsMonitor;
            internal string ValueText;
        }

        internal static List<Item> CollectItems(TrayContext owner, int maxDevices) {
            var pref = DeviceSettings.Current;
            bool hideOffline = pref == null || pref.TaskbarOverlay == null || pref.TaskbarOverlay.HideOfflineDevices;
            return CollectItems(owner, maxDevices, hideOffline);
        }

        internal static List<Item> CollectItems(TrayContext owner, int maxDevices, bool hideOfflineDevices, IList<string> customOrder = null, bool includeMonitors = false) {
            var list = new List<Item>();
            if (owner == null) return list;
            int limit = Math.Max(1, Math.Min(TaskbarOverlaySettings.MaxAllowedDevices, maxDevices));
            var pref = DeviceSettings.Current;
            var layout = WirelessLayout.Build(owner, 0, 100000, false);
            var orderedCards = new List<WirelessCard>(layout.All);
            if (customOrder != null && customOrder.Count > 0) {
                var reordered = new List<WirelessCard>(orderedCards.Count);
                var used = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < customOrder.Count; i++) {
                    string cid = customOrder[i];
                    var found = orderedCards.Find(delegate(WirelessCard c) { return c != null && String.Equals(c.Id, cid, StringComparison.Ordinal); });
                    if (found != null && used.Add(found.Id)) reordered.Add(found);
                }
                for (int i = 0; i < orderedCards.Count; i++) {
                    var c = orderedCards[i];
                    if (c != null && used.Add(c.Id)) reordered.Add(c);
                }
                orderedCards = reordered;
            }
            bool prioritizeLowest = (pref != null && pref.TaskbarOverlay != null && pref.TaskbarOverlay.PrioritizeLowestBattery) ||
                ((customOrder == null || customOrder.Count == 0) && pref != null && String.Equals(pref.DeviceSortMode, "urgent", StringComparison.OrdinalIgnoreCase));
            // When HideOfflineDevices is disabled (#3506), backfill recently cached devices
            // that aged out of WirelessDevices (e.g. beyond backend ASLEEP_KEEP=300s) so
            // they stay pinned on the taskbar labeled "休眠" until manually hidden.
            if (!hideOfflineDevices) {
                var hiddenSet = new HashSet<string>(
                    pref != null && pref.HiddenDeviceIds != null ? pref.HiddenDeviceIds : new List<string>(),
                    StringComparer.Ordinal);
                var seenIds = new HashSet<string>(StringComparer.Ordinal);
                var pairPrimaryBySecondary = new Dictionary<string, DeviceMergePair>(StringComparer.Ordinal);
                if (pref != null && pref.ManualMergedPairs != null) {
                    foreach (var pair in pref.ManualMergedPairs) {
                        if (pair == null || String.IsNullOrEmpty(pair.PrimaryId) || String.IsNullOrEmpty(pair.SecondaryId) ||
                            String.Equals(pair.PrimaryId, pair.SecondaryId, StringComparison.Ordinal)) continue;
                        pairPrimaryBySecondary[pair.SecondaryId] = pair;
                    }
                }
                foreach (var c in orderedCards) {
                    if (c == null || c.Id == "empty" || c.AudioOnly || c.ShowcaseAudio || AudioBindings.IsShowcaseDeviceKey(c.Id)) continue;
                    if (!String.IsNullOrEmpty(c.Id)) seenIds.Add(c.Id);
                    if (!String.IsNullOrEmpty(c.MergedPartnerId)) seenIds.Add(c.MergedPartnerId);
                    if (pref != null && pref.ManualMergedPairs != null) {
                        foreach (var pair in pref.ManualMergedPairs) {
                            if (pair == null || String.IsNullOrEmpty(pair.PrimaryId) || String.IsNullOrEmpty(pair.SecondaryId)) continue;
                            if (String.Equals(c.Id, pair.PrimaryId, StringComparison.Ordinal)) seenIds.Add(pair.SecondaryId);
                            else if (String.Equals(c.Id, pair.SecondaryId, StringComparison.Ordinal)) seenIds.Add(pair.PrimaryId);
                        }
                    }
                }
                var cachedList = owner.SnapshotCachedWirelessDevices();
                var backfilled = new List<WirelessCard>();
                foreach (var cached in cachedList) {
                    if (cached == null || String.IsNullOrEmpty(cached.Id) || !cached.Percent.HasValue) continue;
                    string targetId = cached.Id;
                    string displayName = !String.IsNullOrWhiteSpace(cached.Name) ? cached.Name : Localization.T("taskbar.renderer.wireless_device", "无线设备");
                    string alias;
                    DeviceMergePair mergedPair;
                    if (pairPrimaryBySecondary.TryGetValue(cached.Id, out mergedPair)) {
                        targetId = mergedPair.PrimaryId;
                        if (hiddenSet.Contains(cached.Id) || hiddenSet.Contains(targetId)) continue;
                        if (seenIds.Contains(cached.Id) || seenIds.Contains(targetId)) continue;
                        if (pref != null && pref.DeviceAliases != null && pref.DeviceAliases.TryGetValue(targetId, out alias) && !String.IsNullOrWhiteSpace(alias)) {
                            displayName = alias;
                        } else if (!String.IsNullOrWhiteSpace(mergedPair.PrimaryName)) {
                            displayName = mergedPair.PrimaryName;
                        }
                        seenIds.Add(cached.Id);
                        seenIds.Add(targetId);
                    } else {
                        if (hiddenSet.Contains(targetId) || seenIds.Contains(targetId)) continue;
                        if (pref != null && pref.DeviceAliases != null && pref.DeviceAliases.TryGetValue(targetId, out alias) && !String.IsNullOrWhiteSpace(alias)) {
                            displayName = alias;
                        }
                        seenIds.Add(targetId);
                    }
                    backfilled.Add(new WirelessCard {
                        Id = targetId,
                        Name = displayName,
                        Kind = String.IsNullOrWhiteSpace(cached.Kind) ? "device" : cached.Kind,
                        Device = cached,
                        Buds = cached.Buds,
                        Battery = new BatteryView {
                            Name = displayName,
                            Percent = cached.Percent,
                            Fresh = false,
                            Charging = false,
                            WiredCharging = false,
                            ConfirmedAt = cached.ConfirmedTime,
                            Approximate = cached.Approximate,
                            Unconfirmed = cached.Unconfirmed,
                            SystemProvided = cached.SourceQuality == "system_property"
                        }
                    });
                }
                if (backfilled.Count > 0) {
                    orderedCards.AddRange(backfilled);
                    // Re-apply explicit customOrder or DeviceOrder only for backfilled cards,
                    // keeping active layout.All cards ahead of unordered cached cards so
                    // offline cached devices never evict online devices from maxDevices slots.
                    IList<string> explicitOrder = (customOrder != null && customOrder.Count > 0)
                        ? customOrder
                        : (pref != null && pref.DeviceOrder != null && pref.DeviceOrder.Count > 0 ? (IList<string>)pref.DeviceOrder : null);
                    if (explicitOrder != null) {
                        var activeSet = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var c in layout.All) {
                            if (c != null && !String.IsNullOrEmpty(c.Id)) activeSet.Add(c.Id);
                        }
                        var reordered = new List<WirelessCard>(orderedCards.Count);
                        var used = new HashSet<string>(StringComparer.Ordinal);
                        for (int i = 0; i < explicitOrder.Count; i++) {
                            string cid = explicitOrder[i];
                            var found = orderedCards.Find(delegate(WirelessCard c) { return c != null && String.Equals(c.Id, cid, StringComparison.Ordinal); });
                            if (found != null && used.Add(found.Id)) reordered.Add(found);
                        }
                        // Unordered active cards before unordered cached cards
                        foreach (var c in orderedCards) {
                            if (c != null && activeSet.Contains(c.Id) && used.Add(c.Id)) reordered.Add(c);
                        }
                        foreach (var c in orderedCards) {
                            if (c != null && used.Add(c.Id)) reordered.Add(c);
                        }
                        orderedCards = reordered;
                    }
                }
            }
            foreach (var card in orderedCards) {
                if (card == null || card.Id == "empty" || card.AudioOnly || card.ShowcaseAudio || AudioBindings.IsShowcaseDeviceKey(card.Id)) continue;
                var bv = card.Battery;
                bool fresh = bv != null && bv.Fresh;
                if (hideOfflineDevices && !fresh) continue;
                int warnThresh = pref != null ? pref.EffectiveWarningThreshold(card.Id) : 20;
                int critThresh = pref != null ? pref.EffectiveCriticalThreshold(card.Id) : 10;
                if (bv != null && bv.Approximate && !bv.ExternalChargeSpike && warnThresh < 34) warnThresh = 34;
                list.Add(new Item {
                    Id = card.Id,
                    Name = card.Name ?? Localization.T("taskbar.renderer.device", "设备"),
                    Kind = pref != null ? pref.ResolveDisplayKind(card.Id, card.Kind ?? "device") : (card.Kind ?? "device"),
                    Percent = bv != null ? bv.Percent : (int?)null,
                    Fresh = fresh,
                    Charging = fresh && bv.Charging,
                    WiredCharging = fresh && bv.Charging && bv.WiredCharging,
                    Low = ThemePalette.IsLow(bv, pref != null ? pref.EffectiveWarningThreshold(card.Id) : 20),
                    WarningThreshold = warnThresh,
                    CriticalThreshold = critThresh,
                    Buds = card.Buds ?? (card.Device != null ? card.Device.Buds : null)
                });
                if (!prioritizeLowest && list.Count >= limit) break;
            }
            if (prioritizeLowest && list.Count > 1) {
                var indexed = new List<KeyValuePair<int, Item>>(list.Count);
                for (int i = 0; i < list.Count; i++) indexed.Add(new KeyValuePair<int, Item>(i, list[i]));
                indexed.Sort(delegate(KeyValuePair<int, Item> a, KeyValuePair<int, Item> b) {
                    int tierA = a.Value.Fresh && a.Value.Percent.HasValue ? (a.Value.Charging ? 1 : 0) : (a.Value.Fresh ? 2 : 3);
                    int tierB = b.Value.Fresh && b.Value.Percent.HasValue ? (b.Value.Charging ? 1 : 0) : (b.Value.Fresh ? 2 : 3);
                    int cmp = tierA.CompareTo(tierB);
                    if (cmp != 0) return cmp;
                    int pctA = a.Value.Percent.HasValue ? a.Value.Percent.Value : int.MaxValue;
                    int pctB = b.Value.Percent.HasValue ? b.Value.Percent.Value : int.MaxValue;
                    cmp = pctA.CompareTo(pctB);
                    if (cmp != 0) return cmp;
                    return a.Key.CompareTo(b.Key);
                });
                list.Clear();
                int keep = Math.Min(limit, indexed.Count);
                for (int i = 0; i < keep; i++) list.Add(indexed[i].Value);
            } else if (list.Count > limit) {
                list.RemoveRange(limit, list.Count - limit);
            }
            if (includeMonitors) {
                AppendMonitorItems(list, pref != null ? pref.TaskbarOverlay : null);
            }
            return list;
        }

        // 在设备条目末尾追加只读系统监控条目（不计入 MaxDevices，空间拥挤时优先被裁减）。
        internal static void AppendMonitorItems(List<Item> list, TaskbarOverlaySettings cfg) {
            if (list == null) return;
            bool showNet = cfg != null && cfg.Enabled && cfg.ShowNetworkSpeed;
            bool showDisk = cfg != null && cfg.Enabled && cfg.ShowDiskRead;
            SystemMonitorSampler.SetEnabled(showNet, showDisk);
            if (!showNet && !showDisk) return;
            if (showNet && SystemMonitorSampler.NetworkAvailable) {
                list.Add(new Item {
                    Id = "monitor_net",
                    Name = Localization.T("taskbar.renderer.net_speed", "网速"),
                    Kind = "monitor",
                    ValueText = "↓" + SystemMonitorSampler.FormatRate(SystemMonitorSampler.NetworkDownBytesPerSecond)
                        + "\n↑" + SystemMonitorSampler.FormatRate(SystemMonitorSampler.NetworkUpBytesPerSecond),
                    IsMonitor = true,
                    Fresh = true
                });
            }
            if (showDisk && SystemMonitorSampler.DiskAvailable) {
                list.Add(new Item {
                    Id = "monitor_disk_read",
                    Name = Localization.T("taskbar.renderer.disk_read", "硬盘读"),
                    Kind = "monitor",
                    ValueText = SystemMonitorSampler.FormatRate(SystemMonitorSampler.DiskReadBytesPerSecond),
                    IsMonitor = true,
                    Fresh = true
                });
            }
        }

        internal static bool IsNetworkMonitor(string id) {
            return String.Equals(id, "monitor_net", StringComparison.Ordinal);
        }

        internal static float NetworkMonitorWidth(float itemBaseW, bool showIcons, bool stacked, bool ringCompact) {
            bool large = VisualDesign.LargeFont;
            float w = ringCompact ? 46f : (stacked ? 52f : (large ? (showIcons ? 92f : 88f) : (showIcons ? 82f : 78f)));
            return Math.Max(itemBaseW, w);
        }

        internal static float MonitorItemWidth(string id, float itemBaseW, bool showIcons, bool stacked, bool ringCompact) {
            if (IsNetworkMonitor(id)) return NetworkMonitorWidth(itemBaseW, showIcons, stacked, ringCompact);
            if (ringCompact || stacked) return itemBaseW;
            bool large = VisualDesign.LargeFont;
            float w = large ? (showIcons ? 82f : 78f) : (showIcons ? 74f : 70f);
            return Math.Max(itemBaseW, w);
        }

        internal static string[] MonitorValueLines(string valueText) {
            string raw = valueText ?? "--";
            if (raw.Length == 0) return new[] { "--" };
            return raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        }

        internal static string MonitorValueCompact(string valueText) {
            string raw = (valueText ?? "--").Replace("\r", "").Replace("\n", " ");
            return raw.Replace("/s", "");
        }

        internal static void PaintMonitorStandard(Graphics g, string name, string valueText, RectangleF rect, Color lblFg, Color valFg, Color scrimColor, bool needsScrim) {
            if (g == null || rect.Width < 4f || rect.Height < 4f) return;
            bool large = VisualDesign.LargeFont;
            string title = name ?? "";
            string[] lines = MonitorValueLines(valueText);
            float titleFont = large ? 9.6f : 9.0f;
            float titleW = title.Length >= 3 ? (large ? 32f : 29f) : (large ? 22f : 20f);
            titleW = Math.Min(titleW, Math.Max(8f, rect.Width * 0.42f));
            float valX = rect.X + titleW + 3f;
            float valW = Math.Max(6f, rect.Width - titleW - 3f);
            var lblRect = new RectangleF(rect.X, rect.Y, titleW, rect.Height);
            if (needsScrim) CompactRenderer.DrawLabel(g, title, new RectangleF(lblRect.X, lblRect.Y + 0.7f, lblRect.Width, lblRect.Height), titleFont, false, scrimColor, StringAlignment.Near, StringTrimming.None);
            CompactRenderer.DrawLabel(g, title, lblRect, titleFont, false, lblFg, StringAlignment.Near, StringTrimming.None);
            if (lines.Length <= 1) {
                string v = lines.Length == 0 ? "--" : lines[0];
                float vf = large
                    ? (v.Length >= 9 ? 9.6f : (v.Length >= 6 ? 10.4f : 11.2f))
                    : (v.Length >= 9 ? 9.0f : (v.Length >= 6 ? 9.8f : 10.6f));
                var vr = new RectangleF(valX, rect.Y, valW, rect.Height);
                if (needsScrim) CompactRenderer.DrawLabel(g, v, new RectangleF(vr.X, vr.Y + 0.7f, vr.Width, vr.Height), vf, true, scrimColor, StringAlignment.Near, StringTrimming.None);
                CompactRenderer.DrawLabel(g, v, vr, vf, true, valFg, StringAlignment.Near, StringTrimming.None);
            } else {
                float lineH = (rect.Height - 2f) / lines.Length;
                for (int i = 0; i < lines.Length; i++) {
                    string v = lines[i];
                    if (String.IsNullOrEmpty(v)) continue;
                    float vf = large
                        ? (v.Length >= 9 ? 9.0f : (v.Length >= 6 ? 9.8f : 10.4f))
                        : (v.Length >= 9 ? 8.4f : (v.Length >= 6 ? 9.2f : 9.8f));
                    var vr = new RectangleF(valX, rect.Y + 1f + i * lineH, valW, lineH);
                    if (needsScrim) CompactRenderer.DrawLabel(g, v, new RectangleF(vr.X, vr.Y + 0.6f, vr.Width, vr.Height), vf, true, scrimColor, StringAlignment.Near, StringTrimming.None);
                    CompactRenderer.DrawLabel(g, v, vr, vf, true, valFg, StringAlignment.Near, StringTrimming.None);
                }
            }
        }

        internal static Size ComputeLogicalSize(List<Item> items, bool showIcons) {
            return ComputeLogicalSize(items, showIcons, false, 56f, "standard");
        }

        internal static Size ComputeLogicalSize(List<Item> items, bool showIcons, bool vertical, float taskbarLogicalThickness, string layoutMode = "standard", string style = null) {
            if (Single.IsNaN(taskbarLogicalThickness) || Single.IsInfinity(taskbarLogicalThickness) || taskbarLogicalThickness <= 0f) taskbarLogicalThickness = 56f;
            int count = items == null || items.Count == 0 ? 1 : items.Count;
            if (vertical) {
                int minVerticalW = TaskbarOverlayEvaluator.MinVerticalLogicalWidth;
                int maxAllowed = Math.Max(minVerticalW, (int)Math.Floor(taskbarLogicalThickness) - 2);
                int preferred = (int)Math.Floor(taskbarLogicalThickness) - (taskbarLogicalThickness < 32f ? 2 : 6);
                int width = Math.Min(64, Math.Max(minVerticalW, Math.Min(maxAllowed, preferred)));
                if (width > maxAllowed) width = maxAllowed;
                int itemH = showIcons ? 42 : 26;
                int padY = 6;
                int gap = 4;
                int height = padY * 2 + count * itemH + Math.Max(0, count - 1) * gap;
                return new Size(width, height);
            }
            if (String.Equals(layoutMode, "ring_compact", StringComparison.OrdinalIgnoreCase)) {
                int itemW = 28;
                int padX = 5;
                int hGap = 3;
                int ringSumW = 0;
                if (items != null && items.Count > 0) {
                    for (int i = 0; i < items.Count; i++) {
                        int w = items[i] != null && items[i].IsMonitor
                            ? (int)Math.Ceiling(MonitorItemWidth(items[i].Id, itemW, showIcons, false, true))
                            : itemW;
                        ringSumW += w;
                    }
                } else ringSumW = itemW;
                int totalW = padX * 2 + ringSumW + Math.Max(0, count - 1) * hGap;
                return new Size(totalW, 28);
            }
            if (String.Equals(layoutMode, "stacked", StringComparison.OrdinalIgnoreCase)) {
                int itemW = 34;
                int padX = 6;
                int hGap = 4;
                int stackedSumW = 0;
                if (items != null && items.Count > 0) {
                    for (int i = 0; i < items.Count; i++) {
                        int w = items[i] != null && items[i].IsMonitor
                            ? (int)Math.Ceiling(MonitorItemWidth(items[i].Id, itemW, showIcons, true, false))
                            : itemW;
                        stackedSumW += w;
                    }
                } else stackedSumW = itemW;
                int totalW = padX * 2 + stackedSumW + Math.Max(0, count - 1) * hGap;
                return new Size(totalW, 30);
            }
            int stdItemW = showIcons ? 66 : 46;
            int stdPadX = 8;
            if (!String.IsNullOrEmpty(style)) {
                string normStyle = MicroAnimationEngine.NormalizeStyle(style);
                stdItemW = showIcons
                    ? (normStyle == "ring" ? 66 : (normStyle == "matrix" ? 72 : 68))
                    : (normStyle == "matrix" ? 50 : 48);
                stdPadX = normStyle == "ring" ? 11 : 9;
            }
            int stdGap = 6;
            string ebMode = DeviceSettings.Current != null && DeviceSettings.Current.TaskbarOverlay != null
                ? TaskbarOverlaySettings.NormalizeEarbudsDisplayMode(DeviceSettings.Current.TaskbarOverlay.EarbudsDisplayMode)
                : "inline";
            int sumW = 0;
            if (items != null && items.Count > 0) {
                for (int i = 0; i < items.Count; i++) {
                    var it = items[i];
                    bool isInlineBuds = it != null && it.Fresh && it.Kind == "earbuds" && it.Buds != null && it.Buds.HasAnyReading && ebMode == "inline";
                    sumW += it != null && it.IsMonitor
                        ? (int)Math.Ceiling(MonitorItemWidth(it.Id, stdItemW, showIcons, false, false))
                        : (isInlineBuds ? (showIcons ? 84 : 66) : stdItemW);
                }
            } else {
                sumW = stdItemW;
            }
            int stdTotalW = stdPadX * 2 + sumW + Math.Max(0, count - 1) * stdGap;
            return new Size(stdTotalW, 28);
        }

        internal static void Paint(Graphics g, SizeF size, List<Item> items, bool showIcons, ThemePalette palette, bool dark) {
            Paint(g, size, items, showIcons, palette, dark, false, null, "card", 100, "tricolor");
        }

        internal static void Paint(Graphics g, SizeF size, List<Item> items, bool showIcons, ThemePalette palette, bool dark, bool vertical) {
            Paint(g, size, items, showIcons, palette, dark, vertical, null, "card", 100, "tricolor");
        }

        // Aligns a 1px hairline border rect to physical pixel centers (0.5px device offset)
        // so 125%/150%/175% fractional DPI scaling produces crisp single-pixel edges without blurring.
        internal static RectangleF AlignHairlineRectForDpi(SizeF logicalSize, float dpiScale) {
            float s = (Single.IsNaN(dpiScale) || Single.IsInfinity(dpiScale) || dpiScale <= 0f) ? 1f : dpiScale;
            float physW = (float)Math.Round(logicalSize.Width * s);
            float physH = (float)Math.Round(logicalSize.Height * s);
            float x = 0.5f / s;
            float y = 0.5f / s;
            float w = Math.Max(1f / s, (physW - 1f) / s);
            float h = Math.Max(1f / s, (physH - 1f) / s);
            return new RectangleF(x, y, w, h);
        }

        // Dual-channel charging semantics: emerald lightning bolt indicates active charge while
        // the numeric readout preserves real battery level color (warm amber when low, bright white
        // or deep charcoal when normal) instead of painting low-battery digits solid emerald green.
        internal static void ResolveChargingDisplayColors(
            int? percent,
            bool fresh,
            bool charging,
            string semanticMode,
            MicroAnimPalette pal,
            bool dark,
            int warningThreshold,
            int criticalThreshold,
            out Color boltColor,
            out Color textColor,
            out Color barColor) {
            if (VisualDesign.HighContrast) {
                boltColor = SystemColors.WindowText;
                textColor = SystemColors.WindowText;
                barColor = SystemColors.WindowText;
                return;
            }
            var baseSem = MicroAnimationEngine.ResolveSemantics(percent, fresh, charging, semanticMode, pal, dark, warningThreshold, criticalThreshold);
            boltColor = charging ? pal.Charge : baseSem.Gauge;
            if (!charging || !fresh || !percent.HasValue) {
                textColor = baseSem.Text;
                barColor = baseSem.Gauge;
                return;
            }
            int pct = percent.Value;
            int effWarn = Math.Max(1, Math.Min(99, warningThreshold));
            if (pct <= effWarn) {
                // Low-battery while charging: emerald bolt + warm amber digits so low charge stays unmistakable
                textColor = pal.Warn;
                barColor = pal.Warn;
            } else {
                // Normal battery while charging: emerald bolt + crisp neutral foreground (bright white / deep charcoal)
                textColor = pal.Foreground;
                barColor = pal.Charge;
            }
        }

        internal static void Paint(Graphics g, SizeF size, List<Item> items, bool showIcons, ThemePalette palette, bool dark, bool vertical, BackdropSample backdrop, string surfaceMode, int opacityPercent, string semanticColorMode, string customBgHex = null, string customTextHex = null, string offlineDisplayMode = "sleep_label", string style = "native", bool? useStudioShell = null) {
            if (g == null || Single.IsNaN(size.Width) || Single.IsNaN(size.Height) || Single.IsInfinity(size.Width) || Single.IsInfinity(size.Height) || size.Width < 10f || size.Height < 4f) return;
            float effectiveDpiScale = 1f;
            using (var mat = g.Transform) {
                float sx = mat.Elements[0];
                if (!Single.IsNaN(sx) && !Single.IsInfinity(sx) && sx > 0.25f) effectiveDpiScale = sx;
            }
            var pill = AlignHairlineRectForDpi(size, effectiveDpiScale);
            BackdropSample effectiveBackdrop = backdrop ?? BackdropColorSampler.FromSolidColor(dark ? Color.FromArgb(24, 25, 29) : Color.FromArgb(246, 247, 249));
            SurfaceBlendColors blend = BackdropColorSampler.ComputeBlendedPlate(effectiveBackdrop, surfaceMode, opacityPercent, VisualDesign.HighContrast, customBgHex);
            var curPref = DeviceSettings.Current;
            bool effStudioShell = useStudioShell.HasValue ? useStudioShell.Value : (curPref == null || curPref.TaskbarOverlay == null || curPref.TaskbarOverlay.UseStudioShell);
            bool shell = UiV2Assets.Shared.TryDrawShell(g, pill, vertical ? "strip" : style == "ring" ? "rings" : "bar",
                vertical, SupporterBadgeVerifier.ResolveActive(curPref), surfaceMode, opacityPercent, customBgHex, customTextHex, effStudioShell);
            bool effectiveDark = shell || !blend.DarkInk;
            var flatPal = MicroAnimPalette.For(effectiveDark);
            string semMode = MicroAnimationEngine.NormalizeSemanticMode(semanticColorMode);
            Color customFg = Color.Empty;
            bool hasCustomFg = !VisualDesign.HighContrast && BackdropColorSampler.TryParseHexColor(customTextHex, out customFg);
            if (!shell && blend.PlateFill.A == 0) MicroAnimationEngine.PaintTransparentHitBacking(g, pill, 7f);
            if (!shell) MicroAnimationEngine.DrawPrecisionSurface(g, pill.X, pill.Y, pill.Width, pill.Height, 7f, blend.PlateFill, blend.PlateBorder, blend.TopRim, true);

            if (items == null || items.Count == 0) {
                Color emptyFg = hasCustomFg ? MicroAnimationEngine.WithAlpha(customFg, 0.72f) : flatPal.Muted;
                CompactRenderer.DrawLabel(g, vertical ? "—" : Localization.T("taskbar.renderer.empty", "外设 —"), new RectangleF(4, 0, size.Width - 8, size.Height), vertical ? 11f : 11.5f, false, emptyFg, StringAlignment.Center);
                return;
            }

            if (vertical) {
                float itemH = showIcons ? 42f : 26f;
                float gap = 4f;
                float y = 6f;
                bool ultraNarrow = size.Width < 28f;
                float fontSize = ultraNarrow ? 8.2f : (size.Width < 40f ? 9.5f : (size.Width < 46f ? 10f : 11f));
                float sideMargin = ultraNarrow ? 2f : (size.Width < 40f ? 3f : 6f);
                float sepMargin = ultraNarrow ? 3f : 7f;
                string verticalStyle = MicroAnimationEngine.NormalizeStyle(style);
                for (int i = 0; i < items.Count; i++) {
                    var it = items[i];
                    if (it == null) continue;
                    if (it.IsMonitor) {
                        Color monValFg = VisualDesign.HighContrast ? SystemColors.WindowText : (hasCustomFg ? customFg : flatPal.Foreground);
                        Color monLblFg = VisualDesign.HighContrast ? SystemColors.WindowText : (hasCustomFg ? MicroAnimationEngine.WithAlpha(customFg, 0.72f) : flatPal.Muted);
                        CompactRenderer.DrawLabel(g, it.Name ?? "", new RectangleF(1f, y, Math.Max(1f, size.Width - 2f), 12f), Math.Max(6.5f, fontSize - 2.2f), false, monLblFg, StringAlignment.Center, StringTrimming.None);
                        string monText = MonitorValueCompact(it.ValueText);
                        float monFont = Math.Max(6.0f, Math.Min(fontSize - 0.6f, (size.Width - 3f) / Math.Max(1f, monText.Length) * 1.55f));
                        CompactRenderer.DrawLabel(g, monText, new RectangleF(1f, y + (showIcons ? 15f : 12f), Math.Max(1f, size.Width - 2f), 14f), monFont, true, monValFg, StringAlignment.Center, StringTrimming.None);
                        if (i < items.Count - 1 && size.Width > sepMargin * 2f + 2f) {
                            float monSepY = y + itemH + gap / 2f;
                            using (var pen = new Pen(flatPal.Divider, 1f)) {
                                g.DrawLine(pen, sepMargin, monSepY, size.Width - sepMargin, monSepY);
                            }
                        }
                        y += itemH + gap;
                        continue;
                    }
                    bool charging = it.Fresh && it.Charging;
                    bool showDimmedPercent = !it.Fresh
                        && String.Equals(TaskbarOverlaySettings.NormalizeOfflineDisplayMode(offlineDisplayMode), "dimmed_percent", StringComparison.Ordinal)
                        && it.Percent.HasValue;
                    var sem = MicroAnimationEngine.ResolveSemantics(it.Percent, it.Fresh, charging, semMode, flatPal, effectiveDark, it.WarningThreshold, it.CriticalThreshold);
                    Color boltCol, dualTextCol, dualBarCol;
                    ResolveChargingDisplayColors(it.Percent, it.Fresh, charging, semMode, flatPal, effectiveDark, it.WarningThreshold, it.CriticalThreshold, out boltCol, out dualTextCol, out dualBarCol);
                    Color fg = VisualDesign.HighContrast
                        ? SystemColors.WindowText
                        : (hasCustomFg
                            ? (it.Fresh ? customFg : MicroAnimationEngine.WithAlpha(customFg, showDimmedPercent ? 0.46f : 0.58f))
                            : (showDimmedPercent ? MicroAnimationEngine.WithAlpha(flatPal.Muted, effectiveDark ? 0.76f : 0.72f) : dualTextCol));

                    Color iconFg = VisualDesign.HighContrast
                        ? SystemColors.WindowText
                        : (hasCustomFg
                            ? (it.Fresh ? customFg : MicroAnimationEngine.WithAlpha(customFg, showDimmedPercent ? 0.46f : 0.58f))
                            : (showDimmedPercent ? MicroAnimationEngine.WithAlpha(flatPal.Muted, effectiveDark ? 0.72f : 0.68f) : (charging ? flatPal.ForegroundSoft : sem.Icon)));
                    Color trackColor = VisualDesign.HighContrast ? SystemColors.ControlDark : flatPal.Track;
                    Color gaugeColor = VisualDesign.HighContrast
                        ? SystemColors.WindowText
                        : (showDimmedPercent ? MicroAnimationEngine.WithAlpha(flatPal.Muted, effectiveDark ? 0.48f : 0.42f) : dualBarCol);
                    float gaugePct = (it.Fresh || showDimmedPercent) && it.Percent.HasValue ? Math.Max(0, Math.Min(100, it.Percent.Value)) : 0f;
                    string pct = !it.Fresh
                        ? (showDimmedPercent ? (ultraNarrow ? it.Percent.Value.ToString() : (it.Percent.Value + "%")) : (ultraNarrow ? "—" : Localization.T("taskbar.renderer.sleeping", "休眠")))
                        : (it.Percent.HasValue ? ((ultraNarrow && it.Percent.Value >= 100) ? "100" : (ultraNarrow ? it.Percent.Value.ToString() : (it.Percent.Value + "%"))) : "--");

                    if (verticalStyle == "ring" && !showIcons) {
                        // Numbers only: digits sit inside the ring, with the charging bolt below them.
                        float ringR = Math.Max(5.5f, Math.Min(11.5f, (size.Width - 4f) / 2f));
                        float ringCx = size.Width / 2f;
                        float ringCy = y + itemH / 2f;
                        MicroAnimationEngine.DrawPrecisionRing(g, ringCx, ringCy, ringR, gaugePct, gaugeColor, trackColor, false, 0.0, 0f);
                        string shortPct = !it.Fresh && !showDimmedPercent ? "—" : (it.Percent.HasValue ? it.Percent.Value.ToString() : "--");
                        float digitShift = charging ? (ultraNarrow ? 2f : 3f) : 0f;
                        float ringFont = ultraNarrow ? (shortPct.Length >= 3 ? 6.8f : 7.8f) : (shortPct.Length >= 3 ? 8.5f : 9.5f);
                        CompactRenderer.DrawTabularLabel(g, shortPct, new RectangleF(ringCx - ringR, ringCy - 7f - digitShift, ringR * 2f, 14f), ringFont, true, fg, StringAlignment.Center, StringTrimming.None);
                        if (charging) MicroAnimationEngine.DrawFlatBolt(g, ringCx, ringCy + ringR - (ultraNarrow ? 3.5f : 5f), ultraNarrow ? 5.5f : 7f, boltCol);
                    } else {
                        float textTop = y;
                        if (showIcons && verticalStyle == "ring") {
                            float ringCx = size.Width / 2f;
                            float ringCy = y + 11.5f;
                            float iconRingR = Math.Max(5.5f, Math.Min(10f, (size.Width - 4f) / 2f));
                            MicroAnimationEngine.DrawPrecisionRing(g, ringCx, ringCy, iconRingR, gaugePct, gaugeColor, trackColor, false, 0.0, 0f);
                            float innerSym = Math.Max(7f, iconRingR * 1.1f);
                            if (charging) MicroAnimationEngine.DrawFlatBolt(g, ringCx, ringCy, Math.Min(9f, innerSym), boltCol);
                            else CompactRenderer.DrawDeviceIcon(g, it.Id, ControlCenterTokens.SymbolForKind(it.Kind), new RectangleF(ringCx - innerSym / 2f, ringCy - innerSym / 2f, innerSym, innerSym), iconFg, !it.Fresh, true, true);
                            textTop = y + 24f;
                        } else if (showIcons) {
                            float iconSize = ultraNarrow ? Math.Max(8.5f, Math.Min(11f, size.Width - 8f)) : (size.Width < 40f ? 11.5f : 13f);
                            float iconX = (size.Width - iconSize) / 2f;
                            CompactRenderer.DrawDeviceIcon(g, it.Id, ControlCenterTokens.SymbolForKind(it.Kind), new RectangleF(iconX, y + 2f, iconSize, iconSize), iconFg, !it.Fresh, true);
                            if (charging) {
                                float boltSize = ultraNarrow ? 6f : 7.5f;
                                float boltX = Math.Min(size.Width - boltSize - 1f, iconX + iconSize - 0.5f);
                                MicroAnimationEngine.DrawFlatBolt(g, boltX + boltSize / 2f, y + 1f + boltSize / 2f, boltSize, boltCol);
                            }
                            textTop = y + 17f;
                        }

                        float itemFont = (!it.Fresh && !showDimmedPercent) ? Math.Max(7.2f, fontSize - 0.8f) : (pct.Length >= 4 && !showIcons && charging ? Math.Max(7.0f, fontSize - 1.2f) : fontSize);
                        if (ultraNarrow && pct.Length >= 3) {
                            itemFont = Math.Min(itemFont, 7.4f);
                        } else if (pct.Length >= 4 && size.Width <= 46f) {
                            itemFont = (charging && !showIcons) ? Math.Min(itemFont, 9.5f) : Math.Min(itemFont, 10.5f);
                        }
                        if (!showIcons && charging) {
                            // Next to the bolt, narrow bars have room for the digits but not the percent sign.
                            if (size.Width < 32f) pct = pct.TrimEnd('%');
                            float bSz = ultraNarrow ? 5.5f : 7.5f;
                            float bCx = ultraNarrow ? 3.8f : 5.5f;
                            float lblX = ultraNarrow ? 6.5f : 9f;
                            MicroAnimationEngine.DrawFlatBolt(g, bCx, textTop + 7.5f, bSz, boltCol);
                            CompactRenderer.DrawTabularLabel(g, pct, new RectangleF(lblX, textTop, Math.Max(1f, size.Width - lblX - 1f), 16f), itemFont, true, fg, StringAlignment.Center, StringTrimming.None);
                        } else {
                            CompactRenderer.DrawTabularLabel(g, pct, new RectangleF(1f, textTop, Math.Max(1f, size.Width - 2f), 16f), itemFont, true, fg, StringAlignment.Center, StringTrimming.None);
                        }

                        float gaugeW = Math.Max(8f, size.Width - sideMargin * 2f);
                        if (verticalStyle == "matrix") {
                            // Whole-pixel cells with 2px gaps stay crisp at 100% and never overflow narrow bars.
                            float cellW = gaugeW >= 33f ? 3f : 2f;
                            int ticks = Math.Max(3, Math.Min(10, (int)Math.Floor((gaugeW + 2f) / (cellW + 2f))));
                            float ticksW = Math.Min(gaugeW, ticks * (cellW + 2f) - 2f);
                            MicroAnimationEngine.DrawPrecisionTicks(g, (float)Math.Round((size.Width - ticksW) / 2f), y + itemH - 6f, ticksW, 4f, gaugePct, ticks, gaugeColor, trackColor, false, 0.0, 0f);
                        } else if (verticalStyle != "ring") {
                            var barRect = new RectangleF(sideMargin, showIcons ? (y + itemH - 5.5f) : (y + itemH - 5f), gaugeW, 2.5f);
                            CompactRenderer.Fill(g, barRect, trackColor, 1.25f);
                            float fillW = barRect.Width * gaugePct / 100f;
                            if (fillW > 0.5f) CompactRenderer.Fill(g, new RectangleF(barRect.X, barRect.Y, fillW, barRect.Height), gaugeColor, 1.25f);
                        }
                    }

                    if (i < items.Count - 1 && size.Width > sepMargin * 2f + 2f) {
                        float sepY = y + itemH + gap / 2f;
                        using (var pen = new Pen(flatPal.Divider, 1f)) {
                            g.DrawLine(pen, sepMargin, sepY, size.Width - sepMargin, sepY);
                        }
                    }
                    y += itemH + gap;
                }
                return;
            }

            float itemW = showIcons ? 66f : 46f;
            float hGap = 6f;
            float x = 8f;
            if (!String.IsNullOrEmpty(style)) {
                string hNormStyle = MicroAnimationEngine.NormalizeStyle(style);
                itemW = showIcons
                    ? (hNormStyle == "ring" ? 66f : (hNormStyle == "matrix" ? 72f : 68f))
                    : (hNormStyle == "matrix" ? 50f : 48f);
                x = hNormStyle == "ring" ? 11f : 9f;
            }
            for (int i = 0; i < items.Count; i++) {
                var it = items[i];
                if (it == null) continue;
                if (it.IsMonitor) {
                    float monW = MonitorItemWidth(it.Id, itemW, showIcons, false, false);
                    Color monValFg = VisualDesign.HighContrast ? SystemColors.WindowText : (hasCustomFg ? customFg : flatPal.Foreground);
                    Color monLblFg = VisualDesign.HighContrast ? SystemColors.WindowText : (hasCustomFg ? MicroAnimationEngine.WithAlpha(customFg, 0.72f) : flatPal.Muted);
                    PaintMonitorStandard(g, it.Name, it.ValueText, new RectangleF(x, 0f, monW, size.Height), monLblFg, monValFg, Color.Empty, false);
                    if (i < items.Count - 1 && size.Height > 12f) {
                        float monSepX = x + monW + hGap / 2f;
                        using (var pen = new Pen(flatPal.Divider, 1f)) {
                            g.DrawLine(pen, monSepX, 6f, monSepX, size.Height - 6f);
                        }
                    }
                    x += monW + hGap;
                    continue;
                }
                bool charging = it.Fresh && it.Charging;
                bool showDimmedPercent = !it.Fresh
                    && String.Equals(TaskbarOverlaySettings.NormalizeOfflineDisplayMode(offlineDisplayMode), "dimmed_percent", StringComparison.Ordinal)
                    && it.Percent.HasValue;
                var sem = MicroAnimationEngine.ResolveSemantics(it.Percent, it.Fresh, charging, semMode, flatPal, effectiveDark, it.WarningThreshold, it.CriticalThreshold);
                Color boltCol, dualTextCol, dualBarCol;
                ResolveChargingDisplayColors(it.Percent, it.Fresh, charging, semMode, flatPal, effectiveDark, it.WarningThreshold, it.CriticalThreshold, out boltCol, out dualTextCol, out dualBarCol);
                Color fg = VisualDesign.HighContrast
                    ? SystemColors.WindowText
                    : (hasCustomFg
                        ? (it.Fresh ? customFg : MicroAnimationEngine.WithAlpha(customFg, showDimmedPercent ? 0.46f : 0.58f))
                        : (showDimmedPercent ? MicroAnimationEngine.WithAlpha(flatPal.Muted, effectiveDark ? 0.76f : 0.72f) : dualTextCol));

                float textX = x;
                float textW = itemW;
                if (showIcons) {
                    Color iconFg = VisualDesign.HighContrast
                        ? SystemColors.WindowText
                        : (hasCustomFg
                            ? (it.Fresh ? customFg : MicroAnimationEngine.WithAlpha(customFg, showDimmedPercent ? 0.46f : 0.58f))
                            : (showDimmedPercent ? MicroAnimationEngine.WithAlpha(flatPal.Muted, effectiveDark ? 0.72f : 0.68f) : (charging ? flatPal.ForegroundSoft : sem.Icon)));
                    CompactRenderer.DrawDeviceIcon(g, it.Id, ControlCenterTokens.SymbolForKind(it.Kind), new RectangleF(x + 1f, 6.5f, 15f, 15f), iconFg, !it.Fresh, true);
                    textX = x + 21f;
                    textW = itemW - 21f;
                }

                string pct = !it.Fresh ? (showDimmedPercent ? (it.Percent.Value + "%") : Localization.T("taskbar.renderer.sleeping", "休眠")) : (it.Percent.HasValue ? (it.Percent.Value + "%") : "--");
                float itemFont = (!it.Fresh && !showDimmedPercent) ? 10.5f : (charging && pct.Length >= 4 ? 10.4f : 11.5f);
                if (charging) {
                    float boltSize = 8.5f;
                    float boltX = showIcons ? (textX - 1f) : (textX + 1f);
                    MicroAnimationEngine.DrawFlatBolt(g, boltX + boltSize / 2f, 6.5f + boltSize / 2f, boltSize, boltCol);
                    CompactRenderer.DrawTabularLabel(g, pct, new RectangleF(boltX + boltSize, 2f, Math.Max(22f, (textX + textW) - (boltX + boltSize)), 18f), itemFont, true, fg, StringAlignment.Center, StringTrimming.None);
                } else {
                    CompactRenderer.DrawTabularLabel(g, pct, new RectangleF(textX, 2f, textW, 18f), itemFont, true, fg, StringAlignment.Center, StringTrimming.None);
                }

                var barRect = new RectangleF(textX + 4f, 22f, Math.Max(16f, textW - 8f), 2.5f);
                CompactRenderer.Fill(g, barRect, VisualDesign.HighContrast ? SystemColors.ControlDark : flatPal.Track, 1.25f);
                if ((it.Fresh || showDimmedPercent) && it.Percent.HasValue && it.Percent.Value > 0) {
                    float fillW = barRect.Width * Math.Max(0, Math.Min(100, it.Percent.Value)) / 100f;
                    Color barColor = VisualDesign.HighContrast
                        ? SystemColors.WindowText
                        : (showDimmedPercent ? MicroAnimationEngine.WithAlpha(flatPal.Muted, effectiveDark ? 0.48f : 0.42f) : dualBarCol);
                    if (fillW > 0.5f) CompactRenderer.Fill(g, new RectangleF(barRect.X, barRect.Y, fillW, barRect.Height), barColor, 1.25f);
                }

                if (i < items.Count - 1 && size.Height > 12f) {
                    float sepX = x + itemW + hGap / 2f;
                    using (var pen = new Pen(flatPal.Divider, 1f)) {
                        g.DrawLine(pen, sepX, 6f, sepX, size.Height - 6f);
                    }
                }
                x += itemW + hGap;
            }
        }
    }

    internal enum TaskbarOverlayRecoveryAction {
        None,
        PromoteZOrder,
        RecreateHandle,
        DegradeCommitFailed,
        DegradeOccluded
    }

    internal delegate bool TaskbarOverlayCommitFunc(
        IntPtr hwnd,
        Point physicalLocation,
        Size logicalSize,
        float dpiScale,
        byte opacity,
        Action<Graphics, SizeF> paint,
        out int win32Error);

    // Pure deterministic state machine governing layered-window commit failure retries,
    // Z-order re-promotion above Shell_TrayWnd, bounded handle recreation, and fail-safe degradation.
    internal sealed class TaskbarOverlayRecoveryPolicy {
        internal const int CommitFailuresBeforeRecreate = 2;
        internal const int BehindTicksBeforeRecreate = 3;
        internal const int DefaultMaxRecreates = 3;
        internal const int HealthyFramesBeforeBudgetReset = 150; // ~60s of continuous healthy 400ms ticks

        readonly int maxRecreates;
        int consecutiveCommitFailures;
        int consecutiveBehindTaskbar;
        int consecutiveHealthyFrames;
        int recreateCount;
        int lastWin32Error;
        bool degradedCommitFailed;
        bool degradedOccluded;

        internal TaskbarOverlayRecoveryPolicy(int maxRecreates = DefaultMaxRecreates) {
            this.maxRecreates = Math.Max(0, maxRecreates);
        }

        internal int ConsecutiveCommitFailures { get { return consecutiveCommitFailures; } }
        internal int ConsecutiveBehindTaskbar { get { return consecutiveBehindTaskbar; } }
        internal int RecreateCount { get { return recreateCount; } }
        internal int LastWin32Error { get { return lastWin32Error; } }
        internal bool IsDegradedCommitFailed { get { return degradedCommitFailed; } }
        internal bool IsDegradedOccluded { get { return degradedOccluded; } }
        internal bool IsPersistentlyDegraded { get { return degradedCommitFailed || degradedOccluded; } }

        internal TaskbarOverlayRecoveryAction ObserveCommitResult(bool succeeded, int win32Error) {
            if (succeeded) {
                consecutiveCommitFailures = 0;
                lastWin32Error = 0;
                degradedCommitFailed = false;
                return TaskbarOverlayRecoveryAction.None;
            }
            consecutiveHealthyFrames = 0;
            consecutiveCommitFailures++;
            lastWin32Error = win32Error;
            if (consecutiveCommitFailures >= CommitFailuresBeforeRecreate) {
                if (recreateCount < maxRecreates) {
                    recreateCount++;
                    consecutiveCommitFailures = 0;
                    return TaskbarOverlayRecoveryAction.RecreateHandle;
                }
                degradedCommitFailed = true;
            }
            return TaskbarOverlayRecoveryAction.DegradeCommitFailed;
        }

        internal TaskbarOverlayRecoveryAction ObserveVisibility(bool committedAndVisible, bool behindTaskbar) {
            if (!committedAndVisible) return TaskbarOverlayRecoveryAction.None;
            if (!behindTaskbar) {
                consecutiveBehindTaskbar = 0;
                degradedOccluded = false;
                return TaskbarOverlayRecoveryAction.None;
            }
            consecutiveHealthyFrames = 0;
            consecutiveBehindTaskbar++;
            if (consecutiveBehindTaskbar >= BehindTicksBeforeRecreate) {
                if (recreateCount < maxRecreates) {
                    recreateCount++;
                    consecutiveBehindTaskbar = 0;
                    return TaskbarOverlayRecoveryAction.RecreateHandle;
                }
                degradedOccluded = true;
                return TaskbarOverlayRecoveryAction.DegradeOccluded;
            }
            return TaskbarOverlayRecoveryAction.PromoteZOrder;
        }

        internal void RecordHealthyFrame() {
            consecutiveCommitFailures = 0;
            consecutiveBehindTaskbar = 0;
            lastWin32Error = 0;
            degradedCommitFailed = false;
            degradedOccluded = false;
            consecutiveHealthyFrames++;
            if (consecutiveHealthyFrames >= HealthyFramesBeforeBudgetReset) {
                recreateCount = 0;
            }
        }

        internal void ResetTransientOcclusion() {
            consecutiveBehindTaskbar = 0;
        }

        internal void ResetForManualRecreate() {
            consecutiveCommitFailures = 0;
            consecutiveBehindTaskbar = 0;
            consecutiveHealthyFrames = 0;
            recreateCount = 0;
            lastWin32Error = 0;
            degradedCommitFailed = false;
            degradedOccluded = false;
        }
    }

    internal sealed class TaskbarBatteryOverlayForm : Form {
        const int WS_EX_LAYERED = 0x00080000;
        const int WS_EX_TOOLWINDOW = 0x00000080;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WS_EX_TOPMOST = 0x00000008;
        const int WM_CANCELMODE = 0x001F;
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;
        const int WM_DISPLAYCHANGE = 0x007E;
        const int WM_SETTINGCHANGE = 0x001A;
        const int WM_DPICHANGED = 0x02E0;
        static readonly IntPtr HWND_TOP = IntPtr.Zero;
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        const uint SWP_NOSIZE = 0x0001;
        const uint SWP_NOMOVE = 0x0002;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_NOOWNERZORDER = 0x0200;
        const uint SWP_NOSENDCHANGING = 0x0400;
        const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        const uint EVENT_OBJECT_REORDER = 0x8004;
        const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        const int OBJID_WINDOW = 0;
        const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        const uint GW_HWNDPREV = 3;

        delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        const int SW_HIDE = 0;
        const int SW_SHOWNOACTIVATE = 4;

        readonly TrayContext owner;
        readonly LayeredSurface surface = new LayeredSurface();
        readonly System.Windows.Forms.Timer watchTimer = new System.Windows.Forms.Timer { Interval = 400 };
        readonly System.Windows.Forms.Timer eventRefreshTimer = new System.Windows.Forms.Timer { Interval = 80 };
        readonly System.Windows.Forms.Timer startupVerifyTimer = new System.Windows.Forms.Timer { Interval = 1500 };
        readonly System.Windows.Forms.Timer flyoutSettleTimer = new System.Windows.Forms.Timer { Interval = 25 };
        readonly System.Windows.Forms.Timer fullscreenSettleTimer = new System.Windows.Forms.Timer { Interval = 140 };
        object animMotionHandle;
        static readonly int[] FlyoutSettleIntervalsMs = new int[] { 16, 50, 120, 260, 500, 850 };
        static readonly int[] AppFocusSettleIntervalsMs = new int[] { 35, 110, 260 };
        static readonly int[] FullscreenSettleIntervalsMs = new int[] { 35, 110, 260, 500 };
        static readonly int[] StartupSettleIntervalsMs = new int[] { 1500, 4500, 10000 };
        internal const int FullscreenExitGraceMs = 1500;
        internal const int FlyoutExitGraceMs = 1000;
        int[] activeSettleIntervals = FlyoutSettleIntervalsMs;
        int flyoutSettleStep;
        int startupVerifyStep;
        bool fullscreenExitConfirmed;
        long fullscreenExitPendingSinceMs = -1;
        long fullscreenExitGraceUntilMs = -1;
        long flyoutExitGraceUntilMs = -1;
        bool lastFlyoutOrTaskbarActive;
        long lastReorderLiftMs = -1;
        IntPtr lastKnownTaskbarHwnd;
        readonly bool useNativeForegroundHook;
        readonly WinEventDelegate foregroundHookProc;
        Action buttonBoundsUpdatedHandler;
        IntPtr foregroundHookHandle;
        IntPtr reorderHookHandle;
        IntPtr locationHookHandle;
        bool watching;
        long lastImmediateLiftMs = -1;
        readonly System.Diagnostics.Stopwatch animClock = System.Diagnostics.Stopwatch.StartNew();
        readonly MicroAnimationController microAnim = new MicroAnimationController();
        readonly BackdropSampleDebouncer backdropDebouncer = new BackdropSampleDebouncer();
        readonly System.Windows.Forms.Timer backdropConfirmTimer = new System.Windows.Forms.Timer { Interval = PolarityConfirmDelayMs };
        const int PolarityConfirmDelayMs = 600;
        const int MaxOccludedSampleRetries = 3;
        bool lastSampledSystemDark;
        bool hasSampledSystemDark;
        bool pendingPolarityFlip;
        bool pendingPolarityTargetDark;
        DateTime pendingPolarityAtUtc;
        int occludedSampleRetries;
        readonly Func<TaskbarEnvironmentSnapshot> probeFunc;
        readonly TaskbarOverlayCommitFunc commitFunc;
        readonly TaskbarOverlayRecoveryPolicy recoveryPolicy;
        readonly Action<string> recreateRequested;
        readonly string fixedMonitorDeviceName;
        readonly ContextMenuStrip contextMenu = new ContextMenuStrip();

        List<TaskbarOverlayRenderer.Item> items = new List<TaskbarOverlayRenderer.Item>();
        TaskbarOverlayPlacement lastPlacement = new TaskbarOverlayPlacement { CanDisplay = false, StatusCode = "disabled", StatusMessage = Localization.T("taskbar.status.disabled_initial", "任务栏电量未启用") };
        TaskbarCrowdTier lastCrowdTier = TaskbarCrowdTier.Normal;
        string lastEffectiveLayoutMode = "standard";
        string lastEffectiveStyle = "native";
        BackdropSample currentBackdrop;
        Point lastSampledLocation;
        double lastAnimMs;
        float lastSpotP;
        float lastEventT;
        string pendingFirstAdaptedId;
        float dpiScale = 1f;
        Point physicalLocation;
        bool overlayVisible;
        bool isVerticalLayout;
        bool evaluating;
        int lastCommitError;
        int zPromoteCount;
        int zBounceCount;
        IntPtr lastCommittedHandle;
        string lastRenderKey;
        bool pointerDown, dragging, dragAllowed, dragDockLeft;
        Point dragStartScreen;
        int dragStartAxis, dragMinAxis, dragMaxAxis, dragAnchorMaxAxis, dragAnchorMinAxis;

        internal TaskbarBatteryOverlayForm(
            TrayContext owner,
            Func<TaskbarEnvironmentSnapshot> probe = null,
            TaskbarOverlayCommitFunc commitOverride = null,
            TaskbarOverlayRecoveryPolicy recoveryPolicy = null,
            Action<string> recreateRequested = null,
            string targetMonitorDeviceName = null) {
            this.owner = owner;
            this.fixedMonitorDeviceName = String.IsNullOrWhiteSpace(targetMonitorDeviceName) ? null : targetMonitorDeviceName.Trim();
            useNativeForegroundHook = probe == null;
            foregroundHookProc = HandleForegroundWinEvent;
            probeFunc = probe ?? delegate {
                var cur = DeviceSettings.Current;
                string mon = fixedMonitorDeviceName ?? (cur != null && cur.TaskbarOverlay != null ? cur.TaskbarOverlay.MonitorDeviceName : null);
                return TaskbarEnvironmentProbe.Capture(IsHandleCreated ? Handle : IntPtr.Zero, mon);
            };
            commitFunc = commitOverride;
            this.recoveryPolicy = recoveryPolicy ?? new TaskbarOverlayRecoveryPolicy();
            this.recreateRequested = recreateRequested;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = true;
            Text = Localization.T("taskbar.overlay.window_title", "MyFinder 任务栏电量");
            AccessibleName = Text;
            Cursor = NativeCursors.Hand;

            BuildContextMenu();
            watchTimer.Tick += delegate { if (!IsDisposed && !Disposing) EvaluateAndRender(); };
            eventRefreshTimer.Tick += delegate {
                eventRefreshTimer.Stop();
                if (!IsDisposed && !Disposing && !dragging) EvaluateAndRender();
            };
            startupVerifyTimer.Tick += delegate {
                if (IsDisposed || Disposing) return;
                startupVerifyTimer.Stop();
                if (!dragging) {
                    Style.InvalidateTheme();
                    BackdropColorSampler.InvalidateTaskbarCache();
                    InvalidateBackdrop();
                    RefreshNow(true);
                }
                startupVerifyStep++;
                if (useNativeForegroundHook && !IsDisposed && !Disposing && startupVerifyStep < StartupSettleIntervalsMs.Length) {
                    startupVerifyTimer.Interval = StartupSettleIntervalsMs[startupVerifyStep];
                    startupVerifyTimer.Start();
                }
            };
            flyoutSettleTimer.Tick += delegate {
                if (IsDisposed || Disposing) return;
                flyoutSettleTimer.Stop();
                TryImmediateLiftAboveTaskbar(true);
                flyoutSettleStep++;
                var intervals = activeSettleIntervals ?? FlyoutSettleIntervalsMs;
                if (!IsDisposed && !Disposing && overlayVisible && !dragging && flyoutSettleStep < intervals.Length) {
                    flyoutSettleTimer.Interval = intervals[flyoutSettleStep];
                    flyoutSettleTimer.Start();
                } else if (!IsDisposed && !Disposing && overlayVisible && !dragging) {
                    backdropDebouncer.Request(DateTime.UtcNow);
                    ScheduleEventRefresh();
                }
            };
            backdropConfirmTimer.Tick += delegate {
                if (IsDisposed || Disposing) return;
                backdropConfirmTimer.Stop();
                if (dragging || !overlayVisible) return;
                backdropDebouncer.Request(DateTime.UtcNow);
                EvaluateAndRender();
            };
            fullscreenSettleTimer.Tick += delegate {
                if (IsDisposed || Disposing) return;
                fullscreenSettleTimer.Stop();
                if (dragging) return;
                fullscreenExitConfirmed = true;
                EvaluateAndRender();
            };
            MouseDown += HandleMouseDown;
            MouseMove += HandleMouseMove;
            MouseUp += HandleMouseUp;
            MouseCaptureChanged += HandleMouseCaptureChanged;
        }

        internal TaskbarOverlayPlacement LastPlacement { get { return lastPlacement; } }
        internal bool OverlayVisible { get { return overlayVisible; } }
        internal bool IsMicroAnimating { get { return animMotionHandle != null; } }

        void StartMicroAnimMotion() {
            if (animMotionHandle != null || IsDisposed || Disposing) return;
            animMotionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                return StepMicroAnimation();
            });
        }

        void StopMicroAnimMotion() {
            var handle = animMotionHandle;
            animMotionHandle = null;
            if (handle != null) SharedMotionDriver.Unsubscribe(handle);
        }
        internal void NotifyFirstAdapted(string deviceId) {
            if (String.IsNullOrEmpty(deviceId)) return;
            pendingFirstAdaptedId = deviceId;
            if (!IsDisposed) EvaluateAndRender();
        }
        const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out bool pvParam, uint fWinIni);

        static bool IsSystemAnimationEnabled() {
            bool enabled;
            return !SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, out enabled, 0) || enabled;
        }

        static bool CanRunMicroAnimations(AudioBindings pref) {
            return VisualTactilePolicy.AreMicroAnimationsEnabled(pref) && IsSystemAnimationEnabled();
        }
        string ActiveMonitorKey(TaskbarOverlaySettings cfg) {
            if (!String.IsNullOrEmpty(fixedMonitorDeviceName)) return fixedMonitorDeviceName;
            if (cfg != null && !String.IsNullOrWhiteSpace(cfg.MonitorDeviceName)) return cfg.MonitorDeviceName.Trim();
            return Screen.PrimaryScreen != null ? Screen.PrimaryScreen.DeviceName : null;
        }

        bool StepMicroAnimation() {
            if (IsDisposed || Disposing || !overlayVisible || isVerticalLayout || dragging) {
                animMotionHandle = null;
                return false;
            }
            var pref = DeviceSettings.Current;
            if (!CanRunMicroAnimations(pref)) {
                animMotionHandle = null;
                return false;
            }
            double nowMs = animClock.Elapsed.TotalMilliseconds;
            float dt = (float)((nowMs - lastAnimMs) / 1000.0);
            lastAnimMs = nowMs;
            var cfg = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
            microAnim.Step(dt, nowMs, lastEffectiveStyle, cfg.ShowIcons, out lastSpotP, out lastEventT, lastEffectiveLayoutMode, cfg.EarbudsDisplayMode);
            lastRenderKey = null;
            EvaluateAndRender();
            bool keep = microAnim.IsAnimating;
            if (!keep) {
                animMotionHandle = null;
            }
            return keep;
        }
        internal int LastCommitError { get { return lastCommitError; } }
        internal int ZPromoteCount { get { return zPromoteCount; } }
        internal int ZBounceCount { get { return zBounceCount; } }
        internal IntPtr LastCommittedHandle { get { return lastCommittedHandle; } }
        internal string FixedMonitorDeviceName { get { return fixedMonitorDeviceName; } }
        internal bool IsInFullscreenExitGrace { get { return fullscreenExitGraceUntilMs >= 0 && animClock.ElapsedMilliseconds < fullscreenExitGraceUntilMs; } }
        internal bool IsInFlyoutExitGrace { get { return flyoutExitGraceUntilMs >= 0 && animClock.ElapsedMilliseconds < flyoutExitGraceUntilMs; } }
        internal void ExpireFullscreenExitGraceForTest() { fullscreenExitGraceUntilMs = -1; }
        internal void ArmFlyoutExitGraceForTest() { flyoutExitGraceUntilMs = animClock.ElapsedMilliseconds + FlyoutExitGraceMs; }
        internal void ExpireFlyoutExitGraceForTest() { flyoutExitGraceUntilMs = -1; }
        internal int WatchTimerIntervalForTest { get { return watchTimer.Interval; } }
        internal bool IsWatchTimerRunningForTest { get { return watchTimer.Enabled; } }
        internal bool IsEventRefreshTimerRunningForTest { get { return eventRefreshTimer.Enabled; } }
        internal bool IsFullscreenSettleTimerRunningForTest { get { return fullscreenSettleTimer.Enabled; } }

        internal void HandleLocationChangeForTest(IntPtr changedHwnd, IntPtr foregroundHwnd, IntPtr foregroundRootOwner) {
            HandleLocationChange(changedHwnd, foregroundHwnd, foregroundRootOwner);
        }

        internal static bool ShouldKeepWatchTimerRunning(
            TaskbarEnvironmentSnapshot snap,
            bool overlayVisible,
            bool flyoutOrTaskbarActive,
            bool inFlyoutExitGrace,
            bool inFullscreenExitGrace,
            bool behindTaskbar,
            int consecutiveBehindTaskbar,
            bool fullscreenExitPending) {
            if (flyoutOrTaskbarActive || inFlyoutExitGrace || inFullscreenExitGrace || fullscreenExitPending) return true;
            if (behindTaskbar || consecutiveBehindTaskbar > 0) return true;
            if (snap != null && snap.AutoHideEnabled) return true;
            if (overlayVisible && snap != null && snap.SelfCloaked) return true;
            return false;
        }

        void SyncWatchTimer(int desiredIntervalMs, bool keepRunning) {
            if (watchTimer.Interval != desiredIntervalMs) watchTimer.Interval = desiredIntervalMs;
            if (keepRunning && watching && !IsDisposed && !Disposing) {
                if (!watchTimer.Enabled) watchTimer.Start();
            } else {
                if (watchTimer.Enabled) watchTimer.Stop();
            }
        }

        void ScheduleEventRefresh() {
            if (IsDisposed || Disposing || dragging || !watching) return;
            eventRefreshTimer.Stop();
            eventRefreshTimer.Start();
        }

        void ScheduleCoalescedEventRefresh() {
            if (IsDisposed || Disposing || dragging || !watching) return;
            if (!eventRefreshTimer.Enabled) eventRefreshTimer.Start();
        }

        void HandleLocationChange(IntPtr hwnd, IntPtr fg, IntPtr fgRoot) {
            bool invalidateButtons;
            if (!DesktopDisplayWatch.ShouldLocationChangeRefreshOverlay(hwnd, lastKnownTaskbarHwnd, fg, fgRoot, out invalidateButtons)) {
                return;
            }
            if (invalidateButtons) {
                TaskbarEnvironmentProbe.InvalidateButtonBoundsCache();
                ScheduleEventRefresh();
                return;
            }
            if (!overlayVisible) {
                string st = lastPlacement != null ? lastPlacement.StatusCode : null;
                if (watching && (st == "fullscreen_hidden" || st == "taskbar_hidden")) {
                    if (!fullscreenSettleTimer.Enabled) ScheduleFullscreenSettle();
                } else if (watching) {
                    ScheduleCoalescedEventRefresh();
                }
                return;
            }
            ScheduleCoalescedEventRefresh();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);
            lastCommittedHandle = IntPtr.Zero;
            lastRenderKey = null;
            if (watching) InstallForegroundHook();
        }

        protected override void OnHandleDestroyed(EventArgs e) {
            StopMicroAnimMotion();
            UnsubscribeButtonBoundsUpdated();
            if (watchTimer.Enabled) watchTimer.Stop();
            if (eventRefreshTimer.Enabled) eventRefreshTimer.Stop();
            if (startupVerifyTimer.Enabled) startupVerifyTimer.Stop();
            if (flyoutSettleTimer.Enabled) flyoutSettleTimer.Stop();
            if (fullscreenSettleTimer.Enabled) fullscreenSettleTimer.Stop();
            if (backdropConfirmTimer.Enabled) backdropConfirmTimer.Stop();
            UninstallForegroundHook();
            backdropDebouncer.Cancel();
            pendingPolarityFlip = false;
            occludedSampleRetries = 0;
            lastCommittedHandle = IntPtr.Zero;
            lastRenderKey = null;
            overlayVisible = false;
            fullscreenExitConfirmed = false;
            fullscreenExitPendingSinceMs = -1;
            fullscreenExitGraceUntilMs = -1;
            flyoutExitGraceUntilMs = -1;
            lastFlyoutOrTaskbarActive = false;
            base.OnHandleDestroyed(e);
        }

        protected override void OnVisibleChanged(EventArgs e) {
            base.OnVisibleChanged(e);
            if (!Visible) {
                StopMicroAnimMotion();
                if (flyoutSettleTimer.Enabled) flyoutSettleTimer.Stop();
                if (backdropConfirmTimer.Enabled) backdropConfirmTimer.Stop();
                backdropDebouncer.Cancel();
                pendingPolarityFlip = false;
                occludedSampleRetries = 0;
            }
        }

        void ArmSettleTimer(int[] intervals) {
            if (IsDisposed || Disposing || !overlayVisible || dragging) return;
            activeSettleIntervals = intervals != null && intervals.Length > 0 ? intervals : FlyoutSettleIntervalsMs;
            flyoutSettleStep = 0;
            flyoutSettleTimer.Stop();
            flyoutSettleTimer.Interval = activeSettleIntervals[0];
            flyoutSettleTimer.Start();
        }

        void ScheduleFullscreenSettle() {
            if (IsDisposed || Disposing || dragging) return;
            fullscreenSettleTimer.Stop();
            fullscreenSettleTimer.Interval = 140;
            fullscreenSettleTimer.Start();
        }

        void SubscribeButtonBoundsUpdated() {
            if (!useNativeForegroundHook || IsDisposed || Disposing || buttonBoundsUpdatedHandler != null) return;
            buttonBoundsUpdatedHandler = HandleButtonBoundsUpdated;
            TaskbarEnvironmentProbe.ButtonBoundsUpdated += buttonBoundsUpdatedHandler;
        }

        void UnsubscribeButtonBoundsUpdated() {
            Action handler = buttonBoundsUpdatedHandler;
            if (handler == null) return;
            buttonBoundsUpdatedHandler = null;
            TaskbarEnvironmentProbe.ButtonBoundsUpdated -= handler;
        }

        void HandleButtonBoundsUpdated() {
            if (IsDisposed || Disposing || !watching || !IsHandleCreated) return;
            try {
                BeginInvoke((MethodInvoker)delegate {
                    if (!IsDisposed && !Disposing && watching && !dragging) ScheduleEventRefresh();
                });
            } catch (ObjectDisposedException ex) {
                SafeDiagnostic.Transition("taskbar_overlay", "bounds_dispatch:" + ex.GetType().Name);
            } catch (InvalidOperationException ex) {
                SafeDiagnostic.Transition("taskbar_overlay", "bounds_dispatch:" + ex.GetType().Name);
            }
        }

        void InstallForegroundHook() {
            if (!useNativeForegroundHook || IsDisposed) return;
            SubscribeButtonBoundsUpdated();
            if (foregroundHookHandle == IntPtr.Zero) {
                try {
                    foregroundHookHandle = SetWinEventHook(
                        EVENT_SYSTEM_FOREGROUND,
                        EVENT_SYSTEM_FOREGROUND,
                        IntPtr.Zero,
                        foregroundHookProc,
                        0,
                        0,
                        WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("taskbar_overlay", "fg_hook_err:" + ex.GetType().Name);
                }
            }
            if (reorderHookHandle == IntPtr.Zero) {
                try {
                    reorderHookHandle = SetWinEventHook(
                        EVENT_OBJECT_REORDER,
                        EVENT_OBJECT_REORDER,
                        IntPtr.Zero,
                        foregroundHookProc,
                        0,
                        0,
                        WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("taskbar_overlay", "reorder_hook_err:" + ex.GetType().Name);
                }
            }
            if (locationHookHandle == IntPtr.Zero) {
                try {
                    locationHookHandle = SetWinEventHook(
                        EVENT_OBJECT_LOCATIONCHANGE,
                        EVENT_OBJECT_LOCATIONCHANGE,
                        IntPtr.Zero,
                        foregroundHookProc,
                        0,
                        0,
                        WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("taskbar_overlay", "location_hook_err:" + ex.GetType().Name);
                }
            }
        }

        void UninstallForegroundHook() {
            UnsubscribeButtonBoundsUpdated();
            IntPtr h = foregroundHookHandle;
            foregroundHookHandle = IntPtr.Zero;
            if (h != IntPtr.Zero) {
                try { UnhookWinEvent(h); } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_overlay", "fg_unhook_err:" + ex.GetType().Name); }
            }
            IntPtr rh = reorderHookHandle;
            reorderHookHandle = IntPtr.Zero;
            if (rh != IntPtr.Zero) {
                try { UnhookWinEvent(rh); } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_overlay", "reorder_unhook_err:" + ex.GetType().Name); }
            }
            IntPtr lh = locationHookHandle;
            locationHookHandle = IntPtr.Zero;
            if (lh != IntPtr.Zero) {
                try { UnhookWinEvent(lh); } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_overlay", "location_unhook_err:" + ex.GetType().Name); }
            }
        }

        static string ReadWindowClass(IntPtr hwnd) {
            if (hwnd == IntPtr.Zero) return "";
            var sb = new System.Text.StringBuilder(128);
            int len = GetClassName(hwnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString() : "";
        }

        bool IsTaskbarAboveSelf() {
            if (!IsHandleCreated || IsDisposed || Disposing) return false;
            IntPtr knownBar = lastKnownTaskbarHwnd;
            IntPtr cur = GetWindow(Handle, GW_HWNDPREV);
            // Walk up to 512 top-level windows: Win11 24H2/26H2 keeps 40+ cloaked XAML/InputSite windows
            // ahead of topmost overlays; a 32-step cap missed Shell_TrayWnd and delayed lifts until watchTimer (#1701).
            for (int step = 0; step < 512 && cur != IntPtr.Zero; step++) {
                if (knownBar != IntPtr.Zero && cur == knownBar) {
                    return IsWindowVisible(cur);
                }
                if (IsWindowVisible(cur)) {
                    string cls = ReadWindowClass(cur);
                    if (DesktopDisplayWatch.IsTaskbarClassName(cls)) {
                        return true;
                    }
                }
                cur = GetWindow(cur, GW_HWNDPREV);
            }
            return false;
        }

        void TryImmediateLiftAboveTaskbar(bool allowAtomicBounce = false) {
            if (IsDisposed || Disposing || !overlayVisible || dragging || !IsHandleCreated) return;
            if (!IsTaskbarAboveSelf()) return;
            long nowLiftMs = animClock.ElapsedMilliseconds;
            if (lastImmediateLiftMs >= 0 && (nowLiftMs - lastImmediateLiftMs) < 18) return;
            lastImmediateLiftMs = nowLiftMs;
            PromoteAboveTaskbar(false, false);
            if (allowAtomicBounce && IsTaskbarAboveSelf()) {
                // Win11 26H2 active Shell_TrayWnd can resist a plain HWND_TOPMOST no-op when Handle
                // already carries WS_EX_TOPMOST; one atomic NOTOPMOST->TOPMOST without CommitPixels lifts cleanly (#1701).
                PromoteAboveTaskbar(true, false);
            }
        }

        void HandleForegroundWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime) {
            try {
                if (IsDisposed || Disposing || dragging || !IsHandleCreated) return;
                if (eventType == EVENT_OBJECT_LOCATIONCHANGE) {
                    if (idObject != OBJID_WINDOW || hwnd == IntPtr.Zero) return;
                    IntPtr fg = DesktopDisplayWatch.GetForegroundWindowHandle();
                    IntPtr fgRoot = fg != IntPtr.Zero ? DesktopDisplayWatch.GetRootOwnerHandle(fg) : IntPtr.Zero;
                    HandleLocationChange(hwnd, fg, fgRoot);
                    return;
                }
                if (eventType == EVENT_OBJECT_REORDER) {
                    if (idObject != OBJID_WINDOW || !overlayVisible) return;
                    bool relevantWindow = hwnd == IntPtr.Zero || hwnd == lastKnownTaskbarHwnd;
                    if (!relevantWindow) {
                        string reorderCls = ReadWindowClass(hwnd);
                        relevantWindow = DesktopDisplayWatch.IsTaskbarClassName(reorderCls) || DesktopDisplayWatch.IsShellFlyoutClassName(reorderCls);
                    }
                    long nowReorderMs = animClock.ElapsedMilliseconds;
                    if (lastReorderLiftMs >= 0 && (nowReorderMs - lastReorderLiftMs) < 25) return;
                    bool taskbarAbove = IsTaskbarAboveSelf();
                    if (!relevantWindow && !taskbarAbove) return;
                    lastReorderLiftMs = nowReorderMs;
                    TaskbarEnvironmentProbe.InvalidateButtonBoundsCache();
                    if (taskbarAbove) {
                        TryImmediateLiftAboveTaskbar(true);
                        ArmSettleTimer(FlyoutSettleIntervalsMs);
                    }
                    ScheduleEventRefresh();
                    return;
                }
                TaskbarEnvironmentProbe.InvalidateButtonBoundsCache();
                if (!overlayVisible) {
                    string st = lastPlacement != null ? lastPlacement.StatusCode : null;
                    if (watching && (st == "fullscreen_hidden" || st == "taskbar_hidden")) {
                        // Exiting fullscreen to a windowed app fires foreground changes while Explorer
                        // restores Shell_TrayWnd asynchronously; coalesce a short settle check instead of ignoring it.
                        ScheduleFullscreenSettle();
                    } else if (watching) {
                        ScheduleEventRefresh();
                    }
                    return;
                }
                string cls = ReadWindowClass(hwnd);
                bool isTaskbar = DesktopDisplayWatch.IsTaskbarClassName(cls);
                bool isFlyout = DesktopDisplayWatch.IsShellFlyoutClassName(cls) || DesktopDisplayWatch.IsShellFlyoutProcess(hwnd);
                if (!isTaskbar && !isFlyout && !DesktopDisplayWatch.IsShellClassName(cls)) {
                    // Win10/11 maximized-window focus transitions after clicking the taskbar can also bump
                    // Shell_TrayWnd ahead of our overlay 20-100ms asynchronously (#1815, #3432).
                    if (!IsTaskbarAboveSelf()) {
                        ArmSettleTimer(AppFocusSettleIntervalsMs);
                    }
                    ScheduleEventRefresh();
                    return;
                }
                TryImmediateLiftAboveTaskbar(true);
                ArmSettleTimer(FlyoutSettleIntervalsMs);
                ScheduleEventRefresh();
            } catch (Exception ex) {
                SafeDiagnostic.Transition("taskbar_overlay", "fg_event_err:" + ex.GetType().Name);
            }
        }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override void WndProc(ref Message m) {
            const int WM_NCHITTEST = 0x0084;
            const int HTCLIENT = 1;
            if (m.Msg == WM_NCHITTEST) {
                m.Result = (IntPtr)HTCLIENT;
                return;
            }
            if (m.Msg == WM_MOUSEACTIVATE) {
                m.Result = (IntPtr)MA_NOACTIVATE;
                return;
            }
            if (m.Msg == WM_CANCELMODE) {
                CancelPointerDrag(true);
                base.WndProc(ref m);
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == WM_DISPLAYCHANGE || m.Msg == WM_SETTINGCHANGE || m.Msg == WM_DPICHANGED || m.Msg == BackdropColorSampler.WmDwmColorizationColorChanged || m.Msg == BackdropColorSampler.WmThemeChanged) {
                if (!IsDisposed) {
                    if (m.Msg == WM_DISPLAYCHANGE || m.Msg == WM_DPICHANGED) {
                        TaskbarEnvironmentProbe.InvalidateButtonBoundsCache();
                        recoveryPolicy.ResetForManualRecreate();
                        lastCrowdTier = TaskbarCrowdTier.Normal;
                        fullscreenExitConfirmed = false;
                    }
                    if (m.Msg == WM_SETTINGCHANGE || m.Msg == BackdropColorSampler.WmDwmColorizationColorChanged || m.Msg == BackdropColorSampler.WmThemeChanged) {
                        TaskbarEnvironmentProbe.InvalidateButtonBoundsCache();
                        Style.InvalidateTheme();
                        BackdropColorSampler.InvalidateTaskbarCache();
                        InvalidateBackdrop();
                    }
                    backdropDebouncer.Request(DateTime.UtcNow);
                    if (m.Msg == WM_DISPLAYCHANGE && useNativeForegroundHook) {
                        // Exclusive fullscreen <-> windowed switches fire WM_DISPLAYCHANGE while Shell_TrayWnd
                        // is still repositioning; coalesce via settle timer to avoid mid-transition flicker.
                        ScheduleFullscreenSettle();
                    } else {
                        EvaluateAndRender();
                    }
                }
            }
        }

        static void ClearAndDisposeMenuItems(ToolStripItemCollection items) {
            if (items == null || items.Count == 0) return;
            var snapshot = new ToolStripItem[items.Count];
            items.CopyTo(snapshot, 0);
            items.Clear();
            for (int i = 0; i < snapshot.Length; i++) {
                var item = snapshot[i];
                if (item == null) continue;
                var dropDown = item as ToolStripDropDownItem;
                if (dropDown != null && dropDown.HasDropDown) {
                    ClearAndDisposeMenuItems(dropDown.DropDownItems);
                }
                item.Dispose();
            }
        }

        static TaskbarOverlaySettings EnsureOverlaySettings(AudioBindings pref) {
            if (pref == null) return new TaskbarOverlaySettings();
            if (pref.TaskbarOverlay == null) pref.TaskbarOverlay = new TaskbarOverlaySettings();
            return pref.TaskbarOverlay;
        }

        // #3994: the right-click menu keeps only everyday actions. Every other taskbar option lives in the
        // Control Center "Taskbar" page and writes the same settings keys.
        void BuildContextMenu() {
            ThemedContextMenu.Apply(contextMenu);
            contextMenu.Opening += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                ClearAndDisposeMenuItems(contextMenu.Items);
                var refreshNow = new ToolStripMenuItem(Localization.T("taskbar.menu.refresh", "立即刷新电量")) { Name = "TaskbarMenuRefresh" };
                refreshNow.Click += delegate { if (owner != null) owner.RefreshBattery(true); };
                var openCc = new ToolStripMenuItem(Localization.T("taskbar.menu.control_center", "打开控制中心")) { Name = "TaskbarMenuControlCenter" };
                openCc.Click += delegate { if (owner != null) owner.ShowControlCenter(); };
                var openSettings = new ToolStripMenuItem(Localization.T("taskbar.menu.settings", "任务栏样式与显示设置")) { Name = "TaskbarMenuSettings" };
                openSettings.Click += delegate { if (owner != null) owner.ShowControlCenter(ControlCenterPage.Taskbar); };
                var exitItem = new ToolStripMenuItem(Localization.T("tray.exit", "退出")) { Name = "TaskbarMenuExit" };
                exitItem.Click += delegate { if (owner != null) owner.ExitThread(); };
                contextMenu.Items.Add(openCc);
                contextMenu.Items.Add(openSettings);
                contextMenu.Items.Add(refreshNow);
                contextMenu.Items.Add(new ToolStripSeparator());
                contextMenu.Items.Add(exitItem);
                ThemedContextMenu.SyncMenuTheme(contextMenu);
                e.Cancel = false;
            };
        }

        void HandleMouseDown(object sender, MouseEventArgs e) {
            if (e.Button != MouseButtons.Left || IsDisposed) return;
            pointerDown = true;
            dragging = false;
            dragAllowed = false;
            dragStartScreen = Cursor.Position;
            var pref = DeviceSettings.Current;
            var cfg = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
            TaskbarEnvironmentSnapshot snap = probeFunc();
            int desiredWatchMs = (snap != null && snap.AutoHideEnabled && snap.AutoHideRevealed) ? 160 : 400;
            if (watchTimer.Interval != desiredWatchMs) watchTimer.Interval = desiredWatchMs;
            if (snap != null && snap.TaskbarHwnd != IntPtr.Zero) lastKnownTaskbarHwnd = snap.TaskbarHwnd;
            float baseDpi = NativeDisplay.ScaleAt(snap != null && snap.TaskbarRect.Width > 0 ? snap.TaskbarRect.Location : Point.Empty);
            if (Single.IsNaN(baseDpi) || Single.IsInfinity(baseDpi) || baseDpi < 1f) baseDpi = 1f;
            bool vertical = snap != null && TaskbarEnvironmentProbe.IsVerticalEdge(snap.TaskbarEdge);
            isVerticalLayout = vertical;
            float thickness = snap != null && snap.TaskbarRect.Width > 0 ? (snap.TaskbarRect.Width / baseDpi) : 56f;
            Size logicalSize = TaskbarOverlayRenderer.ComputeLogicalSize(items, cfg.ShowIcons, vertical, thickness, lastEffectiveLayoutMode, lastEffectiveStyle);
            if (!vertical && microAnim.IsAnimating) {
                int pillW = Math.Max(logicalSize.Width, (int)Math.Ceiling(microAnim.CurrentPillWidth));
                if (pillW > logicalSize.Width) logicalSize = new Size(pillW, logicalSize.Height);
            }
            dpiScale = ComputeEffectiveScale(baseDpi, cfg.ScaleMode, snap, vertical, logicalSize);
            Size physicalSize = LayeredSurface.ComputePhysicalSize(logicalSize, dpiScale);
            if (vertical && snap != null && snap.TaskbarRect.Width > 0 && physicalSize.Width > snap.TaskbarRect.Width - 2) {
                int clampedLogicalW = TaskbarOverlayEvaluator.ResolveClampedVerticalLogicalWidth(logicalSize.Width, snap.TaskbarRect.Width, dpiScale);
                logicalSize = new Size(clampedLogicalW, logicalSize.Height);
                physicalSize = LayeredSurface.ComputePhysicalSize(logicalSize, dpiScale);
            }
            dragStartAxis = vertical ? physicalLocation.Y : physicalLocation.X;
            string effectiveDockSide = cfg.EffectiveDockSide(ActiveMonitorKey(cfg));
            bool computedVertical;
            int safeMin, maxAllowed, unusedCross;
            TaskbarOverlayPlacement unusedFail;
            if (TaskbarOverlayEvaluator.TryComputeBounds(snap, physicalSize, out computedVertical, out safeMin, out maxAllowed, out unusedCross, out unusedFail, effectiveDockSide)) {
                dragAllowed = true;
                isVerticalLayout = computedVertical;
                dragDockLeft = !computedVertical && effectiveDockSide == "left" && !TaskbarOverlayEvaluator.ShouldFallbackLeftDockToRight(snap, effectiveDockSide);
                dragStartAxis = computedVertical ? physicalLocation.Y : physicalLocation.X;
                if (dragDockLeft) {
                    dragMinAxis = safeMin;
                    dragMaxAxis = Math.Min(maxAllowed, safeMin + TaskbarOverlayEvaluator.MaxOffsetX);
                    dragAnchorMinAxis = safeMin;
                    dragAnchorMaxAxis = maxAllowed;
                } else {
                    dragMinAxis = Math.Max(safeMin, maxAllowed + TaskbarOverlayEvaluator.MinOffsetX);
                    dragMaxAxis = maxAllowed;
                    dragAnchorMinAxis = safeMin;
                    dragAnchorMaxAxis = maxAllowed;
                }
            } else {
                dragAllowed = false;
                dragDockLeft = false;
                dragMinAxis = dragStartAxis;
                dragMaxAxis = dragStartAxis;
                dragAnchorMinAxis = dragStartAxis;
                dragAnchorMaxAxis = dragStartAxis;
            }
            Capture = true;
        }

        void HandleMouseMove(object sender, MouseEventArgs e) {
            if (!pointerDown || !dragAllowed || IsDisposed || Disposing) return;
            int delta = isVerticalLayout ? (Cursor.Position.Y - dragStartScreen.Y) : (Cursor.Position.X - dragStartScreen.X);
            if (!dragging && Math.Abs(delta) >= 6) dragging = true;
            if (!dragging) return;
            int nextAxis = Math.Max(dragMinAxis, Math.Min(dragMaxAxis, dragStartAxis + delta));
            int curAxis = isVerticalLayout ? physicalLocation.Y : physicalLocation.X;
            if (nextAxis == curAxis) return;
            physicalLocation = isVerticalLayout ? new Point(physicalLocation.X, nextAxis) : new Point(nextAxis, physicalLocation.Y);
            lastRenderKey = null;
            SetWindowPos(Handle, HWND_TOPMOST, physicalLocation.X, physicalLocation.Y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }

        void HandleMouseUp(object sender, MouseEventArgs e) {
            if (IsDisposed || Disposing) return;
            if (e.Button == MouseButtons.Left) {
                bool wasDown = pointerDown;
                bool wasDragging = dragging;
                pointerDown = false;
                dragging = false;
                if (Capture) Capture = false;
                if (wasDragging) {
                    int currentAxis = isVerticalLayout ? physicalLocation.Y : physicalLocation.X;
                    int newOffset = dragDockLeft
                        ? Math.Max(0, Math.Min(TaskbarOverlayEvaluator.MaxOffsetX, currentAxis - dragAnchorMinAxis))
                        : Math.Max(TaskbarOverlayEvaluator.MinOffsetX, Math.Min(0, currentAxis - dragAnchorMaxAxis));
                    if (owner != null) {
                        var p = DeviceSettings.Current;
                        if (p != null) {
                            var cfg = EnsureOverlaySettings(p);
                            string monKey = ActiveMonitorKey(cfg);
                            if (!cfg.MirrorOtherMonitors && !String.IsNullOrEmpty(monKey)) {
                                var ov = cfg.GetOrCreateMonitorOverride(monKey);
                                ov.OffsetX = newOffset;
                            } else {
                                cfg.OffsetX = newOffset;
                            }
                            try { owner.SavePreferences(p); owner.ConfigurationChanged(false); } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_overlay", "drag_save_err:" + ex.GetType().Name); }
                        }
                    }
                    RefreshNow(true);
                    return;
                }
                if (wasDown && owner != null) owner.ShowDetailsFromOverlay();
            } else if (e.Button == MouseButtons.Right) {
                ThemedContextMenu.ShowFromNoActivateWindow(contextMenu, Cursor.Position);
            }
        }

        void CancelPointerDrag(bool refresh) {
            bool hadPointer = pointerDown || dragging;
            pointerDown = false;
            dragging = false;
            dragAllowed = false;
            if (!IsDisposed && !Disposing && Capture) Capture = false;
            if (refresh && hadPointer && !IsDisposed && !Disposing) RefreshNow(true);
        }

        void HandleMouseCaptureChanged(object sender, EventArgs e) {
            if (!Capture && (pointerDown || dragging)) {
                CancelPointerDrag(true);
            }
        }

        internal void StartWatching() {
            if (IsDisposed || Disposing) return;
            watching = true;
            var unused = Handle;
            InstallForegroundHook();
            EvaluateAndRender();
            if (useNativeForegroundHook) {
                startupVerifyStep = 0;
                startupVerifyTimer.Stop();
                startupVerifyTimer.Interval = StartupSettleIntervalsMs[0];
                startupVerifyTimer.Start();
            }
        }

        internal void InvalidateBackdrop() {
            currentBackdrop = null;
            backdropDebouncer.Reset();
            backdropConfirmTimer.Stop();
            pendingPolarityFlip = false;
            occludedSampleRetries = 0;
            hasSampledSystemDark = false;
            lastRenderKey = null;
        }

        internal void RefreshNow(bool forceRepaint = true) {
            if (IsDisposed) return;
            if (forceRepaint) lastRenderKey = null;
            EvaluateAndRender();
        }

        bool CommitPixels(IntPtr hwnd, Point loc, Size logicalSize, float scale, byte opacity, Action<Graphics, SizeF> paint, out int win32Error) {
            if (commitFunc != null) {
                return commitFunc(hwnd, loc, logicalSize, scale, opacity, paint, out win32Error);
            }
            bool ok = surface.Commit(hwnd, loc, logicalSize, scale, opacity, paint);
            win32Error = ok ? 0 : surface.LastWin32Error;
            return ok;
        }

        void PromoteAboveTaskbar(bool bounce, bool countPromotion = false) {
            if (!IsHandleCreated || IsDisposed || Disposing) return;
            uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING;
            if (bounce) {
                // Fallback only when a direct HWND_TOPMOST lift did not clear occlusion:
                // omit SWP_NOSENDCHANGING so Win11 26H2 DWM processes NOTOPMOST -> TOPMOST cleanly without activating.
                uint bounceFlags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
                SetWindowPos(Handle, HWND_NOTOPMOST, 0, 0, 0, 0, bounceFlags);
                zBounceCount++;
                zPromoteCount++;
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, bounceFlags);
            } else {
                if (countPromotion) zPromoteCount++;
                // Re-promote within the topmost band first (zero WS_EX_TOPMOST removal, zero blink) before TOPMOST (#1701).
                SetWindowPos(Handle, HWND_TOP, 0, 0, 0, 0, flags);
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, flags);
            }
        }

        void HideOverlayWindow() {
            CancelPointerDrag(false);
            overlayVisible = false;
            fullscreenExitConfirmed = false;
            fullscreenExitPendingSinceMs = -1;
            fullscreenExitGraceUntilMs = -1;
            flyoutExitGraceUntilMs = -1;
            lastFlyoutOrTaskbarActive = false;
            StopMicroAnimMotion();
            if (flyoutSettleTimer.Enabled) flyoutSettleTimer.Stop();
            if (fullscreenSettleTimer.Enabled) fullscreenSettleTimer.Stop();
            backdropDebouncer.Cancel();
            lastCommittedHandle = IntPtr.Zero;
            lastRenderKey = null;
            if (IsDisposed || Disposing) return;
            if (Visible) Hide();
            if (!IsDisposed && !Disposing && IsHandleCreated && IsWindowVisible(Handle)) ShowWindow(Handle, SW_HIDE);
        }

        void UpdatePlacement(TaskbarOverlayPlacement next) {
            string prevStatus = lastPlacement != null ? lastPlacement.StatusCode : null;
            string prevMessage = lastPlacement != null ? lastPlacement.StatusMessage : null;
            lastPlacement = next;
            if (prevStatus != next.StatusCode) {
                SafeDiagnostic.Transition(
                    "taskbar_overlay",
                    next.StatusCode +
                    (lastCommitError != 0 ? " err=" + lastCommitError : "") +
                    (recoveryPolicy.RecreateCount > 0 ? " recreates=" + recoveryPolicy.RecreateCount : ""));
            }
            if ((prevStatus != next.StatusCode || prevMessage != next.StatusMessage) && owner != null) {
                owner.NotifyTaskbarOverlayStatusChanged();
            }
        }

        internal static float ComputeEffectiveScale(float baseDpiScale, string scaleMode, TaskbarEnvironmentSnapshot snap, bool vertical, Size logicalSize) {
            float safeBase = (Single.IsNaN(baseDpiScale) || Single.IsInfinity(baseDpiScale) || baseDpiScale < 1f) ? 1f : baseDpiScale;
            if (!String.Equals(TaskbarOverlaySettings.NormalizeScaleMode(scaleMode), "large", StringComparison.Ordinal)) {
                return safeBase;
            }
            float desired = safeBase * 1.20f;
            if (snap != null && snap.TaskbarRect.Width > 0 && snap.TaskbarRect.Height > 0) {
                if (!vertical && logicalSize.Height > 0) {
                    float marginPx = Math.Max(4f, 4f * safeBase);
                    float maxByBar = Math.Max(safeBase, (snap.TaskbarRect.Height - marginPx) / logicalSize.Height);
                    if (desired > maxByBar) desired = maxByBar;
                } else if (vertical && logicalSize.Width > 0) {
                    float marginPx = Math.Max(2f, 2f * safeBase);
                    float maxByBar = Math.Max(safeBase, (snap.TaskbarRect.Width - marginPx) / logicalSize.Width);
                    if (desired > maxByBar) desired = maxByBar;
                }
            }
            return desired;
        }

        static string BuildRenderKey(Point loc, Size logicalSize, float scale, bool dark, string themeStyle, bool showIcons, bool highContrast, bool vertical, string flatStyle, string semanticMode, string surfaceMode, int opacityPct, BackdropSample backdrop, string customBgHex, string customTextHex, string layoutMode, string earbudsMode, string dockSide, string offlineDisplayMode, List<TaskbarOverlayRenderer.Item> list) {
            var sb = new System.Text.StringBuilder();
            sb.Append(loc.X).Append(',').Append(loc.Y).Append('|')
              .Append(logicalSize.Width).Append('x').Append(logicalSize.Height).Append('|')
              .Append(Math.Round(scale * 100)).Append('|')
              .Append(dark).Append('|').Append(themeStyle ?? "").Append('|')
              .Append(showIcons).Append('|').Append(highContrast).Append('|').Append(vertical).Append('|').Append(dockSide ?? "").Append('|')
              .Append(flatStyle ?? "").Append('|').Append(layoutMode ?? "").Append('|').Append(earbudsMode ?? "").Append('|').Append(offlineDisplayMode ?? "").Append('|').Append(semanticMode ?? "").Append('|')
              .Append(surfaceMode ?? "").Append('|').Append(opacityPct).Append('|')
              .Append(customBgHex ?? "").Append('|').Append(customTextHex ?? "").Append('|')
              .Append(backdrop != null ? backdrop.AverageColor.ToArgb() : 0).Append(':').Append(backdrop != null && backdrop.IsHighVariance).Append('|')
              .Append(CustomDeviceIconStore.CacheRevision).Append('|')
              .Append(CustomDeviceCardImageStore.CacheRevision).Append('|');
            var curPref = DeviceSettings.Current;
            sb.Append(curPref != null ? (curPref.PopupDeviceVisualMode ?? "photo") : "photo").Append('|');
            sb.Append(curPref != null && curPref.TaskbarOverlay != null ? (curPref.TaskbarOverlay.PreferDevicePhoto.HasValue ? (curPref.TaskbarOverlay.PreferDevicePhoto.Value ? "1" : "0") : "f") : "f").Append('|');
            sb.Append(curPref == null || curPref.TaskbarOverlay == null || curPref.TaskbarOverlay.UseStudioShell).Append('|');
            if (list != null) {
                for (int i = 0; i < list.Count; i++) {
                    var it = list[i];
                    if (it == null) continue;
                    string iconPath = curPref == null ? null : curPref.CustomIconForDevice(it.Id);
                    sb.Append(it.Id ?? "").Append(':').Append(it.Kind).Append(':').Append(it.Percent.HasValue ? it.Percent.Value.ToString() : "-").Append(':').Append(it.Fresh).Append(':').Append(it.Charging).Append(':').Append(it.Buds != null ? it.Buds.Key : "").Append(':').Append(iconPath ?? "").Append(':').Append(it.ValueText ?? "").Append(';');
                }
            }
            return sb.ToString();
        }

        void EvaluateAndRender() {
            if (IsDisposed || Disposing || dragging || evaluating) return;
            evaluating = true;
            try {
                EvaluateAndRenderCore();
            } finally {
                evaluating = false;
            }
        }

        void EvaluateAndRenderCore() {
            if (IsDisposed || Disposing || dragging) return;
            var pref = DeviceSettings.Current;
            var cfg = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
            cfg.Normalize();
            string monKey = ActiveMonitorKey(cfg);
            IList<string> monOrder = cfg.EffectiveDeviceOrder(monKey);
            int effectiveOffset = cfg.EffectiveOffsetX(monKey);
            string effectiveDockSide = cfg.EffectiveDockSide(monKey);
            string desiredLayout = cfg.EffectiveLayoutMode(monKey);
            string desiredStyle = cfg.EffectiveOverlayStyle(monKey, pref.TaskbarOverlayStyle);
            if (!cfg.Enabled || (!cfg.ShowNetworkSpeed && !cfg.ShowDiskRead)) {
                SystemMonitorSampler.SetEnabled(false, false);
            }
            var collected = TaskbarOverlayRenderer.CollectItems(owner, cfg.MaxDevices, cfg.HideOfflineDevices, monOrder, cfg.Enabled && (cfg.ShowNetworkSpeed || cfg.ShowDiskRead));

            TaskbarEnvironmentSnapshot snap = probeFunc();
            int desiredWatchMs = (snap != null && snap.AutoHideEnabled && snap.AutoHideRevealed) ? 160 : 400;
            if (watchTimer.Interval != desiredWatchMs) watchTimer.Interval = desiredWatchMs;
            if (snap != null && snap.TaskbarHwnd != IntPtr.Zero) lastKnownTaskbarHwnd = snap.TaskbarHwnd;
            float baseDpi = NativeDisplay.ScaleAt(snap != null && snap.TaskbarRect.Width > 0 ? snap.TaskbarRect.Location : Point.Empty);
            if (Single.IsNaN(baseDpi) || Single.IsInfinity(baseDpi) || baseDpi < 1f) baseDpi = 1f;
            bool vertical = snap != null && TaskbarEnvironmentProbe.IsVerticalEdge(snap.TaskbarEdge);
            isVerticalLayout = vertical;
            float thickness = snap != null && snap.TaskbarRect.Width > 0 ? (snap.TaskbarRect.Width / baseDpi) : 56f;
            Size probeLogical = TaskbarOverlayRenderer.ComputeLogicalSize(collected, cfg.ShowIcons, vertical, thickness, desiredLayout);
            dpiScale = ComputeEffectiveScale(baseDpi, cfg.ScaleMode, snap, vertical, probeLogical);
            Size logicalSize, physicalSize;
            string effectiveLayoutMode, effectiveStyle;
            TaskbarCrowdTier nextCrowdTier;
            var placement = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(
                snap, collected, cfg.ShowIcons, vertical, thickness, dpiScale, effectiveOffset,
                desiredLayout, desiredStyle, cfg.AutoCrowdFallback, lastCrowdTier,
                out items, out logicalSize, out physicalSize, out effectiveLayoutMode, out effectiveStyle, out nextCrowdTier, effectiveDockSide);
            lastCrowdTier = nextCrowdTier;
            lastEffectiveLayoutMode = effectiveLayoutMode;
            lastEffectiveStyle = effectiveStyle;
            if (!placement.CanDisplay) {
                HideOverlayWindow();
                bool keepHiddenWatch = ShouldKeepWatchTimerRunning(snap, false, false, false, false, false, 0, false);
                SyncWatchTimer((snap != null && snap.AutoHideEnabled && snap.AutoHideRevealed) ? 160 : 400, keepHiddenWatch);
                UpdatePlacement(placement);
                return;
            }

            if (recoveryPolicy.IsPersistentlyDegraded) {
                HideOverlayWindow();
                SyncWatchTimer(400, false);
                if (recoveryPolicy.IsDegradedOccluded) {
                    UpdatePlacement(new TaskbarOverlayPlacement {
                        CanDisplay = false,
                        StatusCode = "zorder_occluded",
                        StatusMessage = Localization.T("taskbar.status.zorder_occluded", "任务栏浮层多次被系统任务栏遮挡，已自动恢复托盘图标；可在「诊断与反馈」点击「重建浮层」重试。")
                    });
                } else {
                    lastCommitError = recoveryPolicy.LastWin32Error;
                    UpdatePlacement(new TaskbarOverlayPlacement {
                        CanDisplay = false,
                        StatusCode = "commit_failed",
                        StatusMessage = Localization.Format("taskbar.status.commit_failed", "任务栏浮层像素提交失败（Win32 错误 {0}），已自动恢复托盘图标；可在「诊断与反馈」点击「重建浮层」重试。", lastCommitError)
                    });
                }
                return;
            }

            if (overlayVisible && snap != null && snap.SelfCloaked) {
                // DWM cloaked the window (e.g. shell/virtual-desktop transition). Do not treat as healthy
                // or spin recreations; restore tray icon via fail-safe status and force repaint once uncloaked.
                lastRenderKey = null;
                SyncWatchTimer(400, true);
                UpdatePlacement(new TaskbarOverlayPlacement {
                    CanDisplay = false,
                    StatusCode = "dwm_cloaked",
                    StatusMessage = Localization.T("taskbar.status.dwm_cloaked", "任务栏浮层当前被系统桌面合成器隐藏（Cloaked），已自动恢复托盘图标并等待恢复。")
                });
                return;
            }

            bool wasHidden = !overlayVisible;
            string prevStatusCode = lastPlacement != null ? lastPlacement.StatusCode : null;
            bool recoveringFromFullscreen = wasHidden && (prevStatusCode == "fullscreen_hidden" || prevStatusCode == "taskbar_hidden");
            bool recoveringFromCloak = prevStatusCode == "dwm_cloaked";

            if (recoveringFromFullscreen && useNativeForegroundHook && !fullscreenExitConfirmed) {
                // Fullscreen -> windowed transitions often oscillate TaskbarVisible/NotificationState for 50-150ms.
                // Confirm stability via a single 140ms settle tick before revealing so the overlay never blinks on/off.
                // Enforce a 350ms hard ceiling so delayed/coalesced timers can never strand the overlay hidden.
                long nowCheckMs = animClock.ElapsedMilliseconds;
                if (fullscreenExitPendingSinceMs < 0) {
                    fullscreenExitPendingSinceMs = nowCheckMs;
                    if (!fullscreenSettleTimer.Enabled) ScheduleFullscreenSettle();
                    return;
                }
                if ((nowCheckMs - fullscreenExitPendingSinceMs) < 350) {
                    if (!fullscreenSettleTimer.Enabled) ScheduleFullscreenSettle();
                    return;
                }
            }
            if (recoveringFromFullscreen) {
                fullscreenExitConfirmed = false;
                fullscreenExitPendingSinceMs = -1;
                recoveryPolicy.ResetTransientOcclusion();
            }

            bool shellFlyoutActive = snap != null && snap.ShellFlyoutActive;
            bool taskbarForeground = snap != null && snap.TaskbarForeground;
            bool flyoutOrTaskbarActive = shellFlyoutActive || taskbarForeground;
            if (flyoutOrTaskbarActive) {
                lastFlyoutOrTaskbarActive = true;
            } else if (lastFlyoutOrTaskbarActive) {
                lastFlyoutOrTaskbarActive = false;
                if (useNativeForegroundHook) {
                    flyoutExitGraceUntilMs = animClock.ElapsedMilliseconds + FlyoutExitGraceMs;
                    ArmSettleTimer(FlyoutSettleIntervalsMs);
                }
            }
            bool inFlyoutExitGrace = IsInFlyoutExitGrace;
            int activeWatchMs = (flyoutOrTaskbarActive || inFlyoutExitGrace)
                ? 120
                : ((snap != null && snap.AutoHideEnabled && snap.AutoHideRevealed) ? 160 : 400);
            bool inFullscreenExitGrace = IsInFullscreenExitGrace;
            bool autoHideRevealed = snap != null && snap.AutoHideEnabled && snap.AutoHideRevealed;
            bool behindTaskbar = overlayVisible && snap != null && snap.SelfBehindTaskbar;
            bool keepWatchRunning = ShouldKeepWatchTimerRunning(
                snap, overlayVisible, flyoutOrTaskbarActive, inFlyoutExitGrace, inFullscreenExitGrace,
                behindTaskbar, recoveryPolicy.ConsecutiveBehindTaskbar, fullscreenExitPendingSinceMs >= 0);
            SyncWatchTimer(activeWatchMs, keepWatchRunning);
            bool forceZBounce = recoveringFromCloak;
            bool gentleLiftOnly = false;
            if (behindTaskbar) {
                if (shellFlyoutActive || taskbarForeground || inFlyoutExitGrace || inFullscreenExitGrace || autoHideRevealed) {
                    // Win11 24H2/26H2 temporarily elevates Shell_TrayWnd during shell flyouts, taskbar clicks (#1701),
                    // auto-hide taskbar slide-in (#2256), and for ~1.5s right after exiting fullscreen while Explorer restores the taskbar.
                    // Never burn recreate/degrade budget during these transient Shell_TrayWnd re-elevations.
                    PromoteAboveTaskbar(false, false);
                    if (useNativeForegroundHook && IsTaskbarAboveSelf()) {
                        PromoteAboveTaskbar(true, false);
                    }
                    UpdatePlacement(placement);
                    return;
                }
                var zAction = recoveryPolicy.ObserveVisibility(true, true);
                if (zAction == TaskbarOverlayRecoveryAction.RecreateHandle && recreateRequested != null) {
                    SafeDiagnostic.Transition("taskbar_overlay", "recreate_zorder_occluded#" + recoveryPolicy.RecreateCount);
                    recreateRequested("zorder_occluded");
                    return;
                }
                if (zAction == TaskbarOverlayRecoveryAction.DegradeOccluded) {
                    HideOverlayWindow();
                    UpdatePlacement(new TaskbarOverlayPlacement {
                        CanDisplay = false,
                        StatusCode = "zorder_occluded",
                        StatusMessage = Localization.T("taskbar.status.zorder_occluded", "任务栏浮层多次被系统任务栏遮挡，已自动恢复托盘图标；可在「诊断与反馈」点击「重建浮层」重试。")
                    });
                    return;
                }
                if (recoveryPolicy.ConsecutiveBehindTaskbar <= 1) {
                    // First tick behind taskbar: lift gently with HWND_TOPMOST only (no bounce, no redundant repaint).
                    gentleLiftOnly = true;
                } else {
                    // Lift Z-order atomically without forcing CommitPixels bitmap redraw when pixels are unchanged (#1701).
                    forceZBounce = true;
                }
            } else if (overlayVisible) {
                recoveryPolicy.ObserveVisibility(true, false);
            }

            physicalLocation = placement.PhysicalLocation;
            bool dark = Style.TaskbarDark;
            ThemePalette palette = ThemePalette.Current(dark);

            // Event-driven adjacent strip backdrop sampling (0% idle CPU, zero window hiding).
            DateTime nowUtc = DateTime.UtcNow;
            bool needSample = currentBackdrop == null || backdropDebouncer.TryConsume(nowUtc);
            if (!needSample && lastSampledLocation != physicalLocation) {
                lastSampledLocation = physicalLocation;
                backdropDebouncer.Request(nowUtc);
            }
            if (needSample) {
                lastSampledLocation = physicalLocation;
                Rectangle targetRect = new Rectangle(physicalLocation, physicalSize);
                Rectangle barBounds = snap != null && snap.TaskbarRect.Width > 0 ? snap.TaskbarRect : Screen.PrimaryScreen.Bounds;
                bool? prevDark = currentBackdrop != null ? (bool?)currentBackdrop.IsDarkBackdrop : null;
                BackdropSample sampled;
                bool occluded;
                bool gotSample = BackdropColorSampler.TrySampleAdjacentStrip(targetRect, barBounds, true, dark, prevDark, out sampled, out occluded);
                if (occluded) {
                    if (currentBackdrop == null) {
                        currentBackdrop = BackdropColorSampler.ReadSystemBackdropFallback(dark, null);
                        lastSampledSystemDark = dark;
                        hasSampledSystemDark = true;
                        BackdropColorSampler.PublishTaskbarSample(currentBackdrop);
                    }
                    if (occludedSampleRetries < MaxOccludedSampleRetries) {
                        occludedSampleRetries++;
                        backdropConfirmTimer.Stop();
                        backdropConfirmTimer.Interval = PolarityConfirmDelayMs;
                        backdropConfirmTimer.Start();
                    }
                } else if (gotSample && sampled != null) {
                    occludedSampleRetries = 0;
                    if (hasSampledSystemDark && BackdropColorSampler.ShouldDeferPolarityFlip(currentBackdrop, sampled, dark, lastSampledSystemDark)) {
                        if (pendingPolarityFlip && pendingPolarityTargetDark == sampled.IsDarkBackdrop
                            && (nowUtc - pendingPolarityAtUtc).TotalMilliseconds >= PolarityConfirmDelayMs) {
                            pendingPolarityFlip = false;
                            currentBackdrop = sampled;
                            lastSampledSystemDark = dark;
                            hasSampledSystemDark = true;
                            BackdropColorSampler.PublishTaskbarSample(currentBackdrop);
                        } else if (!pendingPolarityFlip || pendingPolarityTargetDark != sampled.IsDarkBackdrop) {
                            pendingPolarityFlip = true;
                            pendingPolarityTargetDark = sampled.IsDarkBackdrop;
                            pendingPolarityAtUtc = nowUtc;
                            backdropConfirmTimer.Stop();
                            backdropConfirmTimer.Interval = PolarityConfirmDelayMs;
                            backdropConfirmTimer.Start();
                        }
                    } else {
                        pendingPolarityFlip = false;
                        currentBackdrop = sampled;
                        lastSampledSystemDark = dark;
                        hasSampledSystemDark = true;
                        BackdropColorSampler.PublishTaskbarSample(currentBackdrop);
                    }
                }
            }

            string flatStyle = effectiveStyle;
            string semanticMode = MicroAnimationEngine.NormalizeSemanticMode(pref.BatterySemanticColorMode);
            string surfaceMode = BackdropColorSampler.NormalizeSurfaceMode(cfg.SurfaceMode);
            bool animateAllowed = !vertical && CanRunMicroAnimations(pref);
            double nowMs = animClock.Elapsed.TotalMilliseconds;
            string firstId = pendingFirstAdaptedId;
            pendingFirstAdaptedId = null;
            string ebMode = TaskbarOverlaySettings.NormalizeEarbudsDisplayMode(cfg.EarbudsDisplayMode);
            string offlineMode = TaskbarOverlaySettings.NormalizeOfflineDisplayMode(cfg.OfflineDisplayMode);
            if (!vertical) {
                microAnim.SyncItems(items, flatStyle, cfg.ShowIcons, animateAllowed, nowMs, firstId, effectiveLayoutMode, ebMode);
                if (animateAllowed && microAnim.IsAnimating) {
                    if (animMotionHandle == null) {
                        lastAnimMs = nowMs;
                        StartMicroAnimMotion();
                    }
                } else {
                    StopMicroAnimMotion();
                    lastSpotP = 0f;
                    lastEventT = 0f;
                }
                int targetPillW = (animateAllowed && microAnim.IsAnimating)
                    ? Math.Max(logicalSize.Width, (int)Math.Ceiling(microAnim.CurrentPillWidth))
                    : logicalSize.Width;
                if (targetPillW != logicalSize.Width) {
                    int targetPillH = (animateAllowed && microAnim.IsAnimating) ? Math.Max(30, logicalSize.Height) : logicalSize.Height;
                    Size pillLogical = new Size(targetPillW, targetPillH);
                    Size pillPhys = LayeredSurface.ComputePhysicalSize(pillLogical, dpiScale);
                    var pillPlace = TaskbarOverlayEvaluator.Evaluate(snap, pillPhys, effectiveOffset, effectiveDockSide);
                    if (pillPlace.CanDisplay) {
                        logicalSize = pillLogical;
                        physicalSize = pillPhys;
                        physicalLocation = pillPlace.PhysicalLocation;
                    }
                }
            } else {
                StopMicroAnimMotion();
            }

            string renderKey = BuildRenderKey(physicalLocation, logicalSize, dpiScale, dark, pref.ThemeStyle, cfg.ShowIcons, VisualDesign.HighContrast, vertical, flatStyle, semanticMode, surfaceMode, cfg.OpacityPercent, currentBackdrop, cfg.CustomBackgroundColor, cfg.CustomTextColor, effectiveLayoutMode, ebMode, effectiveDockSide, offlineMode, items);
            if (microAnim.IsAnimating) renderKey = null;
            else renderKey += "|" + UiV2Assets.ShellMaterial(SupporterBadgeVerifier.ResolveActive(pref)) + "|" + cfg.UseStudioShell;

            IntPtr currentHandle = IsHandleCreated ? Handle : IntPtr.Zero;
            bool nativeVisible = currentHandle != IntPtr.Zero && IsWindowVisible(currentHandle);
            if (overlayVisible && Visible && nativeVisible &&
                currentHandle == lastCommittedHandle && renderKey != null && renderKey == lastRenderKey) {
                if (forceZBounce) {
                    PromoteAboveTaskbar(true, true);
                } else if (gentleLiftOnly) {
                    PromoteAboveTaskbar(false, true);
                } else {
                    recoveryPolicy.RecordHealthyFrame();
                }
                UpdatePlacement(placement);
                return;
            }

            // Commit fresh pixels to the layered HWND offscreen BEFORE revealing the window so
            // restoring from fullscreen or initial startup renders atomically with zero stale-frame flash.
            if (IsDisposed || Disposing) return;
            IntPtr commitHandle = Handle;
            int commitErr;
            bool usePrecisionHorizontal = !vertical
                && String.Equals(effectiveLayoutMode, "standard", StringComparison.OrdinalIgnoreCase)
                && String.Equals(flatStyle, "native", StringComparison.OrdinalIgnoreCase)
                && !microAnim.IsAnimating
                && !items.Exists(delegate(TaskbarOverlayRenderer.Item it) {
                    return it != null && it.Fresh && it.Kind == "earbuds" && it.Buds != null && it.Buds.HasAnyReading
                        && !String.Equals(ebMode, "lowest", StringComparison.OrdinalIgnoreCase);
                });
            bool committed = CommitPixels(commitHandle, physicalLocation, logicalSize, dpiScale, 255, delegate(Graphics g, SizeF sz) {
                if (!vertical && !usePrecisionHorizontal) {
                    microAnim.PaintHorizontalTaskbarPill(g, new RectangleF(0f, 0f, sz.Width, sz.Height), flatStyle, semanticMode, cfg.ShowIcons, currentBackdrop, surfaceMode, cfg.OpacityPercent, nowMs, lastSpotP, lastEventT, cfg.CustomBackgroundColor, cfg.CustomTextColor, effectiveLayoutMode, ebMode, offlineMode, cfg.UseStudioShell);
                } else {
                    TaskbarOverlayRenderer.Paint(g, sz, items, cfg.ShowIcons, palette, dark, vertical, currentBackdrop, surfaceMode, cfg.OpacityPercent, semanticMode, cfg.CustomBackgroundColor, cfg.CustomTextColor, offlineMode, flatStyle, cfg.UseStudioShell);
                }
            }, out commitErr);
            if (IsDisposed || Disposing) return;

            if (!committed) {
                HideOverlayWindow();
                lastCommitError = commitErr;
                var cAction = recoveryPolicy.ObserveCommitResult(false, commitErr);
                if (cAction == TaskbarOverlayRecoveryAction.RecreateHandle && recreateRequested != null) {
                    SafeDiagnostic.Transition("taskbar_overlay", "recreate_commit_failed_err=" + commitErr + "#" + recoveryPolicy.RecreateCount);
                    recreateRequested("commit_failed");
                    return;
                }
                UpdatePlacement(new TaskbarOverlayPlacement {
                    CanDisplay = false,
                    StatusCode = "commit_failed",
                    StatusMessage = Localization.Format("taskbar.status.commit_failed", "任务栏浮层像素提交失败（Win32 错误 {0}），已自动恢复托盘图标；可在「诊断与反馈」点击「重建浮层」重试。", commitErr)
                });
                return;
            }

            if (!Visible) Show();
            if (IsDisposed || Disposing) return;
            IntPtr postShowHandle = Handle;
            if (postShowHandle != commitHandle) {
                // Guard against handle recreation during Show(): re-commit pixels to the new handle before showing.
                commitHandle = postShowHandle;
                int retryErr;
                bool retryCommitted = CommitPixels(commitHandle, physicalLocation, logicalSize, dpiScale, 255, delegate(Graphics g, SizeF sz) {
                    if (!vertical && !usePrecisionHorizontal) {
                        microAnim.PaintHorizontalTaskbarPill(g, new RectangleF(0f, 0f, sz.Width, sz.Height), flatStyle, semanticMode, cfg.ShowIcons, currentBackdrop, surfaceMode, cfg.OpacityPercent, nowMs, lastSpotP, lastEventT, cfg.CustomBackgroundColor, cfg.CustomTextColor, effectiveLayoutMode, ebMode, offlineMode, cfg.UseStudioShell);
                    } else {
                        TaskbarOverlayRenderer.Paint(g, sz, items, cfg.ShowIcons, palette, dark, vertical, currentBackdrop, surfaceMode, cfg.OpacityPercent, semanticMode, cfg.CustomBackgroundColor, cfg.CustomTextColor, offlineMode, flatStyle, cfg.UseStudioShell);
                    }
                }, out retryErr);
                if (IsDisposed || Disposing) return;
                if (!retryCommitted) {
                    HideOverlayWindow();
                    lastCommitError = retryErr;
                    var cAction = recoveryPolicy.ObserveCommitResult(false, retryErr);
                    if (cAction == TaskbarOverlayRecoveryAction.RecreateHandle && recreateRequested != null) {
                        SafeDiagnostic.Transition("taskbar_overlay", "recreate_commit_failed_err=" + retryErr + "#" + recoveryPolicy.RecreateCount);
                        recreateRequested("commit_failed");
                        return;
                    }
                    UpdatePlacement(new TaskbarOverlayPlacement {
                        CanDisplay = false,
                        StatusCode = "commit_failed",
                        StatusMessage = Localization.Format("taskbar.status.commit_failed", "任务栏浮层像素提交失败（Win32 错误 {0}），已自动恢复托盘图标；可在「诊断与反馈」点击「重建浮层」重试。", retryErr)
                    });
                    return;
                }
            }
            lastCommitError = 0;
            recoveryPolicy.ObserveCommitResult(true, 0);
            if (!IsWindowVisible(commitHandle)) ShowWindow(commitHandle, SW_SHOWNOACTIVATE);
            if (forceZBounce) {
                PromoteAboveTaskbar(true, gentleLiftOnly);
            } else {
                // Lift gently with HWND_TOPMOST first; avoid blind NOTOPMOST->TOPMOST bounce flash on show/fullscreen restore.
                PromoteAboveTaskbar(false, gentleLiftOnly);
                if (wasHidden && useNativeForegroundHook && IsTaskbarAboveSelf()) {
                    PromoteAboveTaskbar(true, false);
                }
            }
            overlayVisible = true;
            lastCommittedHandle = commitHandle;
            lastRenderKey = renderKey;
            if (recoveringFromFullscreen) {
                fullscreenExitGraceUntilMs = animClock.ElapsedMilliseconds + FullscreenExitGraceMs;
                backdropDebouncer.Request(DateTime.UtcNow);
                SyncWatchTimer(activeWatchMs, true);
                if (useNativeForegroundHook) {
                    ArmSettleTimer(FullscreenSettleIntervalsMs);
                }
            }
            if (!behindTaskbar) recoveryPolicy.RecordHealthyFrame();
            UpdatePlacement(placement);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                UninstallForegroundHook();
                watchTimer.Stop();
                eventRefreshTimer.Stop();
                startupVerifyTimer.Stop();
                flyoutSettleTimer.Stop();
                fullscreenSettleTimer.Stop();
                backdropConfirmTimer.Stop();
                StopMicroAnimMotion();
            }
            base.Dispose(disposing);
            if (disposing) {
                watchTimer.Dispose();
                eventRefreshTimer.Dispose();
                startupVerifyTimer.Dispose();
                flyoutSettleTimer.Dispose();
                fullscreenSettleTimer.Dispose();
                backdropConfirmTimer.Dispose();
                ClearAndDisposeMenuItems(contextMenu.Items);
                contextMenu.Dispose();
                surface.Dispose();
            }
        }
    }

    internal sealed class TaskbarBatteryOverlayController : IDisposable {
        readonly TrayContext owner;
        readonly Func<TaskbarEnvironmentSnapshot> probeOverride;
        readonly TaskbarOverlayCommitFunc commitOverride;
        readonly TaskbarOverlayRecoveryPolicy recoveryPolicy = new TaskbarOverlayRecoveryPolicy();
        readonly Dictionary<string, TaskbarOverlayRecoveryPolicy> secondaryPolicies = new Dictionary<string, TaskbarOverlayRecoveryPolicy>(StringComparer.OrdinalIgnoreCase);
        readonly List<TaskbarBatteryOverlayForm> secondaryForms = new List<TaskbarBatteryOverlayForm>();
        System.Windows.Forms.Timer postUpdateTimer;
        TaskbarBatteryOverlayForm form;
        bool disposed;
        bool recreating;
        bool primaryRecreatePending;
        int recreateCount;
        string lastRecoveryReason;
        bool lastIndependentMode;

        internal TaskbarBatteryOverlayController(
            TrayContext owner,
            Func<TaskbarEnvironmentSnapshot> probeOverride = null,
            TaskbarOverlayCommitFunc commitOverride = null) {
            this.owner = owner;
            this.probeOverride = probeOverride;
            this.commitOverride = commitOverride;
        }

        internal bool IsRunning { get { return !disposed && form != null && !form.IsDisposed; } }
        internal TaskbarBatteryOverlayForm ActiveForm { get { return IsRunning ? form : null; } }
        internal int RecreateCount { get { return recreateCount; } }
        internal string LastRecoveryReason { get { return lastRecoveryReason; } }

        internal string StatusCode {
            get {
                if (disposed || form == null || form.IsDisposed) return "disabled";
                return form.LastPlacement != null ? form.LastPlacement.StatusCode : "disabled";
            }
        }

        internal string StatusMessage {
            get {
                if (disposed || form == null || form.IsDisposed) return Localization.T("taskbar.status.default_off", "默认关闭 · 开启后在主屏任务栏通知区旁以独立无焦点浮层显示（支持底部/顶部/左/右侧）");
                return form.LastPlacement != null ? form.LastPlacement.StatusMessage : Localization.T("taskbar.status.initializing", "初始化中");
            }
        }

        internal string ShortStatusLabel {
            get {
                string code = StatusCode;
                if (code == "disabled") return Localization.T("taskbar.short.disabled", "未开启");
                if (code == "ready") return Localization.T("taskbar.short.ready", "正常绘制");
                if (code == "ready_avoided") return Localization.T("taskbar.short.ready_avoided", "正常绘制（已避让）");
                if (code == "ready_crowded_stacked") return Localization.T("taskbar.short.crowded_stacked", "拥挤退避（上下窄版）");
                if (code == "ready_crowded_compact") return Localization.T("taskbar.short.crowded_compact", "拥挤退避（极简微环）");
                if (code == "crowded_hidden") return Localization.T("taskbar.short.crowded_hidden", "拥挤隐藏（已回落托盘）");
                if (code == "fullscreen_hidden") return Localization.T("taskbar.short.fullscreen_hidden", "全屏自动隐藏");
                if (code == "commit_failed") return Localization.T("taskbar.short.commit_failed", "像素提交失败");
                if (code == "zorder_occluded") return Localization.T("taskbar.short.zorder_occluded", "被任务栏遮挡");
                if (code == "dwm_cloaked") return Localization.T("taskbar.short.dwm_cloaked", "被系统合成隐藏");
                return Localization.T("taskbar.short.degraded", "已自动降级");
            }
        }

        internal static List<string> ResolveTargetMonitors(TaskbarOverlaySettings cfg, Screen[] screens) {
            var targets = new List<string>();
            if (cfg == null) return targets;
            if (cfg.MirrorOtherMonitors) {
                targets.Add(String.IsNullOrWhiteSpace(cfg.MonitorDeviceName) ? null : cfg.MonitorDeviceName.Trim());
                return targets;
            }
            if (screens == null || screens.Length == 0) {
                targets.Add(null);
                return targets;
            }
            // Primary first, then each enabled secondary monitor for independent per-screen overlays.
            for (int i = 0; i < screens.Length; i++) {
                if (screens[i] != null && screens[i].Primary && cfg.EffectiveMonitorEnabled(screens[i].DeviceName)) {
                    targets.Add(screens[i].DeviceName);
                }
            }
            for (int i = 0; i < screens.Length; i++) {
                if (screens[i] != null && !screens[i].Primary && cfg.EffectiveMonitorEnabled(screens[i].DeviceName)) {
                    targets.Add(screens[i].DeviceName);
                }
            }
            if (targets.Count == 0) targets.Add(null);
            return targets;
        }

        internal string DiagnosticText {
            get {
                var cfg = DeviceSettings.Current.TaskbarOverlay;
                bool enabled = cfg != null && cfg.Enabled;
                if (!enabled && StatusCode == "disabled") return Localization.T("taskbar.diag.not_enabled", "未启用");
                var sb = new System.Text.StringBuilder();
                sb.Append(enabled ? Localization.T("taskbar.diag.enabled", "已启用") : Localization.T("taskbar.diag.disabled", "已关闭"))
                  .Append(" | ").Append(Localization.T("taskbar.diag.state_prefix", "状态=")).Append(StatusCode)
                  .Append(" | ").Append(Localization.T("taskbar.diag.visible_prefix", "可见=")).Append(ActiveForm != null && ActiveForm.OverlayVisible ? Localization.T("taskbar.diag.yes", "是") : Localization.T("taskbar.diag.no", "否"));
                if (ActiveForm != null && ActiveForm.LastCommitError != 0) {
                    sb.Append(" | ").Append(Localization.T("taskbar.diag.win32_error_prefix", "Win32错误=")).Append(ActiveForm.LastCommitError);
                }
                if (recreateCount > 0) {
                    sb.Append(" | ").Append(Localization.T("taskbar.diag.recreate_prefix", "重建=")).Append(recreateCount);
                    if (!String.IsNullOrEmpty(lastRecoveryReason)) sb.Append("(").Append(lastRecoveryReason).Append(")");
                }
                sb.Append(" | ").Append(StatusMessage);
                return sb.ToString();
            }
        }

        internal void ApplySettings() {
            if (disposed) return;
            var cfg = DeviceSettings.Current.TaskbarOverlay;
            if (cfg == null || !cfg.Enabled) {
                primaryRecreatePending = false;
                StopPostUpdateTimer();
                recoveryPolicy.ResetForManualRecreate();
                ResetSecondaryPolicies();
                CloseForm();
                SystemMonitorSampler.SetEnabled(false, false);
                return;
            }
            bool independent = !cfg.MirrorOtherMonitors;
            string expectedPrimaryTarget = null;
            if (probeOverride == null && independent) {
                var targets = ResolveTargetMonitors(cfg, Screen.AllScreens);
                expectedPrimaryTarget = targets.Count > 0 ? targets[0] : null;
            }
            bool primaryTargetChanged = probeOverride == null && form != null && !form.IsDisposed
                && !PrimaryTargetMatches(form.FixedMonitorDeviceName, expectedPrimaryTarget);
            if (form == null || form.IsDisposed || independent != lastIndependentMode || primaryTargetChanged) {
                CloseForm();
                CreateAndStartForm();
            } else {
                form.RefreshNow();
                SyncSecondaryForms(cfg);
            }
        }

        internal bool RecreateOverlay(string reason, bool resetBudget = false) {
            if (disposed || recreating) return false;
            var cfg = DeviceSettings.Current.TaskbarOverlay;
            if (cfg == null || !cfg.Enabled) {
                CloseForm();
                return false;
            }
            recreating = true;
            primaryRecreatePending = false;
            try {
                if (resetBudget) {
                    recoveryPolicy.ResetForManualRecreate();
                    ResetSecondaryPolicies();
                }
                recreateCount++;
                lastRecoveryReason = String.IsNullOrEmpty(reason) ? "manual" : reason;
                SafeDiagnostic.Transition("taskbar_overlay", "recreate:" + lastRecoveryReason + "#" + recreateCount);
                CloseForm();
                CreateAndStartForm();
            } finally {
                recreating = false;
            }
            if (owner != null) owner.NotifyTaskbarOverlayStatusChanged();
            return IsRunning;
        }

        internal void SchedulePostUpdateRecovery(int delayMs = 1200) {
            if (disposed) return;
            var cfg = DeviceSettings.Current.TaskbarOverlay;
            if (cfg == null || !cfg.Enabled) return;
            StopPostUpdateTimer();
            int interval = Math.Max(50, delayMs);
            postUpdateTimer = new System.Windows.Forms.Timer { Interval = interval };
            postUpdateTimer.Tick += delegate {
                StopPostUpdateTimer();
                if (!disposed) RecreateOverlay("post_update", true);
            };
            postUpdateTimer.Start();
        }

        internal void NotifyDataChanged() {
            if (disposed || form == null || form.IsDisposed) return;
            form.RefreshNow();
            for (int i = 0; i < secondaryForms.Count; i++) {
                if (secondaryForms[i] != null && !secondaryForms[i].IsDisposed) secondaryForms[i].RefreshNow();
            }
        }

        internal void NotifyThemeChanged() {
            if (disposed || form == null || form.IsDisposed) return;
            Style.InvalidateTheme();
            BackdropColorSampler.InvalidateTaskbarCache();
            form.InvalidateBackdrop();
            form.RefreshNow();
            for (int i = 0; i < secondaryForms.Count; i++) {
                if (secondaryForms[i] != null && !secondaryForms[i].IsDisposed) {
                    secondaryForms[i].InvalidateBackdrop();
                    secondaryForms[i].RefreshNow();
                }
            }
        }

        internal void NotifyFirstAdapted(string deviceId) {
            if (disposed || form == null || form.IsDisposed) return;
            form.NotifyFirstAdapted(deviceId);
            for (int i = 0; i < secondaryForms.Count; i++) {
                if (secondaryForms[i] != null && !secondaryForms[i].IsDisposed) secondaryForms[i].NotifyFirstAdapted(deviceId);
            }
        }

        internal void NotifyPopupStateChanged() {
            if (disposed || form == null || form.IsDisposed) return;
            form.RefreshNow(false);
            for (int i = 0; i < secondaryForms.Count; i++) {
                if (secondaryForms[i] != null && !secondaryForms[i].IsDisposed) secondaryForms[i].RefreshNow(false);
            }
        }

        internal void NotifyTaskbarRecreated() {
            if (disposed) return;
            var cfg = DeviceSettings.Current.TaskbarOverlay;
            if (cfg == null || !cfg.Enabled) return;
            RecreateOverlay("taskbar_created", true);
        }

        internal static bool PrimaryTargetMatches(string activeMonitor, string expectedMonitor) {
            string a = String.IsNullOrWhiteSpace(activeMonitor) ? "" : activeMonitor.Trim();
            string b = String.IsNullOrWhiteSpace(expectedMonitor) ? "" : expectedMonitor.Trim();
            return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        internal TaskbarOverlayRecoveryPolicy GetSecondaryPolicy(string monitorDeviceName) {
            string key = String.IsNullOrWhiteSpace(monitorDeviceName) ? "" : monitorDeviceName.Trim();
            TaskbarOverlayRecoveryPolicy policy;
            if (!secondaryPolicies.TryGetValue(key, out policy)) {
                policy = new TaskbarOverlayRecoveryPolicy();
                secondaryPolicies[key] = policy;
            }
            return policy;
        }

        void ResetSecondaryPolicies() {
            foreach (var pair in secondaryPolicies) {
                pair.Value.ResetForManualRecreate();
            }
            secondaryPolicies.Clear();
        }

        void CreateAndStartForm() {
            var cfg = DeviceSettings.Current.TaskbarOverlay ?? new TaskbarOverlaySettings();
            lastIndependentMode = !cfg.MirrorOtherMonitors;
            var targets = ResolveTargetMonitors(cfg, Screen.AllScreens);
            string primaryTarget = (!cfg.MirrorOtherMonitors && targets.Count > 0) ? targets[0] : null;
            form = new TaskbarBatteryOverlayForm(owner, probeOverride, commitOverride, recoveryPolicy, delegate(string reason) {
                RequestPrimaryRecreate(reason);
            }, probeOverride != null ? null : primaryTarget);
            form.StartWatching();
            if (probeOverride == null && !cfg.MirrorOtherMonitors && targets.Count > 1) {
                for (int i = 1; i < targets.Count; i++) {
                    var sec = CreateSecondaryForm(targets[i]);
                    secondaryForms.Add(sec);
                    sec.StartWatching();
                }
            }
        }

        TaskbarBatteryOverlayForm CreateSecondaryForm(string monitorDeviceName) {
            TaskbarBatteryOverlayForm secondary = null;
            secondary = new TaskbarBatteryOverlayForm(owner, null, commitOverride, GetSecondaryPolicy(monitorDeviceName), delegate(string reason) {
                RecreateSecondaryForm(secondary, reason);
            }, monitorDeviceName);
            return secondary;
        }

        internal TaskbarBatteryOverlayForm RebuildSingleSecondaryForm(TaskbarBatteryOverlayForm original, List<string> targets) {
            if (disposed || original == null || original.IsDisposed) return null;
            string monitorDeviceName = original.FixedMonitorDeviceName;
            int i = targets.FindIndex(m => PrimaryTargetMatches(m, monitorDeviceName)) - 1;
            if (i < 0 || i >= secondaryForms.Count || !ReferenceEquals(secondaryForms[i], original)) return null;

            try { original.Close(); } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_overlay", "sec_close_err:" + ex.GetType().Name); }
            if (!original.IsDisposed) {
                try { original.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_overlay", "sec_dispose_err:" + ex.GetType().Name); }
            }
            // Keep the target order used by SyncSecondaryForms, even for the first of several secondaries.
            var replacement = CreateSecondaryForm(monitorDeviceName);
            secondaryForms[i] = replacement;
            return replacement;
        }

        void RecreateSecondaryForm(TaskbarBatteryOverlayForm original, string reason) {
            if (disposed || recreating || original == null || String.IsNullOrEmpty(original.FixedMonitorDeviceName)) return;
            Action runRebuild = delegate {
                if (disposed || recreating || original.IsDisposed || !secondaryForms.Contains(original)) return;
                var cfg = DeviceSettings.Current.TaskbarOverlay;
                if (cfg == null || !cfg.Enabled || cfg.MirrorOtherMonitors) return;
                recreating = true;
                try {
                    var replacement = RebuildSingleSecondaryForm(original, ResolveTargetMonitors(cfg, Screen.AllScreens));
                    if (replacement == null) return;
                    SafeDiagnostic.Transition("taskbar_overlay", "recreate_secondary:" + (reason ?? "auto"));
                    replacement.StartWatching();
                } finally {
                    recreating = false;
                }
            };
            // Defer off the calling secondary form's render stack so we never Dispose() a form synchronously inside its own Tick.
            if (form != null && !form.IsDisposed && form.IsHandleCreated) {
                try {
                    form.BeginInvoke((MethodInvoker)delegate { runRebuild(); });
                    return;
                } catch (ObjectDisposedException ex) {
                    SafeDiagnostic.Transition("taskbar_overlay", "sec_defer_err:" + ex.GetType().Name);
                } catch (InvalidOperationException ex) {
                    SafeDiagnostic.Transition("taskbar_overlay", "sec_defer_err:" + ex.GetType().Name);
                }
            }
            runRebuild();
        }

        void RequestPrimaryRecreate(string reason) {
            if (disposed || recreating || primaryRecreatePending) return;
            // In live WinForms mode, defer recreation off the calling form's watchTimer/WndProc stack so we never
            // Dispose() the primary form synchronously inside its own Tick; preserve synchronous behavior for mocked probes.
            if (probeOverride == null && form != null && !form.IsDisposed && form.IsHandleCreated) {
                var capturedForm = form;
                primaryRecreatePending = true;
                try {
                    capturedForm.BeginInvoke((MethodInvoker)delegate {
                        primaryRecreatePending = false;
                        if (!disposed && ReferenceEquals(form, capturedForm)) RecreateOverlay(reason, false);
                    });
                    return;
                } catch (ObjectDisposedException ex) {
                    primaryRecreatePending = false;
                    SafeDiagnostic.Transition("taskbar_overlay", "primary_defer_err:" + ex.GetType().Name);
                } catch (InvalidOperationException ex) {
                    primaryRecreatePending = false;
                    SafeDiagnostic.Transition("taskbar_overlay", "primary_defer_err:" + ex.GetType().Name);
                }
            }
            if (!disposed) RecreateOverlay(reason, false);
        }

        internal static bool SecondaryTargetsMatch(IList<string> activeMonitors, IList<string> allTargetMonitors) {
            int expectedSecondary = allTargetMonitors == null ? 0 : Math.Max(0, allTargetMonitors.Count - 1);
            int actualCount = activeMonitors == null ? 0 : activeMonitors.Count;
            if (actualCount != expectedSecondary) return false;
            for (int i = 0; i < expectedSecondary; i++) {
                if (!String.Equals(activeMonitors[i], allTargetMonitors[i + 1], StringComparison.OrdinalIgnoreCase)) {
                    return false;
                }
            }
            return true;
        }

        void SyncSecondaryForms(TaskbarOverlaySettings cfg, bool forceRebuild = false) {
            if (probeOverride != null || cfg == null || cfg.MirrorOtherMonitors) {
                CloseSecondaryForms();
                return;
            }
            var targets = ResolveTargetMonitors(cfg, Screen.AllScreens);
            var activeMonitors = new List<string>(secondaryForms.Count);
            bool anyDisposed = false;
            for (int i = 0; i < secondaryForms.Count; i++) {
                var sf = secondaryForms[i];
                if (sf == null || sf.IsDisposed) { anyDisposed = true; break; }
                activeMonitors.Add(sf.FixedMonitorDeviceName);
            }
            if (forceRebuild || anyDisposed || !SecondaryTargetsMatch(activeMonitors, targets)) {
                CloseSecondaryForms();
                for (int i = 1; i < targets.Count; i++) {
                    var sec = CreateSecondaryForm(targets[i]);
                    secondaryForms.Add(sec);
                    sec.StartWatching();
                }
            } else {
                for (int i = 0; i < secondaryForms.Count; i++) {
                    if (secondaryForms[i] != null && !secondaryForms[i].IsDisposed) secondaryForms[i].RefreshNow();
                }
            }
        }

        void CloseSecondaryForms() {
            for (int i = 0; i < secondaryForms.Count; i++) {
                var sf = secondaryForms[i];
                if (sf != null && !sf.IsDisposed) {
                    try { sf.Close(); } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_overlay", "sec_close_err:" + ex.GetType().Name); }
                    try { sf.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_overlay", "sec_dispose_err:" + ex.GetType().Name); }
                }
            }
            secondaryForms.Clear();
        }

        void StopPostUpdateTimer() {
            var timer = postUpdateTimer;
            postUpdateTimer = null;
            if (timer != null) {
                try { timer.Stop(); } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_overlay", "stop_timer:" + ex.GetType().Name); }
                try { timer.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_overlay", "dispose_timer:" + ex.GetType().Name); }
            }
        }

        void CloseForm() {
            primaryRecreatePending = false;
            CloseSecondaryForms();
            var current = form;
            form = null;
            if (current != null && !current.IsDisposed) {
                try { current.Close(); } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_overlay", "close_form:" + ex.GetType().Name); }
                try { current.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("taskbar_overlay", "dispose_form:" + ex.GetType().Name); }
            }
        }

        public void Dispose() {
            if (disposed) return;
            disposed = true;
            primaryRecreatePending = false;
            StopPostUpdateTimer();
            CloseForm();
        }
    }
}
