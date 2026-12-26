using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;

namespace MyFinderSkinWidget {
    // Day and night colourways. The tier picks the material, the tone picks how it is lit.
    internal enum CompanionTone { Day, Night }

    // GDI+ recipes for physical surfaces: multi-stop fills, bevels, blurred shadows, grain, lamps and filled tubes.
    // Colours are 0xAARRGGBB. Shadows are for cached chassis art only, because they blur a mask on the CPU.
    internal static class CompanionMaterial {
        internal const int GrainTile = 160;
        static readonly object GrainGate = new object();
        static Bitmap grain;

        internal static Color C(uint argb) { return Color.FromArgb(unchecked((int)argb)); }

        internal static Color[] Cs(params uint[] argb) {
            var colors = new Color[argb.Length];
            for (int i = 0; i < argb.Length; i++) colors[i] = C(argb[i]);
            return colors;
        }

        internal static float[] P(params float[] positions) { return positions; }
        internal static RectangleF R(float x, float y, float w, float h) { return new RectangleF(x, y, w, h); }
        internal static GraphicsPath Round(RectangleF r, float radius) { return SkinRenderer.RoundRect(r.X, r.Y, r.Width, r.Height, radius); }

        internal static GraphicsPath Ellipse(float cx, float cy, float rx, float ry) {
            var path = new GraphicsPath();
            path.AddEllipse(cx - rx, cy - ry, rx * 2f, ry * 2f);
            return path;
        }

        internal static GraphicsPath Polygon(params float[] xy) {
            var points = new PointF[xy.Length / 2];
            for (int i = 0; i < points.Length; i++) points[i] = new PointF(xy[i * 2], xy[i * 2 + 1]);
            var path = new GraphicsPath();
            path.AddPolygon(points);
            return path;
        }

        internal static Color Mix(Color a, Color b, float t) { return SkinAnimationMath.LerpColor(a, b, t); }

        // The bounds are inflated so the gradient never wraps into a hairline seam at the edge.
        internal static LinearGradientBrush Lin(RectangleF bounds, float angle, float[] positions, Color[] colors) {
            bounds.Inflate(1f, 1f);
            var brush = new LinearGradientBrush(bounds, colors[0], colors[colors.Length - 1], angle);
            brush.InterpolationColors = new ColorBlend(colors.Length) { Colors = colors, Positions = positions };
            return brush;
        }

        internal static void Fill(Graphics g, GraphicsPath path, uint argb) { Fill(g, path, C(argb)); }

        internal static void Fill(Graphics g, GraphicsPath path, Color color) {
            using (var brush = new SolidBrush(color)) g.FillPath(brush, path);
        }

        internal static void FillStops(Graphics g, GraphicsPath path, float angle, float[] positions, Color[] colors) {
            using (var brush = Lin(path.GetBounds(), angle, positions, colors)) g.FillPath(brush, path);
        }

        internal static void Stroke(Graphics g, GraphicsPath path, uint argb, float width) {
            using (var pen = new Pen(C(argb), width)) g.DrawPath(pen, path);
        }

        // Specular ring just inside a rounded rectangle.
        internal static void EdgeRing(Graphics g, RectangleF r, float radius, float angle, float width, float[] positions, Color[] colors) {
            r.Inflate(-width / 2f, -width / 2f);
            if (r.Width <= 0f || r.Height <= 0f) return;
            using (var path = Round(r, Math.Max(0.5f, radius - width / 2f)))
            using (var brush = Lin(path.GetBounds(), angle, positions, colors))
            using (var pen = new Pen(brush, width)) g.DrawPath(pen, path);
        }

        // Every recess is dark at its top edge and catches light at the bottom, which is what makes a hole read as milled.
        internal static void Lip(Graphics g, RectangleF recess, float radius, float width, bool night) {
            EdgeRing(g, RectangleF.Inflate(recess, width, width), radius + width, 90f, width, P(0f, 0.5f, 1f),
                night ? Cs(0x80000000, 0x30000000, 0x40FFFFFF) : Cs(0x382A2620, 0x142A2620, 0xF2FFFFFF));
        }

