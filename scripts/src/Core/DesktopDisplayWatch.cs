using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace AtkBatteryTray {
    internal enum DisplayObstruction { None, Maximized, Fullscreen, UncertainFullscreen }

    internal enum WidgetVisibilityMode { Normal, EdgeStrip, Hidden }

    internal sealed class ForegroundSnapshot {
        internal bool HasWindow;
        internal bool IsOwnProcess;
        internal bool IsShellOrDesktop;
        internal bool IsVisible;
        internal bool IsMinimized;
        internal bool IsZoomed;
        internal bool SameMonitor;
        internal Rectangle WindowRect;
        internal Rectangle MonitorBounds;
        internal Rectangle MonitorWorkArea;
        internal int NotificationState; // SHQueryUserNotificationState: 2=BUSY, 3=D3D_FULLSCREEN, 4=PRESENTATION, 5=ACCEPTS
    }

    // Layered fullscreen and maximized window detection.
    // Conceptually follows BrimDeck's DisplayWatch user-facing behavior (Apache-2.0);
    // implemented cleanly in Win32/WinForms with pure testable decision logic.
    internal static class DesktopDisplayWatch {
        [StructLayout(LayoutKind.Sequential)]
        struct NativeRect {
            internal int Left, Top, Right, Bottom;
            internal Rectangle ToRectangle() { return Rectangle.FromLTRB(Left, Top, Right, Bottom); }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct NativePoint {
            internal int X, Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MonitorInfo {
            internal int Size;
            internal NativeRect Monitor;
            internal NativeRect Work;
            internal uint Flags;
        }

        const uint MONITOR_DEFAULTTOPRIMARY = 1;
        const uint MONITOR_DEFAULTTONEAREST = 2;

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
        const uint GA_ROOTOWNER = 3;
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetDesktopWindow();
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsZoomed(IntPtr hwnd);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool GetProcessTimes(IntPtr hProcess, out long creationTime, out long exitTime, out long kernelTime, out long userTime);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool QueryFullProcessImageName(IntPtr hProcess, uint flags, StringBuilder exeName, ref uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool CloseHandle(IntPtr hObject);
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        struct FlyoutPidCacheEntry {
            internal long CachedAtMs;
            internal long CreationTime;
            internal bool Trusted;
        }
        static readonly object FlyoutPidCacheGate = new object();
        static readonly System.Collections.Generic.Dictionary<uint, FlyoutPidCacheEntry> FlyoutPidCache = new System.Collections.Generic.Dictionary<uint, FlyoutPidCacheEntry>();
        static readonly string SystemWindowsRoot = ResolveWindowsRoot();

        static long MonotonicMilliseconds() {
            return Math.Max(1L, Stopwatch.GetTimestamp() / Math.Max(1L, Stopwatch.Frequency / 1000L));
        }

        static string ResolveWindowsRoot() {
            try {
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!String.IsNullOrWhiteSpace(win)) return win.TrimEnd('\\') + "\\";
            } catch (Exception ex) {
                AtkBattery.SafeDiagnostic.Transition("display_watch", "win_root:" + ex.GetType().Name);
                return null;
            }
            return null;
        }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetClassName(IntPtr hwnd, StringBuilder text, int maxCount);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr MonitorFromPoint(NativePoint pt, uint flags);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo info);
        [DllImport("dwmapi.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out NativeRect rect, int size);
        [DllImport("shell32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int SHQueryUserNotificationState(out int state);

        internal static bool TryGetMonitorRects(IntPtr hwnd, out IntPtr hMonitor, out Rectangle monitorBounds, out Rectangle workArea) {
            hMonitor = IntPtr.Zero;
            monitorBounds = Rectangle.Empty;
            workArea = Rectangle.Empty;
            if (hwnd == IntPtr.Zero) return false;
            try {
                hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                if (hMonitor == IntPtr.Zero) return false;
                var mi = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
                if (!GetMonitorInfo(hMonitor, ref mi)) return false;
                monitorBounds = mi.Monitor.ToRectangle();
                workArea = mi.Work.ToRectangle();
                return monitorBounds.Width > 0 && monitorBounds.Height > 0;
            } catch (Exception ex) {
                AtkBattery.SafeDiagnostic.Transition("display_watch", "mon_hwnd:" + ex.GetType().Name);
                return false;
            }
        }

        internal static bool TryGetMonitorRectsForScreen(Screen screen, out IntPtr hMonitor, out Rectangle monitorBounds, out Rectangle workArea) {
            hMonitor = IntPtr.Zero;
            monitorBounds = Rectangle.Empty;
            workArea = Rectangle.Empty;
            try {
                NativePoint pt = screen != null
                    ? new NativePoint { X = screen.Bounds.Left + screen.Bounds.Width / 2, Y = screen.Bounds.Top + screen.Bounds.Height / 2 }
                    : new NativePoint { X = 0, Y = 0 };
                hMonitor = MonitorFromPoint(pt, screen != null ? MONITOR_DEFAULTTONEAREST : MONITOR_DEFAULTTOPRIMARY);
                if (hMonitor == IntPtr.Zero) return false;
                var mi = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
                if (!GetMonitorInfo(hMonitor, ref mi)) return false;
                monitorBounds = mi.Monitor.ToRectangle();
                workArea = mi.Work.ToRectangle();
                return monitorBounds.Width > 0 && monitorBounds.Height > 0;
            } catch (Exception ex) {
                AtkBattery.SafeDiagnostic.Transition("display_watch", "mon_screen:" + ex.GetType().Name);
                return false;
            }
        }

        static readonly int OwnProcessId = Process.GetCurrentProcess().Id;

        internal static bool IsShellClassName(string className) {
            if (String.IsNullOrEmpty(className)) return false;
            return className == "Progman" || className == "WorkerW" ||
                className == "Shell_TrayWnd" || className == "Shell_SecondaryTrayWnd" ||
                IsShellFlyoutClassName(className) || className == "MultitaskingViewFrame";
        }

        internal static bool IsTaskbarClassName(string className) {
            if (String.IsNullOrEmpty(className)) return false;
            return String.Equals(className, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(className, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsShellFlyoutClassName(string className) {
            if (String.IsNullOrEmpty(className)) return false;
            return className == "Windows.UI.Core.CoreWindow" ||
                className == "NotifyIconOverflowWindow" ||
                className == "ControlCenterWindow" ||
                className == "XamlExplorerHostIslandWindow" ||
                className == "TopLevelWindowForOverflowXamlIsland" ||
                className == "Shell_InputSwitchTopLevelWindow" ||
                className == "Shell_InputSwitchDismissOverlayWindow" ||
                className == "MultitaskingViewFrame" ||
                className == "#32768" ||
                className == "Xaml_WindowedPopupClass" ||
                className == "Microsoft.UI.Content.PopupWindowSiteBridge" ||
                className == "Microsoft.UI.Content.DesktopChildSiteBridge";
        }

        internal static bool IsShellFlyoutProcessName(string processName) {
            if (String.IsNullOrEmpty(processName)) return false;
            return String.Equals(processName, "ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(processName, "ShellHost.exe", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(processName, "StartMenuExperienceHost.exe", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(processName, "SearchHost.exe", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsAsciiDriveQualifiedPath(string path) {
            if (String.IsNullOrEmpty(path) || path.Length < 3) return false;
            char drive = path[0];
            bool isAsciiLetter = (drive >= 'A' && drive <= 'Z') || (drive >= 'a' && drive <= 'z');
            return isAsciiLetter && path[1] == ':' && path[2] == '\\';
        }

        internal static bool IsFlyoutPidCacheHit(long cachedAtMs, long cachedCreationTime, long nowMs, long currentCreationTime) {
            if (cachedCreationTime <= 0 || currentCreationTime <= 0) return false;
            if (cachedCreationTime != currentCreationTime) return false;
            long ageMs = nowMs - cachedAtMs;
            return ageMs >= 0 && ageMs < 3000;
        }

        internal static bool IsTrustedWindowsFlyoutImage(string fullPath, string windowsRoot) {
            if (String.IsNullOrWhiteSpace(fullPath) || String.IsNullOrWhiteSpace(windowsRoot)) return false;
            if (fullPath.IndexOf('/') >= 0 || windowsRoot.IndexOf('/') >= 0) return false;
            for (int i = 0; i < fullPath.Length; i++) if (fullPath[i] < 0x20) return false;
            for (int i = 0; i < windowsRoot.Length; i++) if (windowsRoot[i] < 0x20) return false;
            if (!IsAsciiDriveQualifiedPath(fullPath) || !IsAsciiDriveQualifiedPath(windowsRoot)) return false;
            string canonicalPath;
            string canonicalRoot;
            try {
                canonicalPath = Path.GetFullPath(fullPath);
                canonicalRoot = Path.GetFullPath(windowsRoot).TrimEnd('\\') + "\\";
            } catch (Exception ex) {
                AtkBattery.SafeDiagnostic.Transition("display_watch", "flyout_path_norm:" + ex.GetType().Name);
                return false;
            }
            if (!IsAsciiDriveQualifiedPath(canonicalPath) || !IsAsciiDriveQualifiedPath(canonicalRoot)) return false;
            if (!canonicalPath.StartsWith(canonicalRoot, StringComparison.OrdinalIgnoreCase)) return false;
            string relative = canonicalPath.Substring(canonicalRoot.Length);
            bool inTrustedSubdir = false;
            if (relative.StartsWith("SystemApps\\", StringComparison.OrdinalIgnoreCase)) {
                inTrustedSubdir = relative.Length > "SystemApps\\".Length;
            } else if (relative.StartsWith("System32\\", StringComparison.OrdinalIgnoreCase)) {
                inTrustedSubdir = relative.IndexOf('\\', "System32\\".Length) < 0;
            } else if (relative.StartsWith("SysWOW64\\", StringComparison.OrdinalIgnoreCase)) {
                inTrustedSubdir = relative.IndexOf('\\', "SysWOW64\\".Length) < 0;
            }
            if (!inTrustedSubdir) return false;
            string fileName = Path.GetFileName(canonicalPath);
            return IsShellFlyoutProcessName(fileName);
        }

        internal static bool IsShellFlyoutProcess(IntPtr hwnd) {
            if (hwnd == IntPtr.Zero) return false;
            uint pid = 0;
            GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0 || (int)pid == OwnProcessId) return false;
            long nowMs = MonotonicMilliseconds();
            bool matched = false;
            IntPtr hProc = IntPtr.Zero;
            try {
                hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProc == IntPtr.Zero) return false;
                long creationTime, exitTime, kernelTime, userTime;
                bool hasCreationTime = GetProcessTimes(hProc, out creationTime, out exitTime, out kernelTime, out userTime) && creationTime > 0;
                if (hasCreationTime) {
                    lock (FlyoutPidCacheGate) {
                        FlyoutPidCacheEntry cached;
                        if (FlyoutPidCache.TryGetValue(pid, out cached) &&
                            IsFlyoutPidCacheHit(cached.CachedAtMs, cached.CreationTime, nowMs, creationTime)) {
                            return cached.Trusted;
                        }
                    }
                }
                var sb = new StringBuilder(1024);
                uint size = (uint)sb.Capacity;
                bool ok = QueryFullProcessImageName(hProc, 0, sb, ref size);
                if (!ok && Marshal.GetLastWin32Error() == 122) {
                    sb = new StringBuilder(4096);
                    size = (uint)sb.Capacity;
                    ok = QueryFullProcessImageName(hProc, 0, sb, ref size);
                }
                if (ok && size > 0) {
                    int safeLen = (int)Math.Min((uint)sb.Length, size);
                    string fullPath = safeLen > 0 ? sb.ToString(0, safeLen) : "";
                    matched = IsTrustedWindowsFlyoutImage(fullPath, SystemWindowsRoot);
                }
                if (hasCreationTime) {
                    lock (FlyoutPidCacheGate) {
                        if (FlyoutPidCache.Count >= 64) FlyoutPidCache.Clear();
                        FlyoutPidCache[pid] = new FlyoutPidCacheEntry {
                            CachedAtMs = nowMs,
                            CreationTime = creationTime,
                            Trusted = matched
                        };
                    }
                }
            } catch (Exception ex) {
                AtkBattery.SafeDiagnostic.Transition("display_watch", "flyout_proc:" + ex.GetType().Name);
                matched = false;
            } finally {
                if (hProc != IntPtr.Zero) CloseHandle(hProc);
            }
            return matched;
        }

        internal static bool IsTaskbarForeground() {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            var cls = new StringBuilder(128);
            if (GetClassName(fg, cls, cls.Capacity) > 0 && IsTaskbarClassName(cls.ToString())) return true;
            IntPtr rootOwner = GetAncestor(fg, GA_ROOTOWNER);
            if (rootOwner != IntPtr.Zero && rootOwner != fg) {
                cls.Length = 0;
                if (GetClassName(rootOwner, cls, cls.Capacity) > 0 && IsTaskbarClassName(cls.ToString())) return true;
            }
            return false;
        }

        internal static bool IsShellFlyoutForeground() {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            var cls = new StringBuilder(128);
            if (GetClassName(fg, cls, cls.Capacity) > 0 && IsShellFlyoutClassName(cls.ToString())) return true;
            if (IsShellFlyoutProcess(fg)) return true;
            IntPtr rootOwner = GetAncestor(fg, GA_ROOTOWNER);
            if (rootOwner != IntPtr.Zero && rootOwner != fg) {
                cls.Length = 0;
                if (GetClassName(rootOwner, cls, cls.Capacity) > 0 && IsShellFlyoutClassName(cls.ToString())) return true;
                if (IsShellFlyoutProcess(rootOwner)) return true;
            }
            return false;
        }

        internal static IntPtr GetForegroundWindowHandle() {
            return GetForegroundWindow();
        }

        internal static IntPtr GetRootOwnerHandle(IntPtr hwnd) {
            return hwnd == IntPtr.Zero ? IntPtr.Zero : GetAncestor(hwnd, GA_ROOTOWNER);
        }

        internal static bool RectCoversMonitor(Rectangle windowRect, Rectangle monitorBounds) {
            return windowRect.Width > 0 && windowRect.Height > 0 &&
                monitorBounds.Width > 0 && monitorBounds.Height > 0 &&
                (long)windowRect.Left <= (long)monitorBounds.Left + 4L &&
                (long)windowRect.Top <= (long)monitorBounds.Top + 4L &&
                (long)windowRect.Right >= (long)monitorBounds.Right - 4L &&
                (long)windowRect.Bottom >= (long)monitorBounds.Bottom - 4L;
        }

        internal static bool ShouldLocationChangeRefreshOverlay(
            IntPtr changedHwnd,
            IntPtr taskbarHwnd,
            IntPtr foregroundHwnd,
            IntPtr foregroundRootOwner,
            out bool invalidateTaskbarButtons) {
            invalidateTaskbarButtons = false;
            if (changedHwnd == IntPtr.Zero) return false;
            if (taskbarHwnd != IntPtr.Zero && changedHwnd == taskbarHwnd) {
                invalidateTaskbarButtons = true;
                return true;
            }
            if (foregroundHwnd != IntPtr.Zero && changedHwnd == foregroundHwnd) return true;
            if (foregroundRootOwner != IntPtr.Zero && changedHwnd == foregroundRootOwner) return true;
            return false;
        }

        static bool TryReadWindowVisibleRect(IntPtr hwnd, out Rectangle rect) {
            rect = Rectangle.Empty;
            NativeRect nr = new NativeRect();
            try {
                if (DwmGetWindowAttribute(hwnd, 9, out nr, Marshal.SizeOf(typeof(NativeRect))) == 0 &&
                    nr.Right > nr.Left && nr.Bottom > nr.Top) {
                    rect = nr.ToRectangle();
                    return true;
                }
            } catch (EntryPointNotFoundException ex) { AtkBattery.SafeDiagnostic.Transition("display_watch", "dwm_rect_" + ex.GetType().Name); }
              catch (DllNotFoundException ex) { AtkBattery.SafeDiagnostic.Transition("display_watch", "dwm_rect_" + ex.GetType().Name); }
            if (!GetWindowRect(hwnd, out nr)) return false;
            rect = nr.ToRectangle();
            return rect.Width > 0 && rect.Height > 0;
        }

        internal static DisplayObstruction Evaluate(ForegroundSnapshot snap) {
            if (snap == null || !snap.HasWindow) return DisplayObstruction.None;
            if (snap.IsOwnProcess || snap.IsShellOrDesktop || !snap.IsVisible || snap.IsMinimized) return DisplayObstruction.None;
            if (!snap.SameMonitor) return DisplayObstruction.None;

            bool hasValidWindowRect = snap.WindowRect.Width > 0 && snap.WindowRect.Height > 0;
            bool coversFullMonitor = RectCoversMonitor(snap.WindowRect, snap.MonitorBounds);

            if (coversFullMonitor) return DisplayObstruction.Fullscreen;

            bool systemFullscreenHint = snap.NotificationState == 2 || snap.NotificationState == 3 || snap.NotificationState == 4;
            if (systemFullscreenHint) return DisplayObstruction.UncertainFullscreen;

            bool coversWorkArea = hasValidWindowRect && snap.MonitorWorkArea.Width > 0 && snap.MonitorWorkArea.Height > 0 &&
                (long)snap.WindowRect.Left <= (long)snap.MonitorWorkArea.Left + 4L &&
                (long)snap.WindowRect.Top <= (long)snap.MonitorWorkArea.Top + 4L &&
                (long)snap.WindowRect.Right >= (long)snap.MonitorWorkArea.Right - 4L &&
                (long)snap.WindowRect.Bottom >= (long)snap.MonitorWorkArea.Bottom - 4L;

            if (snap.IsZoomed || coversWorkArea) return DisplayObstruction.Maximized;
            return DisplayObstruction.None;
        }

        internal static WidgetVisibilityMode ResolveMode(DisplayObstruction obstruction, string fullscreenPolicy, bool compactOnMaximized) {
            string policy = NormalizePolicy(fullscreenPolicy);
            if (obstruction == DisplayObstruction.Fullscreen) {
                if (policy == "hide") return WidgetVisibilityMode.Hidden;
                if (policy == "edge") return WidgetVisibilityMode.EdgeStrip;
                return WidgetVisibilityMode.Normal;
            }
            if (obstruction == DisplayObstruction.UncertainFullscreen) {
                // Uncertain fullscreen signal never hides permanently; falls back to slim edge strip.
                if (policy == "hide" || policy == "edge") return WidgetVisibilityMode.EdgeStrip;
                return WidgetVisibilityMode.Normal;
            }
            if (obstruction == DisplayObstruction.Maximized && compactOnMaximized) {
                return WidgetVisibilityMode.EdgeStrip;
            }
            return WidgetVisibilityMode.Normal;
        }

        internal static string NormalizePolicy(string policy) {
            if (policy == "edge" || policy == "ignore") return policy;
            return "hide";
        }

        internal static ForegroundSnapshot Capture(Screen widgetScreen) {
            var snap = new ForegroundSnapshot { NotificationState = 5 };
            try {
                int ns;
                if (SHQueryUserNotificationState(out ns) == 0) snap.NotificationState = ns;
            } catch (EntryPointNotFoundException ex) { AtkBattery.SafeDiagnostic.Transition("display_watch", "shquery_" + ex.GetType().Name); }
              catch (DllNotFoundException ex) { AtkBattery.SafeDiagnostic.Transition("display_watch", "shquery_" + ex.GetType().Name); }

            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return snap;
            snap.HasWindow = true;
            IntPtr shellWnd = GetShellWindow();
            IntPtr desktopWnd = GetDesktopWindow();
            if (fg == shellWnd || fg == desktopWnd) {
                snap.IsShellOrDesktop = true;
                return snap;
            }

            uint pid;
            GetWindowThreadProcessId(fg, out pid);
            snap.IsOwnProcess = (int)pid == OwnProcessId;
            if (snap.IsOwnProcess) return snap;

            var cls = new StringBuilder(128);
            if ((GetClassName(fg, cls, cls.Capacity) > 0 && IsShellClassName(cls.ToString())) || IsShellFlyoutProcess(fg)) {
                snap.IsShellOrDesktop = true;
                return snap;
            }

            snap.IsVisible = IsWindowVisible(fg);
            snap.IsMinimized = IsIconic(fg);
            snap.IsZoomed = IsZoomed(fg);
            if (!snap.IsVisible || snap.IsMinimized) return snap;

            Rectangle fgRect;
            if (!TryReadWindowVisibleRect(fg, out fgRect)) return snap;

            snap.WindowRect = fgRect;
            var targetScreen = widgetScreen ?? Screen.PrimaryScreen;
            IntPtr fgMon, targetMon;
            Rectangle fgMonBounds, fgMonWork, targetBounds, targetWork;
            bool gotFgMon = TryGetMonitorRects(fg, out fgMon, out fgMonBounds, out fgMonWork);
            bool gotTargetMon = TryGetMonitorRectsForScreen(targetScreen, out targetMon, out targetBounds, out targetWork);
            if (gotTargetMon) {
                snap.MonitorBounds = targetBounds;
                snap.MonitorWorkArea = targetWork;
            } else if (targetScreen != null) {
                snap.MonitorBounds = targetScreen.Bounds;
                snap.MonitorWorkArea = targetScreen.WorkingArea;
            }
            if (gotFgMon && gotTargetMon) {
                snap.SameMonitor = fgMon == targetMon;
            } else {
                var fgScreen = Screen.FromHandle(fg);
                snap.SameMonitor = fgScreen != null && targetScreen != null && fgScreen.Bounds == targetScreen.Bounds;
            }

            if (!(snap.SameMonitor && RectCoversMonitor(snap.WindowRect, snap.MonitorBounds))) {
                IntPtr rootOwner = GetAncestor(fg, GA_ROOTOWNER);
                if (rootOwner != IntPtr.Zero && rootOwner != fg && rootOwner != shellWnd && rootOwner != desktopWnd) {
                    uint ownerPid;
                    GetWindowThreadProcessId(rootOwner, out ownerPid);
                    if ((int)ownerPid != OwnProcessId && IsWindowVisible(rootOwner) && !IsIconic(rootOwner)) {
                        cls.Length = 0;
                        bool ownerIsShell = (GetClassName(rootOwner, cls, cls.Capacity) > 0 && IsShellClassName(cls.ToString())) ||
                            IsShellFlyoutProcess(rootOwner);
                        Rectangle ownerRect;
                        if (!ownerIsShell && TryReadWindowVisibleRect(rootOwner, out ownerRect)) {
                            IntPtr ownerMon;
                            Rectangle ownerMonBounds, ownerMonWork;
                            bool ownerSameMonitor;
                            if (TryGetMonitorRects(rootOwner, out ownerMon, out ownerMonBounds, out ownerMonWork) && gotTargetMon) {
                                ownerSameMonitor = ownerMon == targetMon;
                            } else {
                                var ownerScreen = Screen.FromHandle(rootOwner);
                                ownerSameMonitor = ownerScreen != null && targetScreen != null && ownerScreen.Bounds == targetScreen.Bounds;
                            }
                            if (ownerSameMonitor && RectCoversMonitor(ownerRect, snap.MonitorBounds)) {
                                snap.WindowRect = ownerRect;
                                snap.SameMonitor = true;
                            }
                        }
                    }
                }
            }
            return snap;
        }

        internal static bool TryGetForegroundProcessInfo(out string processExeName, out bool isFullscreen) {
            processExeName = null;
            isFullscreen = false;
            try {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                if (fg == GetShellWindow() || fg == GetDesktopWindow()) return false;
                uint pid = 0;
                GetWindowThreadProcessId(fg, out pid);
                if (pid == 0 || (int)pid == OwnProcessId) return false;
                var snap = Capture(Screen.FromHandle(fg));
                var obs = Evaluate(snap);
                isFullscreen = obs == DisplayObstruction.Fullscreen || obs == DisplayObstruction.UncertainFullscreen;
                IntPtr hProc = IntPtr.Zero;
                try {
                    hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                    if (hProc != IntPtr.Zero) {
                        var sb = new StringBuilder(512);
                        uint size = (uint)sb.Capacity;
                        if (QueryFullProcessImageName(hProc, 0, sb, ref size) && size > 0) {
                            int safeLen = (int)Math.Min((uint)sb.Length, size);
                            string fullPath = sb.ToString(0, safeLen);
                            processExeName = Path.GetFileName(fullPath);
                        }
                    }
                } finally {
                    if (hProc != IntPtr.Zero) CloseHandle(hProc);
                }
                return !String.IsNullOrEmpty(processExeName) || isFullscreen;
            } catch (Exception ex) {
                AtkBattery.SafeDiagnostic.Transition("display_watch", "fg_proc:" + ex.GetType().Name);
                return false;
            }
        }
    }
}
