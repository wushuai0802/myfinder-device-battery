using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

// Shared zero-DLL UI foundation (v2.3), C# 5 only. See ThemeTokens6.cs for the compile contract.
namespace MyFinder.SharedUi {
    internal enum ThreeSliceMidMode { Stretch = 0, Tile = 1 }

    // Source-pixel slicing of a horizontal shell (P1 bar shells: leftW / midW / rightW from
    // P1-Taskbar-Widget-Studio-v3 SHELLS, e.g. bar-s1 = 193 / 72 / 64 at 2x).
    internal struct ThreeSliceSpec {
        internal int LeftCap;
        internal int RightCap;
        // Optional explicit middle source strip; when MidWidth <= 0 the whole gap between the caps is used.
        internal int MidX;
        internal int MidWidth;
        internal ThreeSliceMidMode MidMode;
        // Inner-edge feather in destination pixels: caps fade into the middle over this many columns.
        internal int FeatherPx;

        internal ThreeSliceSpec(int leftCap, int rightCap) {
            LeftCap = leftCap;
            RightCap = rightCap;
            MidX = 0;
            MidWidth = 0;
            MidMode = ThreeSliceMidMode.Stretch;
            FeatherPx = 0;
        }
    }

    // Seamless horizontal 3-slice painter. Caps keep their aspect ratio (scaled by destination height),
    // so DPI changes or longer text only grow the middle; caps are never stretched or clipped. When the
    // destination is narrower than both caps, the caps shrink proportionally (no overlap, no clipping).
    internal static class ThreeSlicePainter {
        internal struct Layout {
            internal Rectangle LeftDest;
            internal Rectangle MidDest;
            internal Rectangle RightDest;
            internal float CapScale;
        }

        // Pure geometry (unit-testable): integer, gap-free and overlap-free destination columns.
        internal static Layout ComputeLayout(Size source, ThreeSliceSpec spec, Rectangle dest) {
            var layout = new Layout();
            int srcW = Math.Max(1, source.Width);
            int srcH = Math.Max(1, source.Height);
            int left = Math.Max(0, Math.Min(spec.LeftCap, srcW));
            int right = Math.Max(0, Math.Min(spec.RightCap, srcW - left));
            float scale = dest.Height / (float)srcH;
            int l = (int)Math.Round(left * (double)scale, MidpointRounding.AwayFromZero);
            int r = (int)Math.Round(right * (double)scale, MidpointRounding.AwayFromZero);
            if (l + r > dest.Width) {
                if (r == 0) {
                    l = dest.Width;
                } else if (l == 0) {
                    r = dest.Width;
                } else {
                    float squeeze = dest.Width / (float)(l + r);
                    l = (int)Math.Floor(l * squeeze);
                    r = dest.Width - l;
                }
            }
            int mid = Math.Max(0, dest.Width - l - r);
            layout.CapScale = scale;
            layout.LeftDest = new Rectangle(dest.X, dest.Y, l, dest.Height);
            layout.MidDest = new Rectangle(dest.X + l, dest.Y, mid, dest.Height);
            layout.RightDest = new Rectangle(dest.X + l + mid, dest.Y, dest.Width - l - mid, dest.Height);
            return layout;
        }

        internal static void Draw(Graphics g, Image source, Rectangle dest, ThreeSliceSpec spec) {
            if (g == null || source == null || dest.Width <= 0 || dest.Height <= 0) return;
            int srcW = source.Width;
            int srcH = source.Height;
            int left = Math.Max(0, Math.Min(spec.LeftCap, srcW));
            int right = Math.Max(0, Math.Min(spec.RightCap, srcW - left));
            Layout layout = ComputeLayout(new Size(srcW, srcH), spec, dest);
            Rectangle midSrc;
            if (spec.MidWidth > 0) {
                int mx = Math.Max(0, Math.Min(spec.MidX, srcW - 1));
                midSrc = new Rectangle(mx, 0, Math.Max(1, Math.Min(spec.MidWidth, srcW - mx)), srcH);
            } else {
                midSrc = new Rectangle(left, 0, Math.Max(1, srcW - left - right), srcH);
                if (midSrc.Right > srcW) midSrc = new Rectangle(Math.Max(0, srcW - 1), 0, 1, srcH);
            }
            int feather = Math.Max(0, Math.Min(spec.FeatherPx, Math.Min(layout.LeftDest.Width, layout.RightDest.Width)));

            GraphicsState state = g.Save();
            try {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingMode = CompositingMode.SourceOver;
                g.CompositingQuality = CompositingQuality.HighQuality;
                using (var attrs = new ImageAttributes()) {
                    // TileFlipXY stops GDI+ from sampling transparent pixels outside each slice (seam halos).
                    attrs.SetWrapMode(WrapMode.TileFlipXY);
                    // Middle first, extended under the feathered cap edges so the blend has a backdrop.
                    Rectangle midDest = layout.MidDest;
                    if (feather > 0) midDest = new Rectangle(midDest.X - feather, midDest.Y, midDest.Width + feather * 2, midDest.Height);
                    if (midDest.Width > 0) DrawMiddle(g, source, midSrc, midDest, spec.MidMode, layout.CapScale, attrs);
                    if (layout.LeftDest.Width > 0 && left > 0) {
                        DrawCap(g, source, new Rectangle(0, 0, left, srcH), layout.LeftDest, feather, true, attrs);
                    }
                    if (layout.RightDest.Width > 0 && right > 0) {
                        DrawCap(g, source, new Rectangle(srcW - right, 0, right, srcH), layout.RightDest, feather, false, attrs);
                    }
                }
            } finally {
                g.Restore(state);
            }
        }

