using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MyFinderSkinWidget {
    internal static class NativeDpi {
        const uint MONITOR_DEFAULTTONEAREST = 2;
        const int MDT_EFFECTIVE_DPI = 0;

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("shcore.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        internal static float ScaleAt(Point screenPt) {
            try {
                IntPtr hMon = MonitorFromPoint(new POINT { X = screenPt.X, Y = screenPt.Y }, MONITOR_DEFAULTTONEAREST);
                uint dx, dy;
                if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out dx, out dy) == 0 && dx >= 96 && dx <= 480) {
                    return dx / 96f;
                }
            } catch (DllNotFoundException) {
                return 1f;
            } catch (EntryPointNotFoundException) {
                return 1f;
            }
            return 1f;
        }
    }

    internal sealed class DibLayeredSurface : IDisposable {
        const byte AC_SRC_OVER = 0x00;
        const byte AC_SRC_ALPHA = 0x01;
        const int ULW_ALPHA = 0x02;
        const uint DIB_RGB_COLORS = 0;
        const int GWL_EXSTYLE = -20;
        const long WS_EX_LAYERED = 0x00080000L;
        const int ERROR_INVALID_PARAMETER = 87;

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        struct SIZE { public int Width; public int Height; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct BLENDFUNCTION {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DeleteDC(IntPtr hDC);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        static IntPtr GetWindowLongPtrCompat(IntPtr hWnd, int nIndex) {
            return IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));
        }

        static IntPtr SetWindowLongPtrCompat(IntPtr hWnd, int nIndex, IntPtr dwNewLong) {
            return IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
        }

        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        IntPtr bitsPtr = IntPtr.Zero;
        int allocatedW;
        int allocatedH;
        bool disposed;

        static float NormalizeDpiScale(float dpiScale) {
            if (Single.IsNaN(dpiScale) || Single.IsInfinity(dpiScale) || dpiScale <= 0f) return 1f;
            return Math.Max(1f, Math.Min(4f, dpiScale));
        }

        internal static Size ComputePhysicalSize(Size logicalSize, float dpiScale) {
            float s = NormalizeDpiScale(dpiScale);
            double rawW = Math.Ceiling((double)Math.Max(1, logicalSize.Width) * s);
            double rawH = Math.Ceiling((double)Math.Max(1, logicalSize.Height) * s);
            int w = rawW >= 4096.0 ? 4096 : (rawW <= 1.0 ? 1 : (int)rawW);
            int h = rawH >= 4096.0 ? 4096 : (rawH <= 1.0 ? 1 : (int)rawH);
            return new Size(w, h);
        }

        internal static Bitmap RenderToBitmap(Size logicalSize, float dpiScale, Action<Graphics, SizeF> paint) {
            float s = NormalizeDpiScale(dpiScale);
            Size phys = ComputePhysicalSize(logicalSize, s);
            var bmp = new Bitmap(phys.Width, phys.Height, PixelFormat.Format32bppPArgb);
            try {
                using (var g = Graphics.FromImage(bmp)) {
                    g.Clear(Color.Transparent);
                    g.ScaleTransform(s, s);
                    if (paint != null) paint(g, new SizeF(Math.Max(1, logicalSize.Width), Math.Max(1, logicalSize.Height)));
                }
                return bmp;
            } catch {
                bmp.Dispose();
                throw;
            }
        }

        void EnsureBuffer(IntPtr screenDc, int width, int height) {
            if (memDc != IntPtr.Zero && hBitmap != IntPtr.Zero && allocatedW == width && allocatedH == height) return;
            ReleaseBuffer();
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) throw new InvalidOperationException("CreateCompatibleDC failed");

            var bih = new BITMAPINFOHEADER {
                biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = width,
                biHeight = -height, // Top-down DIB matches GDI+ scanline orientation directly
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            hBitmap = CreateDIBSection(screenDc, ref bih, DIB_RGB_COLORS, out bitsPtr, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || bitsPtr == IntPtr.Zero) {
                ReleaseBuffer();
                throw new InvalidOperationException("CreateDIBSection failed");
            }
            oldBitmap = SelectObject(memDc, hBitmap);
            if (oldBitmap == IntPtr.Zero || oldBitmap == new IntPtr(-1)) {
                oldBitmap = IntPtr.Zero;
                ReleaseBuffer();
                throw new InvalidOperationException("SelectObject failed");
            }
            allocatedW = width;
            allocatedH = height;
        }

        internal bool Commit(IntPtr hWnd, Point physicalPos, Size logicalSize, float dpiScale, byte masterAlpha, Action<Graphics, SizeF> paint) {
            if (disposed || hWnd == IntPtr.Zero || !IsWindow(hWnd)) return false;
            float s = NormalizeDpiScale(dpiScale);
            Size phys = ComputePhysicalSize(logicalSize, s);
            IntPtr screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return false;
            try {
                EnsureBuffer(screenDc, phys.Width, phys.Height);
                int stride = phys.Width * 4;
                // Wrap the top-down premultiplied DIB directly so GDI+ writes straight into UpdateLayeredWindow memory
                using (var dibBmp = new Bitmap(phys.Width, phys.Height, stride, PixelFormat.Format32bppPArgb, bitsPtr))
                using (var g = Graphics.FromImage(dibBmp)) {
                    g.Clear(Color.Transparent);
                    g.ScaleTransform(s, s);
                    if (paint != null) paint(g, new SizeF(Math.Max(1, logicalSize.Width), Math.Max(1, logicalSize.Height)));
                }

                var ptDst = new POINT { X = physicalPos.X, Y = physicalPos.Y };
                var sz = new SIZE { Width = phys.Width, Height = phys.Height };
                var ptSrc = new POINT { X = 0, Y = 0 };
                var blend = new BLENDFUNCTION {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = masterAlpha,
                    AlphaFormat = AC_SRC_ALPHA
                };
                bool ok = UpdateLayeredWindow(hWnd, screenDc, ref ptDst, ref sz, memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
                if (!ok && Marshal.GetLastWin32Error() == ERROR_INVALID_PARAMETER) {
                    // WinForms/Windows can leave a layered window in uniform-alpha mode;
                    // toggling WS_EX_LAYERED resets layer state before retrying per-pixel ARGB.
                    long style = GetWindowLongPtrCompat(hWnd, GWL_EXSTYLE).ToInt64();
                    SetWindowLongPtrCompat(hWnd, GWL_EXSTYLE, new IntPtr(style & ~WS_EX_LAYERED));
                    SetWindowLongPtrCompat(hWnd, GWL_EXSTYLE, new IntPtr(style | WS_EX_LAYERED));
                    ok = UpdateLayeredWindow(hWnd, screenDc, ref ptDst, ref sz, memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
                }
                return ok;
            } finally {
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        void ReleaseBuffer() {
            if (memDc != IntPtr.Zero) {
                if (oldBitmap != IntPtr.Zero && oldBitmap != new IntPtr(-1)) {
                    SelectObject(memDc, oldBitmap);
                    oldBitmap = IntPtr.Zero;
                }
                if (hBitmap != IntPtr.Zero) {
                    DeleteObject(hBitmap);
                    hBitmap = IntPtr.Zero;
                }
                DeleteDC(memDc);
                memDc = IntPtr.Zero;
            }
            bitsPtr = IntPtr.Zero;
            allocatedW = 0;
            allocatedH = 0;
        }

        ~DibLayeredSurface() {
            ReleaseBuffer();
        }

        public void Dispose() {
            if (disposed) return;
            disposed = true;
            ReleaseBuffer();
            GC.SuppressFinalize(this);
        }
    }

    internal sealed class LayeredSkinWindow : Form {
        const int GWL_EXSTYLE = -20;
        const long WS_EX_TRANSPARENT = 0x00000020L;
        const int VK_CONTROL = 0x11;
        const int VK_LMENU = 0xA4;
        const int VK_RMENU = 0xA5;
        const int WM_CANCELMODE = 0x001F;
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;
        const int WM_DISPLAYCHANGE = 0x007E;
        const int WM_NCHITTEST = 0x0084;
        const int HTTRANSPARENT = -1;
        const int WM_WTSSESSION_CHANGE = 0x02B1;
        const int WTS_SESSION_UNLOCK = 0x8;
        const int WM_DPICHANGED = 0x02E0;
        const uint SWP_NOSIZE = 0x0001;
        const uint SWP_NOMOVE = 0x0002;
        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_FRAMECHANGED = 0x0020;

        [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint RegisterWindowMessage(string lpString);

        const uint MSGFLT_ALLOW = 1;

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint msg, uint action, IntPtr pChangeFilterStruct);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int dwFlags);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

        static IntPtr GetWindowLongPtrCompat(IntPtr hWnd, int nIndex) {
            return IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));
        }

        static IntPtr SetWindowLongPtrCompat(IntPtr hWnd, int nIndex, IntPtr dwNewLong) {
            return IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
        }

        static bool IsCtrlLeftAltHeld() {
            return (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
                && (GetAsyncKeyState(VK_LMENU) & 0x8000) != 0
                && (GetAsyncKeyState(VK_RMENU) & 0x8000) == 0;
        }

        internal static readonly uint RescueMessageId = RegisterWindowMessage("MyFinderSkinWidget_Rescue");
        internal static readonly uint ReloadMessageId = RegisterWindowMessage("MyFinderSkinWidget_Reload");
        internal static readonly uint ExitMessageId = RegisterWindowMessage("MyFinderSkinWidget_Exit");
        internal static readonly uint TaskbarCreatedMessageId = RegisterWindowMessage("TaskbarCreated");

        readonly DibLayeredSurface surface = new DibLayeredSurface();
        readonly ChassisCache chassis = new ChassisCache();
        readonly Timer unlockWatchTimer = new Timer { Interval = 50 };
        readonly Timer animTimer = new Timer { Interval = 16 };
        readonly Timer trialBadgeTimer = new Timer { Interval = 1000 };
        readonly SkinAnimationController animController = new SkinAnimationController();
        readonly ContextMenuStrip contextMenu;
        readonly ToolStripDropDownClosedEventHandler menuClosedHandler;

        LoadedSkin currentSkin;
        ApiSnapshot currentSnapshot;
        System.Collections.Generic.IDictionary<string, Bitmap> currentDevicePhotos;
        ApiConnectionState connectionState = ApiConnectionState.WaitingForApi;
        string statusHint = "";
        string reloadError = "";

        bool configuredClickThrough;
        bool effectiveClickThrough;
        bool tempUnlockActive;
        bool dragging;
        bool dragMoved;
        bool wtsRegistered;
        bool allowClose;
        bool disposed;

        internal void AllowClose() { allowClose = true; }
        byte masterAlpha = 255;

        double anchorXRatio = 0.92;
        double anchorYRatio = 0.08;
        string monitorDeviceName = "";
        Point dragStartCursor;
        Point dragStartLocation;
        Point dragPhysicalLocation;
        Rectangle currentPhysicalBounds;
        PluginAppearance appearance = new PluginAppearance(true, false);
        readonly CommitRetry commitRetry;
        Size logicalSize = new Size(240, 48);
        float currentDpiScale = 1f;

        internal event Action<double, double, string> PositionCommitted;
        internal event Action RescueRequested;
        internal event Action ReloadRequested;
        internal event Action ExitRequested;
        internal event Action TaskbarRecreated;
        internal event Action SessionUnlocked;

        internal bool IsClickThroughActive { get { return effectiveClickThrough; } }
        internal bool IsTempUnlocked { get { return tempUnlockActive; } }
        internal Rectangle CurrentPhysicalBounds { get { return currentPhysicalBounds; } }
        internal bool HasActiveAnimations { get { return animController.HasActiveAnimations; } }
        internal bool IsAnimationTimerEnabled { get { return animTimer.Enabled; } }
        internal bool IsUnlockWatchTimerEnabled { get { return unlockWatchTimer.Enabled; } }
        internal bool IsCommitRetryPending { get { return commitRetry.Pending; } }
        internal PluginAppearance Appearance { get { return appearance; } }
        internal int RenderCount { get; private set; }
        internal int ChassisBuilds { get { return chassis.BuildCount; } }
        internal Func<PluginAppearance> AppearanceSource;
        // Stands in for the window manager's answer in tests (null in production).
        internal Func<bool> CommitResultForTest;

        internal LayeredSkinWindow(ContextMenuStrip sharedMenu, bool clickThrough, bool topMost, double xRatio, double yRatio, string monitorName, int opacityPercent) {
            contextMenu = sharedMenu;
            commitRetry = new CommitRetry(RenderNow);
            configuredClickThrough = clickThrough;
            anchorXRatio = Clamp01(xRatio);
            anchorYRatio = Clamp01(yRatio);
            monitorDeviceName = monitorName ?? "";
            masterAlpha = (byte)Math.Max(60, Math.Min(255, (int)Math.Round(Math.Max(25, Math.Min(100, opacityPercent)) * 2.55)));

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = topMost;
            Name = "MyFinderSkinWidgetWindow";

            unlockWatchTimer.Tick += delegate {
                EvaluateTempUnlockTick(IsCtrlLeftAltHeld() && IsCursorNearWindow(Cursor.Position, 10));
            };
            animTimer.Tick += delegate {
                StepAnimations(DateTime.UtcNow);
            };
            trialBadgeTimer.Tick += delegate {
                SyncTrialBadgeTimer(DateTime.UtcNow);
                RenderNow();
            };
            if (contextMenu != null) {
                menuClosedHandler = delegate {
                    SyncClickThroughStyle();
                    SyncWatchTimer();
                };
                contextMenu.Closed += menuClosedHandler;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                if (TopMost) cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
                if (configuredClickThrough) cp.ExStyle |= 0x00000020; // WS_EX_TRANSPARENT
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);
            try {
                if (RescueMessageId != 0) ChangeWindowMessageFilterEx(Handle, RescueMessageId, MSGFLT_ALLOW, IntPtr.Zero);
                if (ReloadMessageId != 0) ChangeWindowMessageFilterEx(Handle, ReloadMessageId, MSGFLT_ALLOW, IntPtr.Zero);
                if (ExitMessageId != 0) ChangeWindowMessageFilterEx(Handle, ExitMessageId, MSGFLT_ALLOW, IntPtr.Zero);
            } catch (Exception ex) {
                Debug.WriteLine("ChangeWindowMessageFilterEx: " + ex.Message);
            }
            try {
                wtsRegistered = WTSRegisterSessionNotification(Handle, 0);
            } catch (Exception ex) {
                Debug.WriteLine("WTSRegisterSessionNotification: " + ex.Message);
            }
            SyncClickThroughStyle();
            SyncWatchTimer();
            if (currentSkin != null) RenderNow();
        }

        protected override void OnFormClosing(FormClosingEventArgs e) {
            if (!allowClose && e.CloseReason == CloseReason.UserClosing) {
                e.Cancel = true;
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnHandleDestroyed(EventArgs e) {
            if (wtsRegistered && IsHandleCreated) {
                try { WTSUnRegisterSessionNotification(Handle); } catch (Exception ex) { Debug.WriteLine("WTSUnRegister: " + ex.Message); }
                wtsRegistered = false;
            }
            base.OnHandleDestroyed(e);
        }

        protected override void OnVisibleChanged(EventArgs e) {
            base.OnVisibleChanged(e);
            SyncAnimationTimer();
            SyncWatchTimer();
            SyncTrialBadgeTimer(DateTime.UtcNow);
        }

        void SyncTrialBadgeTimer(DateTime nowUtc) {
            if (disposed || IsDisposed) {
                if (trialBadgeTimer.Enabled) trialBadgeTimer.Stop();
                return;
            }
            var decision = SkinEntitlementGate.Evaluate(currentSkin, currentSnapshot, connectionState, nowUtc);
            bool needTick = Visible && decision.RequiresCollectorEntitlement && decision.EffectiveTier == "trial" && decision.TrialRemainingSeconds > 0;
            if (needTick) {
                if (!trialBadgeTimer.Enabled) trialBadgeTimer.Start();
            } else {
                if (trialBadgeTimer.Enabled) trialBadgeTimer.Stop();
            }
        }

        internal bool IsMicroAnimationsEnabled() {
            if (currentSnapshot != null && currentSnapshot.VisualPreferences != null) {
                return currentSnapshot.VisualPreferences.EnableMicroAnimations && !currentSnapshot.VisualPreferences.ReducedMotion;
            }
            return true;
        }

        PluginAppearance ResolveAppearance() {
            var source = AppearanceSource;
            return source != null ? source() : PluginThemeResolver.Resolve(null, currentSnapshot, connectionState);
        }

        // Windows sends these messages for many unrelated settings, so only an actual change of look costs a repaint.
        internal bool SyncAppearance() {
            if (disposed || IsDisposed) return false;
            var next = ResolveAppearance();
            if (next.SameAs(appearance)) return false;
            appearance = next;
            RenderNow();
            return true;
        }

        internal void ApplyViewState(LoadedSkin skin, ApiSnapshot snapshot, ApiConnectionState state, string hint, string errorText) {
            ApplyViewState(skin, snapshot, state, hint, errorText, DateTime.UtcNow, null);
        }

        internal void ApplyViewState(LoadedSkin skin, ApiSnapshot snapshot, ApiConnectionState state, string hint, string errorText, DateTime nowUtc, System.Collections.Generic.IDictionary<string, Bitmap> devicePhotos = null) {
            if (disposed || IsDisposed) return;
            currentSkin = skin;
            currentSnapshot = snapshot;
            currentDevicePhotos = devicePhotos;
            connectionState = state;
            statusHint = hint ?? "";
            reloadError = errorText ?? "";
            appearance = ResolveAppearance();
            animController.SyncSnapshot(snapshot, nowUtc, IsMicroAnimationsEnabled());
            SyncAnimationTimer();
            SyncTrialBadgeTimer(nowUtc);
            RenderNow();
        }

        internal void ApplyMicroEvent(ApiMicroEvent ev) {
            ApplyMicroEvent(ev, DateTime.UtcNow);
        }

        internal void ApplyMicroEvent(ApiMicroEvent ev, DateTime nowUtc) {
            if (disposed || IsDisposed || ev == null) return;
            if (!IsMicroAnimationsEnabled()) {
                animController.Clear();
                SyncAnimationTimer();
                return;
            }
            if (animController.TriggerFromEvent(ev, nowUtc)) {
                SyncAnimationTimer();
                RenderNow();
            }
        }

        internal void StepAnimations(DateTime nowUtc) {
            if (disposed || IsDisposed) {
                if (animTimer.Enabled) animTimer.Stop();
                return;
            }
            if (!IsMicroAnimationsEnabled()) {
                animController.Clear();
                if (animTimer.Enabled) animTimer.Stop();
                RenderNow();
                return;
            }
            bool active = animController.Step(nowUtc);
            SyncAnimationTimer();
            RenderNow();
            if (!active && animTimer.Enabled) animTimer.Stop();
        }

        void SyncAnimationTimer() {
            if (disposed || IsDisposed) {
                if (animTimer.Enabled) animTimer.Stop();
                return;
            }
            bool shouldRun = Visible && IsMicroAnimationsEnabled() && animController.HasActiveAnimations;
            if (shouldRun) {
                if (!animTimer.Enabled) animTimer.Start();
            } else {
                if (animTimer.Enabled) animTimer.Stop();
            }
        }

        internal void ApplyWindowOptions(bool clickThrough, bool topMost, int opacityPercent) {
            if (disposed || IsDisposed) return;
            configuredClickThrough = clickThrough;
            if (!clickThrough) tempUnlockActive = false;
            if (TopMost != topMost) TopMost = topMost;
            masterAlpha = (byte)Math.Max(60, Math.Min(255, (int)Math.Round(Math.Max(25, Math.Min(100, opacityPercent)) * 2.55)));
            SyncClickThroughStyle();
            SyncWatchTimer();
            RenderNow();
        }

        internal void ResetPositionAndUnlock() {
            if (disposed || IsDisposed) return;
            configuredClickThrough = false;
            tempUnlockActive = false;
            dragging = false;
            anchorXRatio = 0.5;
            anchorYRatio = 0.2;
            monitorDeviceName = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.DeviceName : "";
            SyncClickThroughStyle();
            SyncWatchTimer();
            RenderNow();
        }

        internal void SyncClickThroughStyle() {
            if (disposed || IsDisposed || !IsHandleCreated) return;
            bool menuOpen = contextMenu != null && contextMenu.Visible;
            bool next = configuredClickThrough && !dragging && !menuOpen && !tempUnlockActive;
            long style = GetWindowLongPtrCompat(Handle, GWL_EXSTYLE).ToInt64();
            bool hasBit = (style & WS_EX_TRANSPARENT) != 0;
            if (hasBit != next) {
                long updated = next ? (style | WS_EX_TRANSPARENT) : (style & ~WS_EX_TRANSPARENT);
                SetWindowLongPtrCompat(Handle, GWL_EXSTYLE, new IntPtr(updated));
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
            effectiveClickThrough = next;
        }

        internal void EvaluateTempUnlockTick(bool ctrlLeftAltNearWindow) {
            if (disposed || IsDisposed) return;
            if (!configuredClickThrough) {
                if (tempUnlockActive || effectiveClickThrough) {
                    tempUnlockActive = false;
                    SyncClickThroughStyle();
                    RenderNow();
                }
                SyncWatchTimer();
                return;
            }
            bool menuOpen = contextMenu != null && contextMenu.Visible;
            bool nextTemp = ctrlLeftAltNearWindow || dragging || menuOpen;
            if (nextTemp != tempUnlockActive) {
                tempUnlockActive = nextTemp;
                SyncClickThroughStyle();
                RenderNow();
            } else {
                SyncClickThroughStyle();
            }
            SyncWatchTimer();
        }

        void SyncWatchTimer() {
            if (disposed || IsDisposed) return;
            bool menuOpen = contextMenu != null && contextMenu.Visible;
            if (Visible && configuredClickThrough && !dragging) {
                // While resting in click-through mode, poll Ctrl+LeftAlt at 250ms (allocation-free
                // GetAsyncKeyState bit check, 0.0% idle CPU) so temp-unlock can wake up; tighten to
                // 50ms once actively unlocked or showing the context menu.
                int desiredInterval = (tempUnlockActive || menuOpen) ? 50 : 250;
                if (unlockWatchTimer.Interval != desiredInterval) unlockWatchTimer.Interval = desiredInterval;
                if (!unlockWatchTimer.Enabled) unlockWatchTimer.Start();
            } else {
                if (unlockWatchTimer.Enabled) unlockWatchTimer.Stop();
            }
        }

        bool IsCursorNearWindow(Point pt, int inflatePx) {
            if (currentPhysicalBounds.IsEmpty) return false;
            return Rectangle.Inflate(currentPhysicalBounds, inflatePx, inflatePx).Contains(pt);
        }

        internal void RenderNow() {
            if (disposed || IsDisposed || !IsHandleCreated) return;
            var doc = currentSkin != null ? currentSkin.Document : null;
            logicalSize = SkinRenderer.ComputeLogicalSize(doc, currentSnapshot, connectionState, reloadError);

            Screen screen = ResolveTargetScreen();
            Rectangle workArea = screen != null ? screen.WorkingArea : new Rectangle(0, 0, 1920, 1040);
            Point probePt = dragging ? dragPhysicalLocation : new Point(workArea.Left + workArea.Width / 2, workArea.Top + workArea.Height / 2);
            currentDpiScale = NativeDpi.ScaleAt(probePt);
            Size physSize = DibLayeredSurface.ComputePhysicalSize(logicalSize, currentDpiScale);

            Point physPos;
            if (dragging) {
                physPos = dragPhysicalLocation;
            } else {
                int availW = Math.Max(0, workArea.Width - physSize.Width);
                int availH = Math.Max(0, workArea.Height - physSize.Height);
                int x = workArea.Left + (int)Math.Round(availW * Clamp01(anchorXRatio));
                int y = workArea.Top + (int)Math.Round(availH * Clamp01(anchorYRatio));
                physPos = ClampToWorkArea(new Point(x, y), physSize, workArea);
            }

            bool ctForPaint = configuredClickThrough && !tempUnlockActive && !dragging;
            var animFrame = IsMicroAnimationsEnabled() ? animController.CaptureFrame() : null;
            bool committed = false;
            try {
                committed = surface.Commit(Handle, physPos, logicalSize, currentDpiScale, masterAlpha, delegate(Graphics g, SizeF sz) {
                    SkinRenderer.Paint(g, sz, currentSkin, currentSnapshot, connectionState, statusHint, ctForPaint, tempUnlockActive, reloadError, animFrame, currentDevicePhotos, null, appearance, chassis);
                });
                if (CommitResultForTest != null) committed = committed && CommitResultForTest();
            } catch (Exception ex) {
                SkinPluginContext.LogPluginError("render_now", ex);
            }
            // A refused frame leaves the previous one on screen, so hit testing and dragging keep using its bounds.
            if (committed) {
                currentPhysicalBounds = new Rectangle(physPos, physSize);
                RenderCount++;
            }
            commitRetry.Report(committed);
        }

        Screen ResolveTargetScreen() {
            var screens = Screen.AllScreens;
            if (screens == null || screens.Length == 0) return Screen.PrimaryScreen;
            if (!String.IsNullOrEmpty(monitorDeviceName)) {
                for (int i = 0; i < screens.Length; i++) {
                    if (String.Equals(screens[i].DeviceName, monitorDeviceName, StringComparison.OrdinalIgnoreCase)) {
                        return screens[i];
                    }
                }
            }
            return Screen.PrimaryScreen ?? screens[0];
        }

        internal static Point ClampToWorkArea(Point pos, Size size, Rectangle workArea) {
            int maxX = Math.Max(workArea.Left, workArea.Right - size.Width);
            int maxY = Math.Max(workArea.Top, workArea.Bottom - size.Height);
            int x = Math.Max(workArea.Left, Math.Min(maxX, pos.X));
            int y = Math.Max(workArea.Top, Math.Min(maxY, pos.Y));
            return new Point(x, y);
        }

        static double Clamp01(double v) {
            if (Double.IsNaN(v) || Double.IsInfinity(v)) return 0.5;
            return Math.Max(0.0, Math.Min(1.0, v));
        }

        void CancelActiveDrag() {
            if (!dragging) return;
            dragging = false;
            dragMoved = false;
            if (Capture) Capture = false;
            EvaluateTempUnlockTick(IsCtrlLeftAltHeld() && IsCursorNearWindow(Cursor.Position, 10));
            SyncWatchTimer();
            RenderNow();
        }

        protected override void OnMouseCaptureChanged(EventArgs e) {
            base.OnMouseCaptureChanged(e);
            if (dragging && !Capture) CancelActiveDrag();
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right && contextMenu != null) {
                PluginContextMenu.ShowFromNoActivate(contextMenu, Cursor.Position, currentSnapshot != null ? currentSnapshot.SafeTopInsetPx : 0);
                return;
            }
            if (e.Button == MouseButtons.Left) {
                dragging = true;
                dragMoved = false;
                dragStartCursor = Cursor.Position;
                dragStartLocation = currentPhysicalBounds.IsEmpty ? Location : currentPhysicalBounds.Location;
                dragPhysicalLocation = dragStartLocation;
                Capture = true;
                SyncClickThroughStyle();
                SyncWatchTimer();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            base.OnMouseMove(e);
            if (!dragging) return;
            Point now = Cursor.Position;
            int dx = now.X - dragStartCursor.X;
            int dy = now.Y - dragStartCursor.Y;
            if (!dragMoved && (Math.Abs(dx) > 3 || Math.Abs(dy) > 3)) dragMoved = true;
            if (dragMoved) {
                dragPhysicalLocation = new Point(dragStartLocation.X + dx, dragStartLocation.Y + dy);
                RenderNow();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e) {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !dragging) return;
            dragging = false;
            Capture = false;
            if (dragMoved) {
                Point cursor = Cursor.Position;
                Screen screen = Screen.FromPoint(cursor);
                Rectangle wa = screen.WorkingArea;
                Size phys = currentPhysicalBounds.IsEmpty ? Size : currentPhysicalBounds.Size;
                Point clamped = ClampToWorkArea(dragPhysicalLocation, phys, wa);
                int availW = Math.Max(1, wa.Width - phys.Width);
                int availH = Math.Max(1, wa.Height - phys.Height);
                anchorXRatio = Clamp01((clamped.X - wa.Left) / (double)availW);
                anchorYRatio = Clamp01((clamped.Y - wa.Top) / (double)availH);
                monitorDeviceName = screen.DeviceName ?? "";
                var handler = PositionCommitted;
                if (handler != null) handler(anchorXRatio, anchorYRatio, monitorDeviceName);
            }
            EvaluateTempUnlockTick(IsCtrlLeftAltHeld() && IsCursorNearWindow(Cursor.Position, 10));
            SyncWatchTimer();
            RenderNow();
        }

        protected override void WndProc(ref Message m) {
            if (m.Msg == WM_NCHITTEST && effectiveClickThrough) {
                m.Result = new IntPtr(HTTRANSPARENT);
                return;
            }
            if (m.Msg == WM_MOUSEACTIVATE) {
                m.Result = new IntPtr(MA_NOACTIVATE);
                return;
            }
            if (m.Msg == WM_CANCELMODE) {
                CancelActiveDrag();
                base.WndProc(ref m);
                return;
            }
            if (RescueMessageId != 0 && (uint)m.Msg == RescueMessageId) {
                var handler = RescueRequested;
                if (handler != null) handler();
                return;
            }
            if (ReloadMessageId != 0 && (uint)m.Msg == ReloadMessageId) {
                var handler = ReloadRequested;
                if (handler != null) handler();
                return;
            }
            if (ExitMessageId != 0 && (uint)m.Msg == ExitMessageId) {
                var handler = ExitRequested;
                if (handler != null) handler();
                return;
            }
            if (TaskbarCreatedMessageId != 0 && (uint)m.Msg == TaskbarCreatedMessageId) {
                var handler = TaskbarRecreated;
                if (handler != null) handler();
                return;
            }
            if (m.Msg == WM_WTSSESSION_CHANGE && m.WParam.ToInt64() == WTS_SESSION_UNLOCK) {
                var handler = SessionUnlocked;
                if (handler != null) handler();
                base.WndProc(ref m);
                return;
            }
            if (m.Msg == WM_DPICHANGED) {
                m.Result = IntPtr.Zero;
                if (!dragging) RenderNow();
                return;
            }
            if (m.Msg == WM_DISPLAYCHANGE) {
                base.WndProc(ref m);
                if (!dragging) RenderNow();
                return;
            }
            if (PluginThemeResolver.IsAppearanceMessage(m.Msg)) {
                base.WndProc(ref m);
                SyncAppearance();
                return;
            }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing) {
            if (disposed) return;
            disposed = true;
            if (wtsRegistered && IsHandleCreated) {
                try { WTSUnRegisterSessionNotification(Handle); } catch (Exception ex) { Debug.WriteLine("WTSUnRegister: " + ex.Message); }
                wtsRegistered = false;
            }
            if (disposing) {
                if (contextMenu != null && menuClosedHandler != null) {
                    contextMenu.Closed -= menuClosedHandler;
                }
                animTimer.Stop();
                animTimer.Dispose();
                trialBadgeTimer.Stop();
                trialBadgeTimer.Dispose();
                animController.Clear();
                unlockWatchTimer.Stop();
                unlockWatchTimer.Dispose();
                commitRetry.Dispose();
                surface.Dispose();
                chassis.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
