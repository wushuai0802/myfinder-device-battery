using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace AtkBatteryTray {
    // Reusable premultiplied-BGRA layered window surface with strict GDI lifetime
    // and per-monitor DPI scaling. Used by DesktopWidgetForm (T50) and future overlays.
    internal sealed class LayeredSurface : IDisposable {
        [StructLayout(LayoutKind.Sequential)]
        struct NativePoint {
            internal int X, Y;
            internal NativePoint(int x, int y) { X = x; Y = y; }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct NativeSize {
            internal int Width, Height;
            internal NativeSize(int w, int h) { Width = w; Height = h; }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct NativeBlend {
            internal byte Op, Flags, Alpha, Format;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER {
            internal uint biSize;
            internal int biWidth;
            internal int biHeight;
            internal ushort biPlanes;
            internal ushort biBitCount;
            internal uint biCompression;
            internal uint biSizeImage;
            internal int biXPelsPerMeter;
            internal int biYPelsPerMeter;
            internal uint biClrUsed;
            internal uint biClrImportant;
        }

        const uint DIB_RGB_COLORS = 0;

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetDC(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

        [DllImport("gdi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr CreateCompatibleDC(IntPtr dc);

        [DllImport("gdi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DeleteDC(IntPtr dc);

        [DllImport("gdi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

        [DllImport("gdi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DeleteObject(IntPtr obj);

        [DllImport("gdi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr CreateDIBSection(
            IntPtr hdc,
            ref BITMAPINFOHEADER pbmi,
            uint iUsage,
            out IntPtr ppvBits,
            IntPtr hSection,
            uint dwOffset);

        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern void SetLastError(uint dwErrCode);

        const int GWL_EXSTYLE = -20;
        const long WS_EX_LAYERED = 0x00080000L;
        const int ERROR_INVALID_PARAMETER = 87;
        internal const int MaxPhysicalDimension = 16384;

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

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool UpdateLayeredWindow(
            IntPtr hwnd,
            IntPtr dstDc,
            ref NativePoint dstPos,
            ref NativeSize size,
            IntPtr srcDc,
            ref NativePoint srcPos,
            int colorKey,
            ref NativeBlend blend,
            int flags);

        readonly object gate = new object();
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        IntPtr bitsPtr = IntPtr.Zero;
        bool inCommit;
        Size physicalSize;
        bool disposed;
        int lastWin32Error;
        bool lastCommitSucceeded;
        long bufferAllocations;

        internal Size PhysicalSize { get { lock (gate) { return physicalSize; } } }
        internal int LastWin32Error { get { lock (gate) { return lastWin32Error; } } }
        internal bool LastCommitSucceeded { get { lock (gate) { return lastCommitSucceeded; } } }
        internal long BufferAllocationCount { get { lock (gate) { return bufferAllocations; } } }

        static float NormalizeDpiScale(float dpiScale) {
            if (Single.IsNaN(dpiScale) || Single.IsInfinity(dpiScale)) return 1f;
            return Math.Max(1f, Math.Min(4f, dpiScale));
        }

        internal static Size ComputePhysicalSize(Size logicalSize, float dpiScale) {
            float scale = NormalizeDpiScale(dpiScale);
            double rawW = Math.Ceiling((double)Math.Max(1, logicalSize.Width) * scale);
            double rawH = Math.Ceiling((double)Math.Max(1, logicalSize.Height) * scale);
            int w = (int)Math.Max(1.0, Math.Min((double)MaxPhysicalDimension, rawW));
            int h = (int)Math.Max(1.0, Math.Min((double)MaxPhysicalDimension, rawH));
            return new Size(w, h);
        }

        bool EnsureBuffer(IntPtr screenDc, Size target) {
            if (memDc != IntPtr.Zero && hBitmap != IntPtr.Zero && bitsPtr != IntPtr.Zero
                && physicalSize.Width == target.Width && physicalSize.Height == target.Height) {
                return true;
            }
            ReleaseBuffer();
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) {
                lastWin32Error = Marshal.GetLastWin32Error();
                return false;
            }
            var bih = new BITMAPINFOHEADER {
                biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = target.Width,
                biHeight = -target.Height, // Top-down DIB matches GDI+ scanline orientation directly
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            hBitmap = CreateDIBSection(screenDc, ref bih, DIB_RGB_COLORS, out bitsPtr, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || bitsPtr == IntPtr.Zero) {
                int err = Marshal.GetLastWin32Error();
                lastWin32Error = err != 0 ? err : ERROR_INVALID_PARAMETER;
                ReleaseBuffer();
                return false;
            }
            oldBitmap = SelectObject(memDc, hBitmap);
            if (oldBitmap == IntPtr.Zero || oldBitmap == new IntPtr(-1)) {
                int err = Marshal.GetLastWin32Error();
                oldBitmap = IntPtr.Zero;
                lastWin32Error = err != 0 ? err : ERROR_INVALID_PARAMETER;
                ReleaseBuffer();
                return false;
            }
            physicalSize = target;
            bufferAllocations++;
            return true;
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
            } else if (hBitmap != IntPtr.Zero) {
                DeleteObject(hBitmap);
                hBitmap = IntPtr.Zero;
            }
            bitsPtr = IntPtr.Zero;
            physicalSize = Size.Empty;
        }

        internal static Bitmap RenderToBitmap(Size logicalSize, float dpiScale, Action<Graphics, SizeF> paint) {
            if (logicalSize.Width <= 0 || logicalSize.Height <= 0) throw new ArgumentOutOfRangeException("logicalSize");
            float scale = NormalizeDpiScale(dpiScale);
            var phys = ComputePhysicalSize(logicalSize, scale);
            var bmp = new Bitmap(phys.Width, phys.Height, PixelFormat.Format32bppPArgb);
            try {
                using (var g = Graphics.FromImage(bmp))
                using (CompactRenderer.BeginClearTypeSurface(bmp, g)) {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.ScaleTransform(scale, scale);
                    if (paint != null) paint(g, new SizeF(logicalSize.Width, logicalSize.Height));
                }
                return bmp;
            } catch {
                bmp.Dispose();
                throw;
            }
        }

        internal bool Commit(IntPtr hwnd, Point physicalLocation, Size logicalSize, float dpiScale, byte opacity, Action<Graphics, SizeF> paint) {
            lock (gate) {
                lastWin32Error = 0;
                lastCommitSucceeded = false;
                if (disposed || hwnd == IntPtr.Zero || logicalSize.Width <= 0 || logicalSize.Height <= 0 || !IsWindow(hwnd)) {
                    lastWin32Error = ERROR_INVALID_PARAMETER;
                    return false;
                }
                float scale = NormalizeDpiScale(dpiScale);
                var target = ComputePhysicalSize(logicalSize, scale);
                long strideLong = (long)target.Width * 4L;
                if (strideLong <= 0 || strideLong > Int32.MaxValue) {
                    lastWin32Error = ERROR_INVALID_PARAMETER;
                    return false;
                }
                int stride = (int)strideLong;

                IntPtr screenDc = IntPtr.Zero;
                try {
                    screenDc = GetDC(IntPtr.Zero);
                    if (screenDc == IntPtr.Zero) {
                        lastWin32Error = Marshal.GetLastWin32Error();
                        return false;
                    }
                    if (!EnsureBuffer(screenDc, target)) {
                        AtkBattery.SafeDiagnostic.Transition("layered_surface", "alloc:dib");
                        return false;
                    }
                    inCommit = true;
                    try {
                        // Wrap the persistent top-down premultiplied DIB directly so GDI+ renders
                        // straight into UpdateLayeredWindow memory with zero per-frame GetHbitmap copies.
                        using (var dibBmp = new Bitmap(target.Width, target.Height, stride, PixelFormat.Format32bppPArgb, bitsPtr))
                        using (var g = Graphics.FromImage(dibBmp))
                        using (opacity >= 240 ? CompactRenderer.BeginClearTypeSurface(dibBmp, g) : null) {
                            g.Clear(Color.Transparent);
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                            g.ScaleTransform(scale, scale);
                            if (paint != null) paint(g, new SizeF(logicalSize.Width, logicalSize.Height));
                        }
                        if (disposed || memDc == IntPtr.Zero || hBitmap == IntPtr.Zero || !IsWindow(hwnd)) {
                            lastWin32Error = ERROR_INVALID_PARAMETER;
                            return false;
                        }
                        var dstPos = new NativePoint(physicalLocation.X, physicalLocation.Y);
                        var size = new NativeSize(target.Width, target.Height);
                        var srcPos = new NativePoint(0, 0);
                        var blend = new NativeBlend { Op = 0, Flags = 0, Alpha = opacity, Format = 1 };
                        bool ok = UpdateLayeredWindow(hwnd, screenDc, ref dstPos, ref size, memDc, ref srcPos, 0, ref blend, 2);
                        if (!ok) {
                            int err = Marshal.GetLastWin32Error();
                            if (err == ERROR_INVALID_PARAMETER && IsWindow(hwnd)) {
                                // WinForms/Windows can leave a window in uniform-alpha layered mode;
                                // reset WS_EX_LAYERED only when GetWindowLongPtr succeeds so ex-style bits are never clobbered.
                                SetLastError(0);
                                long style = GetWindowLongPtrCompat(hwnd, GWL_EXSTYLE).ToInt64();
                                int styleErr = Marshal.GetLastWin32Error();
                                if (style != 0 || styleErr == 0) {
                                    if ((style & WS_EX_LAYERED) != 0) {
                                        SetWindowLongPtrCompat(hwnd, GWL_EXSTYLE, new IntPtr(style & ~WS_EX_LAYERED));
                                    }
                                    SetWindowLongPtrCompat(hwnd, GWL_EXSTYLE, new IntPtr(style | WS_EX_LAYERED));
                                    ok = UpdateLayeredWindow(hwnd, screenDc, ref dstPos, ref size, memDc, ref srcPos, 0, ref blend, 2);
                                    err = ok ? 0 : Marshal.GetLastWin32Error();
                                }
                            }
                            lastWin32Error = err;
                        }
                        lastCommitSucceeded = ok;
                        return ok;
                    } finally {
                        inCommit = false;
                        if (disposed) ReleaseBuffer();
                    }
                } finally {
                    if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
                }
            }
        }

        public void Dispose() {
            lock (gate) {
                if (disposed) return;
                disposed = true;
                lastCommitSucceeded = false;
                lastWin32Error = 0;
                if (!inCommit) ReleaseBuffer();
            }
        }
    }
}
