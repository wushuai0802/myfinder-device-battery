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

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr GetDC(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

        [DllImport("gdi32.dll", SetLastError = true)]
        static extern IntPtr CreateCompatibleDC(IntPtr dc);

        [DllImport("gdi32.dll", SetLastError = true)]
        static extern bool DeleteDC(IntPtr dc);

        [DllImport("gdi32.dll", SetLastError = true)]
        static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

        [DllImport("gdi32.dll", SetLastError = true)]
        static extern bool DeleteObject(IntPtr obj);

        const int GWL_EXSTYLE = -20;
        const long WS_EX_LAYERED = 0x00080000L;
        const int ERROR_INVALID_PARAMETER = 87;

        [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
        static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
        static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
        static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
        static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        static IntPtr GetWindowLongPtrCompat(IntPtr hWnd, int nIndex) {
            return IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));
        }

        static IntPtr SetWindowLongPtrCompat(IntPtr hWnd, int nIndex, IntPtr dwNewLong) {
            return IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
        }

        [DllImport("user32.dll")]
        static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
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

        Bitmap buffer;
        Size physicalSize;
        bool disposed;
        int lastWin32Error;
        bool lastCommitSucceeded;

        internal Size PhysicalSize { get { return physicalSize; } }
        internal int LastWin32Error { get { return lastWin32Error; } }
        internal bool LastCommitSucceeded { get { return lastCommitSucceeded; } }

        static float NormalizeDpiScale(float dpiScale) {
            if (Single.IsNaN(dpiScale) || Single.IsInfinity(dpiScale)) return 1f;
            return Math.Max(1f, Math.Min(4f, dpiScale));
        }

        internal static Size ComputePhysicalSize(Size logicalSize, float dpiScale) {
            float scale = NormalizeDpiScale(dpiScale);
            int w = Math.Max(1, (int)Math.Ceiling(Math.Max(1, logicalSize.Width) * scale));
            int h = Math.Max(1, (int)Math.Ceiling(Math.Max(1, logicalSize.Height) * scale));
            return new Size(w, h);
        }

        Bitmap EnsureBuffer(Size target) {
            if (buffer != null && buffer.Width == target.Width && buffer.Height == target.Height) return buffer;
            if (buffer != null) {
                buffer.Dispose();
                buffer = null;
                physicalSize = Size.Empty;
            }
            buffer = new Bitmap(target.Width, target.Height, PixelFormat.Format32bppPArgb);
            physicalSize = target;
            return buffer;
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
            lastWin32Error = 0;
            lastCommitSucceeded = false;
            if (disposed || hwnd == IntPtr.Zero || logicalSize.Width <= 0 || logicalSize.Height <= 0 || !IsWindow(hwnd)) {
                lastWin32Error = ERROR_INVALID_PARAMETER;
                return false;
            }
            float scale = NormalizeDpiScale(dpiScale);
            var target = ComputePhysicalSize(logicalSize, scale);
            var bmp = EnsureBuffer(target);
            using (var g = Graphics.FromImage(bmp))
            using (opacity >= 240 ? CompactRenderer.BeginClearTypeSurface(bmp, g) : null) {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.ScaleTransform(scale, scale);
                if (paint != null) paint(g, new SizeF(logicalSize.Width, logicalSize.Height));
            }

            IntPtr screenDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;
            try {
                screenDc = GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) {
                    lastWin32Error = Marshal.GetLastWin32Error();
                    return false;
                }
                memDc = CreateCompatibleDC(screenDc);
                if (memDc == IntPtr.Zero) {
                    lastWin32Error = Marshal.GetLastWin32Error();
                    return false;
                }
                hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
                if (hBitmap == IntPtr.Zero) {
                    lastWin32Error = Marshal.GetLastWin32Error();
                    return false;
                }
                oldBitmap = SelectObject(memDc, hBitmap);
                if (oldBitmap == IntPtr.Zero || oldBitmap == new IntPtr(-1)) {
                    oldBitmap = IntPtr.Zero;
                    lastWin32Error = Marshal.GetLastWin32Error();
                    return false;
                }
                var dstPos = new NativePoint(physicalLocation.X, physicalLocation.Y);
                var size = new NativeSize(target.Width, target.Height);
                var srcPos = new NativePoint(0, 0);
                var blend = new NativeBlend { Op = 0, Flags = 0, Alpha = opacity, Format = 1 };
                bool ok = UpdateLayeredWindow(hwnd, screenDc, ref dstPos, ref size, memDc, ref srcPos, 0, ref blend, 2);
                if (!ok) {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_INVALID_PARAMETER) {
                        // WinForms/Windows can leave a window in uniform-alpha layered mode;
                        // toggling WS_EX_LAYERED resets the layer state before retrying per-pixel ARGB.
                        long style = GetWindowLongPtrCompat(hwnd, GWL_EXSTYLE).ToInt64();
                        SetWindowLongPtrCompat(hwnd, GWL_EXSTYLE, new IntPtr(style & ~WS_EX_LAYERED));
                        SetWindowLongPtrCompat(hwnd, GWL_EXSTYLE, new IntPtr(style | WS_EX_LAYERED));
                        ok = UpdateLayeredWindow(hwnd, screenDc, ref dstPos, ref size, memDc, ref srcPos, 0, ref blend, 2);
                        err = ok ? 0 : Marshal.GetLastWin32Error();
                    }
                    lastWin32Error = err;
                }
                lastCommitSucceeded = ok;
                return ok;
            } finally {
                if (oldBitmap != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldBitmap);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        public void Dispose() {
            if (disposed) return;
            disposed = true;
            lastCommitSucceeded = false;
            lastWin32Error = 0;
            if (buffer != null) {
                buffer.Dispose();
                buffer = null;
            }
            physicalSize = Size.Empty;
        }
    }
}