        // Soft light: PathGradientBrush runs from the boundary to the centre.
        internal static void Haze(Graphics g, float cx, float cy, float rx, float ry, Color c) {
            if (c.A == 0 || rx <= 0f || ry <= 0f) return;
            using (var path = Ellipse(cx, cy, rx, ry))
            using (var brush = new PathGradientBrush(path)) {
                brush.CenterPoint = new PointF(cx, cy);
                brush.InterpolationColors = new ColorBlend(4) {
                    Positions = P(0f, 0.36f, 0.72f, 1f),
                    Colors = new[] { Color.FromArgb(0, c), Color.FromArgb((int)(c.A * 0.16f), c), Color.FromArgb((int)(c.A * 0.56f), c), c }
                };
                g.FillPath(brush, path);
            }
        }

        // One horizontal and one vertical box pass with running sums, so the cost does not depend on the radius.
        static void BoxBlur(float[] a, float[] t, int w, int h, int r) {
            float k = 1f / (2 * r + 1);
            for (int y = 0; y < h; y++) {
                int o = y * w;
                float sum = 0f;
                for (int x = 0; x <= r && x < w; x++) sum += a[o + x];
                for (int x = 0; x < w; x++) {
                    t[o + x] = sum * k;
                    if (x + r + 1 < w) sum += a[o + x + r + 1];
                    if (x - r >= 0) sum -= a[o + x - r];
                }
            }
            for (int x = 0; x < w; x++) {
                float sum = 0f;
                for (int y = 0; y <= r && y < h; y++) sum += t[y * w + x];
                for (int y = 0; y < h; y++) {
                    a[y * w + x] = sum * k;
                    if (y + r + 1 < h) sum += t[(y + r + 1) * w + x];
                    if (y - r >= 0) sum -= t[(y - r) * w + x];
                }
            }
        }

        // Paints the blurred silhouette of a shape at device resolution. Assumes a uniform scale and no rotation.
        static void Blurred(Graphics g, GraphicsPath shape, RectangleF area, float dx, float dy, float blur, Color c) {
            float s, ox, oy;
            using (Matrix m = g.Transform) {
                s = m.Elements[0];
                ox = m.Elements[4];
                oy = m.Elements[5];
            }
            int x0 = (int)Math.Floor(area.X * s + ox), y0 = (int)Math.Floor(area.Y * s + oy);
            int w = (int)Math.Ceiling(area.Right * s + ox) - x0, h = (int)Math.Ceiling(area.Bottom * s + oy) - y0;
            if (w < 1 || h < 1 || (long)w * h > 16000000L) return;
            using (var mask = new Bitmap(w, h, PixelFormat.Format32bppPArgb)) {
                using (var mg = Graphics.FromImage(mask)) {
                    mg.SmoothingMode = SmoothingMode.AntiAlias;
                    mg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    mg.TranslateTransform(ox - x0, oy - y0);
                    mg.ScaleTransform(s, s);
                    mg.TranslateTransform(dx, dy);
                    mg.FillPath(Brushes.Black, shape);
                }
                var pixels = new int[w * h];
                BitmapData data = mask.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
                try {
                    Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
                    var alpha = new float[pixels.Length];
                    var scratch = new float[pixels.Length];
                    for (int i = 0; i < pixels.Length; i++) alpha[i] = ((pixels[i] >> 24) & 255) / 255f;
                    // Three box passes of radius r approximate a Gaussian whose sigma is about r.
                    int radius = (int)Math.Round(blur * s / 2f);
                    if (radius > 0) for (int pass = 0; pass < 3; pass++) BoxBlur(alpha, scratch, w, h, radius);
                    for (int i = 0; i < pixels.Length; i++) {
                        float al = SkinAnimationMath.Clamp01(alpha[i]) * c.A / 255f;
                        pixels[i] = ((int)(al * 255f + 0.5f) << 24) | ((int)(c.R * al) << 16) | ((int)(c.G * al) << 8) | (int)(c.B * al);
                    }
                    Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
                } finally {
                    mask.UnlockBits(data);
                }
                var saved = g.Save();
                try {
                    g.ResetTransform();
                    g.DrawImage(mask, new Rectangle(x0, y0, w, h), 0, 0, w, h, GraphicsUnit.Pixel);
                } finally {
                    g.Restore(saved);
                }
            }
        }

        internal static void DropShadow(Graphics g, GraphicsPath path, float dx, float dy, float blur, Color c) {
            RectangleF area = path.GetBounds();
            area.Offset(dx, dy);
            area.Inflate(blur * 1.6f + 1f, blur * 1.6f + 1f);
            Blurred(g, path, area, dx, dy, blur, c);
        }

        internal static void DropShadow(Graphics g, GraphicsPath path, float dx, float dy, float blur, uint argb) { DropShadow(g, path, dx, dy, blur, C(argb)); }