        static void DrawMiddle(Graphics g, Image source, Rectangle midSrc, Rectangle midDest, ThreeSliceMidMode mode, float capScale, ImageAttributes attrs) {
            if (mode == ThreeSliceMidMode.Stretch) {
                g.DrawImage(source, midDest, midSrc.X, midSrc.Y, midSrc.Width, midSrc.Height, GraphicsUnit.Pixel, attrs);
                return;
            }
            int tileW = Math.Max(1, (int)Math.Round(midSrc.Width * (double)(capScale > 0f ? capScale : 1f), MidpointRounding.AwayFromZero));
            Region oldClip = g.Clip;
            try {
                g.SetClip(midDest, CombineMode.Intersect);
                for (int x = midDest.X; x < midDest.Right; x += tileW) {
                    g.DrawImage(source, new Rectangle(x, midDest.Y, tileW, midDest.Height), midSrc.X, midSrc.Y, midSrc.Width, midSrc.Height, GraphicsUnit.Pixel, attrs);
                }
            } finally {
                g.Clip = oldClip;
                oldClip.Dispose();
            }
        }

        static void DrawCap(Graphics g, Image source, Rectangle src, Rectangle dest, int feather, bool isLeft, ImageAttributes attrs) {
            if (feather <= 0) {
                g.DrawImage(source, dest, src.X, src.Y, src.Width, src.Height, GraphicsUnit.Pixel, attrs);
                return;
            }
            float sx = src.Width / (float)dest.Width;
            int solidW = dest.Width - feather;
            // Solid part of the cap.
            if (solidW > 0) {
                Rectangle sd = isLeft ? new Rectangle(dest.X, dest.Y, solidW, dest.Height) : new Rectangle(dest.X + feather, dest.Y, solidW, dest.Height);
                float srcX = isLeft ? src.X : src.X + feather * sx;
                g.DrawImage(source, sd, srcX, src.Y, solidW * sx, src.Height, GraphicsUnit.Pixel, attrs);
            }
            // Feathered inner columns: alpha ramps from opaque (outer side) to ~0 at the joint.
            var matrix = new ColorMatrix();
            using (var fade = new ImageAttributes()) {
                for (int i = 0; i < feather; i++) {
                    int col = isLeft ? solidW + i : feather - 1 - i;
                    float alpha = (feather - i) / (float)(feather + 1);
                    matrix.Matrix33 = alpha;
                    fade.SetColorMatrix(matrix, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                    fade.SetWrapMode(WrapMode.TileFlipXY);
                    var cd = new Rectangle(dest.X + col, dest.Y, 1, dest.Height);
                    g.DrawImage(source, cd, src.X + col * sx, src.Y, Math.Max(sx, 0.5f), src.Height, GraphicsUnit.Pixel, fade);
                }
            }
        }
    }

    // Bounded LRU cache for shell bitmaps. Evicted / replaced / cleared images are disposed
    // deterministically; callers must not keep a reference past the paint that fetched it.
    internal sealed class ShellAssetCache : IDisposable {
        sealed class Entry {
            internal string Key;
            internal Image Image;
            internal long Bytes;
        }

        readonly object gate = new object();
        readonly int maxEntries;
        readonly long maxBytes;
        readonly LinkedList<Entry> lru = new LinkedList<Entry>();
        readonly Dictionary<string, LinkedListNode<Entry>> map = new Dictionary<string, LinkedListNode<Entry>>(StringComparer.OrdinalIgnoreCase);
        long totalBytes;
        int disposedCount;
        int evictedCount;
        bool disposed;

        internal ShellAssetCache(int maxEntries) : this(maxEntries, 0L) { }

        // maxBytes <= 0 disables the byte budget (entry count only). Bytes are estimated as W*H*4.
        internal ShellAssetCache(int maxEntries, long maxBytes) {
            if (maxEntries <= 0) throw new ArgumentOutOfRangeException("maxEntries");
            this.maxEntries = maxEntries;
            this.maxBytes = maxBytes;
        }

        internal int Count { get { lock (gate) return map.Count; } }
        internal long TotalBytes { get { lock (gate) return totalBytes; } }
        internal int DisposedCount { get { lock (gate) return disposedCount; } }
        internal int EvictedCount { get { lock (gate) return evictedCount; } }
        internal int Capacity { get { return maxEntries; } }

        internal static long EstimateBytes(Image image) {
            if (image == null) return 0L;
            return (long)image.Width * image.Height * 4L;
        }

        internal bool Contains(string key) {
            lock (gate) return key != null && map.ContainsKey(key);
        }

        internal Image TryGet(string key) {
            if (key == null) return null;
            lock (gate) {
                ThrowIfDisposed();
                LinkedListNode<Entry> node;
                if (!map.TryGetValue(key, out node)) return null;
                lru.Remove(node);
                lru.AddFirst(node);
                return node.Value.Image;
            }
        }

        // Takes ownership of image. Replacing an existing key disposes the previous image.
        internal void Add(string key, Image image) {
            if (key == null) throw new ArgumentNullException("key");
            if (image == null) throw new ArgumentNullException("image");
            var toDispose = new List<Image>();
            lock (gate) {
                ThrowIfDisposed();
                LinkedListNode<Entry> existing;
                if (map.TryGetValue(key, out existing)) {
                    if (!ReferenceEquals(existing.Value.Image, image)) toDispose.Add(existing.Value.Image);
                    totalBytes -= existing.Value.Bytes;
                    lru.Remove(existing);
                    map.Remove(key);
                }
                var entry = new Entry();
                entry.Key = key;
                entry.Image = image;
                entry.Bytes = EstimateBytes(image);
                map[key] = lru.AddFirst(entry);
                totalBytes += entry.Bytes;
                TrimLocked(toDispose);
                disposedCount += toDispose.Count;
            }
            DisposeAll(toDispose);
        }

        internal Image GetOrAdd(string key, Func<Image> loader) {
            if (loader == null) throw new ArgumentNullException("loader");
            Image hit = TryGet(key);
            if (hit != null) return hit;
            Image loaded = loader();
            if (loaded == null) return null;
            Add(key, loaded);
            return TryGet(key);
        }

        internal bool Remove(string key) {
            Image img = null;
            lock (gate) {
                LinkedListNode<Entry> node;
                if (key == null || !map.TryGetValue(key, out node)) return false;
                lru.Remove(node);
                map.Remove(key);
                totalBytes -= node.Value.Bytes;
                img = node.Value.Image;
                disposedCount++;
            }
            img.Dispose();
            return true;
        }

        internal void Clear() {
            var toDispose = new List<Image>();
            lock (gate) {
                foreach (Entry e in lru) toDispose.Add(e.Image);
                lru.Clear();
                map.Clear();
                totalBytes = 0L;
                disposedCount += toDispose.Count;
            }
            DisposeAll(toDispose);
        }

        void TrimLocked(List<Image> toDispose) {
            // Never evict the most recent entry, even if it alone exceeds the byte budget.
            while (lru.Count > 1 && (lru.Count > maxEntries || (maxBytes > 0L && totalBytes > maxBytes))) {
                LinkedListNode<Entry> last = lru.Last;
                lru.RemoveLast();
                map.Remove(last.Value.Key);
                totalBytes -= last.Value.Bytes;
                toDispose.Add(last.Value.Image);
                evictedCount++;
            }
        }

        static void DisposeAll(List<Image> images) {
            foreach (Image img in images) {
                if (img != null) img.Dispose();
            }
        }

        void ThrowIfDisposed() {
            if (disposed) throw new ObjectDisposedException("ShellAssetCache");
        }

        public void Dispose() {
            lock (gate) {
                if (disposed) return;
            }
            Clear();
            lock (gate) disposed = true;
        }