        internal static void InnerShadow(Graphics g, GraphicsPath path, float dx, float dy, float blur, Color c) {
            RectangleF bounds = path.GetBounds(), outer = bounds;
            outer.Inflate(blur * 3f + 8f, blur * 3f + 8f);
            using (var inverse = new GraphicsPath(FillMode.Alternate)) {
                inverse.AddRectangle(outer);
                inverse.AddPath(path, false);
                var saved = g.Save();
                try {
                    g.SetClip(path, CombineMode.Intersect);
                    Blurred(g, inverse, RectangleF.Inflate(bounds, blur * 1.6f + 1f, blur * 1.6f + 1f), dx, dy, blur, c);
                } finally {
                    g.Restore(saved);
                }
            }
        }

        internal static void InnerShadow(Graphics g, GraphicsPath path, float dx, float dy, float blur, uint argb) { InnerShadow(g, path, dx, dy, blur, C(argb)); }

        internal static Bitmap BuildGrainTile() {
            var tile = new Bitmap(GrainTile, GrainTile, PixelFormat.Format32bppArgb);
            uint seed = 0x9E3779B9u;
            for (int y = 0; y < GrainTile; y++) {
                for (int x = 0; x < GrainTile; x++) {
                    // Only the high bits of a linear congruential generator are random; the low ones repeat every few pixels.
                    seed = unchecked(seed * 1664525u + 1013904223u);
                    int v = (int)(seed >> 24);
                    tile.SetPixel(x, y, Color.FromArgb((int)((seed >> 16) & 15), v, v, v));
                }
            }
            return tile;
        }

        // Filled in device space, otherwise DPI scaling would blur the grain into blotches.
        internal static void Grain(Graphics g, GraphicsPath path, float strength) {
            lock (GrainGate) {
                if (grain == null) grain = BuildGrainTile();
                using (Matrix m = g.Transform)
                using (var device = (GraphicsPath)path.Clone())
                using (var attributes = new ImageAttributes()) {
                    attributes.SetColorMatrix(new ColorMatrix { Matrix33 = 0.52f * strength });
                    attributes.SetWrapMode(WrapMode.Tile);
                    using (var brush = new TextureBrush(grain, new Rectangle(0, 0, GrainTile, GrainTile), attributes)) {
                        device.Transform(m);
                        var saved = g.Save();
                        try {
                            g.ResetTransform();
                            g.FillPath(brush, device);
                        } finally {
                            g.Restore(saved);
                        }
                    }
                }
            }
        }

        // Fine horizontal brushing for rolled metal.
        internal static void Brushed(Graphics g, GraphicsPath path) {
            RectangleF b = path.GetBounds();
            var saved = g.Save();
            try {
                g.SetClip(path, CombineMode.Intersect);
                uint seed = 0x51A7E29Du;
                for (float y = b.Y; y < b.Bottom; y += 0.5f) {
                    seed = unchecked(seed * 1664525u + 1013904223u);
                    int a = (int)((seed >> 24) & 15);
                    bool white = ((seed >> 20) & 1) != 0;
                    using (var pen = new Pen(Color.FromArgb(white ? a : a / 2, white ? Color.White : Color.Black), 0.5f)) g.DrawLine(pen, b.X, y, b.Right, y);
                }
            } finally {
                g.Restore(saved);
            }
        }

        internal static void Bolt(Graphics g, float x, float y, float r, bool night) {
            using (var head = Ellipse(x, y, r, r)) {
                FillStops(g, head, 55f, P(0f, 0.5f, 1f), night ? Cs(0xFF6A6C72, 0xFF2C2E33, 0xFF101114) : Cs(0xFFFFFFFF, 0xFFC3C6CA, 0xFF8C9096));
                Stroke(g, head, night ? 0x38FFFFFFu : 0x4D3A3E44u, 0.7f);
            }
            var hex = new PointF[6];
            for (int i = 0; i < 6; i++) hex[i] = new PointF(x + (float)Math.Cos(i * Math.PI / 3) * r * 0.52f, y + (float)Math.Sin(i * Math.PI / 3) * r * 0.52f);
            using (var brush = new SolidBrush(C(night ? 0xFF090A0Cu : 0xFF4A4E54u))) g.FillPolygon(brush, hex);
        }

        internal static void Jewel(Graphics g, float x, float y, float r, Color c, bool lit) {
            using (var socket = Ellipse(x, y, r + 1.4f, r + 1.4f)) Fill(g, socket, 0x59000000);
            if (lit) Haze(g, x, y, r * 3.4f, r * 3.4f, Color.FromArgb(120, c));
            using (var ball = Ellipse(x, y, r, r))
            using (var brush = new PathGradientBrush(ball)) {
                brush.CenterPoint = new PointF(x - r * 0.3f, y - r * 0.35f);
                brush.CenterColor = lit ? Mix(c, Color.White, 0.30f) : Mix(c, Color.Gray, 0.5f);
                brush.SurroundColors = new[] { lit ? Mix(c, Color.Black, 0.22f) : Mix(c, Color.Black, 0.55f) };
                g.FillPath(brush, ball);
            }
            using (var glint = Ellipse(x - r * 0.32f, y - r * 0.4f, r * 0.28f, r * 0.22f)) Fill(g, glint, lit ? 0xB4FFFFFFu : 0x59FFFFFFu);
        }

        // A lit fluid column with a gloss line, drawn inside a track that is already there.
        internal static void Tube(Graphics g, RectangleF track, float ratio, Color lo, Color hi) {
            if (ratio <= 0f || track.Width <= 0f || track.Height <= 0f) return;
            var fluid = new RectangleF(track.X, track.Y, Math.Min(track.Width, Math.Max(track.Height, track.Width * Math.Min(1f, ratio))), track.Height);
            using (var path = Round(fluid, track.Height / 2f)) {
                FillStops(g, path, 0f, P(0f, 1f), new[] { lo, hi });
                FillStops(g, path, 90f, P(0f, 0.42f, 0.5f, 1f), new[] { Color.FromArgb(0x8C * lo.A / 255, Color.White), Color.FromArgb(0x1F * lo.A / 255, Color.White), Color.FromArgb(0, Color.White), Color.FromArgb(0x33 * lo.A / 255, Color.Black) });
            }
        }

        // High contrast keeps the shape but gives it one solid outline that no wallpaper can swallow.
        internal static void ContrastOutline(Graphics g, GraphicsPath path, bool night) {
            Stroke(g, path, night ? 0xFFFFFFFFu : 0xFF000000u, 2f);
        }
    }

    // One pre-composited background per window, rebuilt only when its key changes, so repaints are a single blit.
    internal sealed class ChassisCache : IDisposable {
        Bitmap bitmap;
        string key;
        internal int BuildCount { get; private set; }

        internal static string Key(string renderer, Size size, float scale, int rank, PluginAppearance look, string extra) {
            return renderer + "|" + size.Width.ToString(CultureInfo.InvariantCulture) + "x" + size.Height.ToString(CultureInfo.InvariantCulture)
                + "|" + scale.ToString("R", CultureInfo.InvariantCulture) + "|" + rank.ToString(CultureInfo.InvariantCulture)
                + "|" + look.Tone + "|" + (look.HighContrast ? "hc" : "") + "|" + (extra ?? "");
        }

        internal Bitmap Get(string nextKey, Size logicalSize, float scale, Action<Graphics, SizeF> paint) {
            if (bitmap != null && key == nextKey) return bitmap;
            Bitmap built = DibLayeredSurface.RenderToBitmap(logicalSize, scale, paint);
            Clear();
            bitmap = built;
            key = nextKey;
            BuildCount++;
            return bitmap;
        }

        // Paints the chassis through the cache, or straight onto the target when the caller has none.
        internal static void Draw(Graphics g, SizeF size, ChassisCache cache, string renderer, int rank, PluginAppearance look, string extra, Action<Graphics, SizeF> paint) {
            if (cache == null) {
                var saved = g.Save();
                try { paint(g, size); } finally { g.Restore(saved); }
                return;
            }
            float scale;
            using (Matrix m = g.Transform) scale = m.Elements[0];
            var logical = new Size((int)Math.Round(size.Width), (int)Math.Round(size.Height));
            Blit(g, cache.Get(Key(renderer, logical, scale, rank, look, extra), logical, scale, paint));
        }

        internal static void Blit(Graphics g, Bitmap art) {
            var saved = g.Save();
            try {
                g.ResetTransform();
                g.DrawImage(art, new Rectangle(0, 0, art.Width, art.Height), 0, 0, art.Width, art.Height, GraphicsUnit.Pixel);
            } finally {
                g.Restore(saved);
            }
        }

        internal void Clear() {
            if (bitmap != null) bitmap.Dispose();
            bitmap = null;
            key = null;
        }

        public void Dispose() { Clear(); }
    }
}