        // ---- Loaders (all return a detached 32bpp PArgb premultiplied copy; no file or stream stays locked) ----

        // Decodes PNG/JPEG bytes and returns an owned premultiplied 32bpp PArgb bitmap independent of the stream.
        internal static Bitmap DecodeDetached(byte[] data) {
            if (data == null || data.Length == 0) throw new ArgumentException("empty image data");
            using (var ms = new MemoryStream(data, false))
            using (var decoded = Image.FromStream(ms, false, true)) {
                var copy = new Bitmap(decoded.Width, decoded.Height, PixelFormat.Format32bppPArgb);
                try {
                    using (Graphics g = Graphics.FromImage(copy)) {
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.InterpolationMode = InterpolationMode.NearestNeighbor;
                        g.PixelOffsetMode = PixelOffsetMode.Half;
                        g.DrawImage(decoded, new Rectangle(0, 0, decoded.Width, decoded.Height), 0, 0, decoded.Width, decoded.Height, GraphicsUnit.Pixel);
                    }
                    return copy;
                } catch {
                    copy.Dispose();
                    throw;
                }
            }
        }

        internal static Bitmap LoadFile(string path) {
            return DecodeDetached(File.ReadAllBytes(path));
        }

        // Composes an assets/ui-v2 JPEG (RGB) + PNG-8 alpha mask pair into one premultiplied 32bpp PArgb bitmap.
        internal static Bitmap LoadJpegWithAlpha(byte[] jpegData, byte[] alphaPngData) {
            Bitmap rgb = DecodeDetached(jpegData);
            try {
                using (Bitmap mask = DecodeDetached(alphaPngData)) {
                    if (mask.Width != rgb.Width || mask.Height != rgb.Height) throw new InvalidDataException("alpha mask size does not match JPEG");
                    var rect = new Rectangle(0, 0, rgb.Width, rgb.Height);
                    BitmapData dst = rgb.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
                    try {
                        BitmapData src = mask.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                        try {
                            int rowBytes = rect.Width * 4;
                            var dstRow = new byte[rowBytes];
                            var srcRow = new byte[rowBytes];
                            for (int y = 0; y < rect.Height; y++) {
                                IntPtr dp = new IntPtr(dst.Scan0.ToInt64() + (long)y * dst.Stride);
                                IntPtr sp = new IntPtr(src.Scan0.ToInt64() + (long)y * src.Stride);
                                Marshal.Copy(dp, dstRow, 0, rowBytes);
                                Marshal.Copy(sp, srcRow, 0, rowBytes);
                                for (int i = 0; i < rowBytes; i += 4) {
                                    byte a = srcRow[i + 3];
                                    if (a == 0) {
                                        dstRow[i] = 0;
                                        dstRow[i + 1] = 0;
                                        dstRow[i + 2] = 0;
                                        dstRow[i + 3] = 0;
                                    } else if (a == 255) {
                                        dstRow[i + 3] = 255;
                                    } else {
                                        dstRow[i] = (byte)((dstRow[i] * a + 127) / 255);
                                        dstRow[i + 1] = (byte)((dstRow[i + 1] * a + 127) / 255);
                                        dstRow[i + 2] = (byte)((dstRow[i + 2] * a + 127) / 255);
                                        dstRow[i + 3] = a;
                                    }
                                }
                                Marshal.Copy(dstRow, 0, dp, rowBytes);
                            }
                        } finally {
                            mask.UnlockBits(src);
                        }
                    } finally {
                        rgb.UnlockBits(dst);
                    }
                }
                return rgb;
            } catch {
                rgb.Dispose();
                throw;
            }
        }

        internal static Bitmap LoadJpegWithAlpha(string jpegPath, string alphaPngPath) {
            return LoadJpegWithAlpha(File.ReadAllBytes(jpegPath), File.ReadAllBytes(alphaPngPath));
        }

        // Loads an assets/ui-v2 asset by stem: "<stem>.png" (PNG-8) or "<stem>.jpg" + "<stem>.alpha.png".
        internal static Bitmap LoadUiV2(string directory, string stem) {
            string png = Path.Combine(directory, stem + ".png");
            if (File.Exists(png)) return LoadFile(png);
            string jpg = Path.Combine(directory, stem + ".jpg");
            string alpha = Path.Combine(directory, stem + ".alpha.png");
            if (File.Exists(jpg) && File.Exists(alpha)) return LoadJpegWithAlpha(jpg, alpha);
            throw new FileNotFoundException("ui-v2 asset not found: " + stem, png);
        }
    }
}
