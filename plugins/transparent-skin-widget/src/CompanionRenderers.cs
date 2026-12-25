using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace MyFinderSkinWidget {
    internal static class CompanionPaint {
        internal const string TextFont = "Microsoft YaHei UI";
        internal const string MonoFont = "Consolas";
        internal static readonly Color LevelGood = Color.FromArgb(255, 52, 168, 112);
        internal static readonly Color LevelWarn = Color.FromArgb(255, 226, 142, 34);
        internal static readonly Color LevelLow = Color.FromArgb(255, 220, 66, 58);

        internal static void Prepare(Graphics g) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
        }

        internal static Color LevelColor(ApiDeviceSnapshot dev) {
            if (dev == null || !dev.Percent.HasValue) return Color.FromArgb(255, 148, 153, 160);
            if (dev.Charging) return LevelGood;
            if (dev.Low || dev.Percent.Value <= 15) return LevelLow;
            return dev.Percent.Value <= 35 ? LevelWarn : LevelGood;
        }

        internal static void FillRound(Graphics g, RectangleF r, float radius, Color color) {
            using (var path = SkinRenderer.RoundRect(r.X, r.Y, r.Width, r.Height, radius))
            using (var brush = new SolidBrush(color)) g.FillPath(brush, path);
        }

        internal static void FillRoundGradient(Graphics g, RectangleF r, float radius, Color top, Color bottom) {
            using (var path = SkinRenderer.RoundRect(r.X, r.Y, r.Width, r.Height, radius))
            using (var brush = new LinearGradientBrush(new RectangleF(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2), top, bottom, 90f)) g.FillPath(brush, path);
        }

        internal static void StrokeRound(Graphics g, RectangleF r, float radius, Color color, float width) {
            using (var path = SkinRenderer.RoundRect(r.X, r.Y, r.Width, r.Height, radius))
            using (var pen = new Pen(color, width)) g.DrawPath(pen, path);
        }

        internal static void GlowEllipse(Graphics g, RectangleF r, Color center) {
            using (var path = new GraphicsPath()) {
                path.AddEllipse(r);
                using (var brush = new PathGradientBrush(path)) {
                    brush.CenterColor = center;
                    brush.SurroundColors = new[] { Color.FromArgb(0, center) };
                    g.FillPath(brush, path);
                }
            }
        }

        internal static void Text(Graphics g, string text, string family, float px, bool bold, Color color, RectangleF r, StringAlignment align) {
            if (String.IsNullOrEmpty(text)) return;
            using (var font = SkinRenderer.CreateFontSafe(family, px, bold))
            using (var brush = new SolidBrush(color))
            using (var sf = new StringFormat { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                g.DrawString(text, font, brush, r, sf);
            }
        }

        internal static string DeviceName(ApiDeviceSnapshot dev) {
            return dev == null ? "暂无外设" : SkinSecurity.SanitizeUntrustedText(dev.Name ?? "", 24);
        }

        internal static string PercentText(ApiDeviceSnapshot dev) {
            if (dev == null || !dev.Percent.HasValue) return "--";
            return Math.Max(0, Math.Min(100, dev.Percent.Value)).ToString(CultureInfo.InvariantCulture) + "%";
        }

        internal static RectangleF WatermarkRect(SizeF size) {
            return new RectangleF((size.Width - 118f) / 2f, size.Height - 21f, 118f, 17f);
        }

        internal static void TrialWatermark(Graphics g, SizeF size, string badge) {
            if (String.IsNullOrEmpty(badge)) return;
            RectangleF r = WatermarkRect(size);
            FillRound(g, r, 8.5f, Color.FromArgb(216, 24, 20, 14));
            StrokeRound(g, r, 8.5f, Color.FromArgb(200, 214, 178, 104), 1f);
            Text(g, badge, TextFont, 10f, true, Color.FromArgb(255, 246, 222, 164), r, StringAlignment.Center);
        }
    }

    internal static class FlipClockRenderer {
        internal const float VuSweep = 48f;

        internal static Size Measure(int variantRank) {
            return variantRank >= 2 ? new Size(316, 222) : new Size(248, 116);
        }

        internal static string TimeText(DateTime local) {
            return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        // Needle angle in degrees from vertical; the needle rests on the left stop without a reading.
        internal static float VuAngle(int? percent) {
            if (!percent.HasValue) return -VuSweep;
            return -VuSweep + 2f * VuSweep * Math.Max(0, Math.Min(100, percent.Value)) / 100f;
        }

        internal static void Paint(Graphics g, SizeF size, CompanionViewState state, int variantRank, DateTime local, string previousTime, float progress) {
            CompanionPaint.Prepare(g);
            if (variantRank >= 2) PaintSplitFlap(g, size, state, local, previousTime, progress);
            else PaintCeramic(g, size, state, local);
        }

        static void PaintCeramic(Graphics g, SizeF size, CompanionViewState state, DateTime local) {
            var body = new RectangleF(5, 4, size.Width - 10, size.Height - 11);
            CompanionPaint.FillRound(g, new RectangleF(body.X + 1, body.Y + 4, body.Width - 2, body.Height), 18, Color.FromArgb(46, 0, 0, 0));
            CompanionPaint.FillRoundGradient(g, body, 18, Color.FromArgb(255, 251, 249, 244), Color.FromArgb(255, 233, 230, 222));
            CompanionPaint.StrokeRound(g, body, 18, Color.FromArgb(120, 190, 184, 172), 1f);
            Color ink = Color.FromArgb(255, 38, 38, 36);
            Color muted = Color.FromArgb(255, 122, 118, 110);
            CompanionPaint.Text(g, TimeText(local), CompanionPaint.MonoFont, 46, true, ink, new RectangleF(14, 10, 158, 52), StringAlignment.Near);
            CompanionPaint.Text(g, local.ToString("MM.dd", CultureInfo.InvariantCulture), CompanionPaint.MonoFont, 15, true, muted, new RectangleF(168, 17, 62, 18), StringAlignment.Far);
            CompanionPaint.Text(g, local.ToString("ddd", CultureInfo.InvariantCulture).ToUpperInvariant(), CompanionPaint.MonoFont, 12, false, Color.FromArgb(255, 206, 92, 40), new RectangleF(168, 35, 62, 16), StringAlignment.Far);

            var dev = state.Connected ? state.Primary : null;
            CompanionPaint.Text(g, CompanionPaint.DeviceName(dev), CompanionPaint.TextFont, 11, false, muted, new RectangleF(16, 64, 156, 16), StringAlignment.Near);
            CompanionPaint.Text(g, CompanionPaint.PercentText(dev), CompanionPaint.MonoFont, 13, true, ink, new RectangleF(178, 64, 52, 16), StringAlignment.Far);
            var track = new RectangleF(18, 84, size.Width - 36, 8);
            CompanionPaint.FillRound(g, track, 4, Color.FromArgb(255, 214, 209, 199));
            if (dev != null && dev.Percent.HasValue && dev.Percent.Value > 0) {
                float w = Math.Max(8f, track.Width * Math.Min(100, dev.Percent.Value) / 100f);
                CompanionPaint.FillRound(g, new RectangleF(track.X, track.Y, w, track.Height), 4, dev.Online ? CompanionPaint.LevelColor(dev) : muted);
            }
        }

        static void PaintSplitFlap(Graphics g, SizeF size, CompanionViewState state, DateTime local, string previousTime, float progress) {
            var body = new RectangleF(5, 4, size.Width - 10, size.Height - 11);
            CompanionPaint.FillRound(g, new RectangleF(body.X + 1, body.Y + 4, body.Width - 2, body.Height), 16, Color.FromArgb(80, 0, 0, 0));
            CompanionPaint.FillRoundGradient(g, body, 16, Color.FromArgb(255, 112, 100, 86), Color.FromArgb(255, 62, 54, 46));
            CompanionPaint.StrokeRound(g, new RectangleF(body.X + 1, body.Y + 1, body.Width - 2, body.Height - 2), 15, Color.FromArgb(70, 255, 236, 204), 1f);

            string now = TimeText(local);
            string prev = previousTime != null && previousTime.Length == now.Length ? previousTime : now;
            float[] xs = { 20, 84, 0, 168, 232 };
            for (int i = 0; i < now.Length; i++) {
                if (i == 2) continue;
                PaintFlap(g, new RectangleF(xs[i], 18, 60, 84), prev[i], now[i], prev[i] == now[i] ? 1f : progress);
            }
            using (var dot = new SolidBrush(Color.FromArgb(255, 240, 178, 84))) {
                g.FillEllipse(dot, 153, 44, 7, 7);
                g.FillEllipse(dot, 153, 69, 7, 7);
            }
            PaintVuMeter(g, new RectangleF(20, 112, 272, 86), state);
        }

        static void PaintFlap(Graphics g, RectangleF r, char from, char to, float progress) {
            if (progress >= 1f) {
                PaintFlapHalf(g, r, to, true, 1f);
                PaintFlapHalf(g, r, to, false, 1f);
            } else {
                PaintFlapHalf(g, r, to, true, 1f);
                PaintFlapHalf(g, r, from, false, 1f);
                bool falling = progress < 0.5f;
                float reach = falling ? 1f - 2f * Math.Max(0f, progress) : 2f * progress - 1f;
                PaintFlapShadow(g, r, falling, reach);
                PaintFlapHalf(g, r, falling ? from : to, falling, reach);
                PaintFlapEdge(g, r, falling, reach);
            }
            float mid = r.Y + r.Height / 2f;
            using (var hinge = new Pen(Color.FromArgb(255, 10, 9, 8), 2f)) g.DrawLine(hinge, r.X, mid, r.Right, mid);
            using (var axle = new SolidBrush(Color.FromArgb(255, 176, 158, 130))) {
                g.FillRectangle(axle, r.X - 2, mid - 5, 4, 10);
                g.FillRectangle(axle, r.Right - 2, mid - 5, 4, 10);
            }
        }

        internal static float FlapEdgeY(RectangleF r, bool top, float reach) {
            float mid = r.Y + r.Height / 2f;
            return top ? mid - r.Height / 2f * reach : mid + r.Height / 2f * reach;
        }

        // The moving flap shades whatever its leading edge is passing over, so the two digits never read as one glyph.
        static void PaintFlapShadow(Graphics g, RectangleF r, bool top, float reach) {
            const float depth = 15f;
            float edge = FlapEdgeY(r, top, reach);
            int strength = (int)(205 * (1f - reach * reach));
            if (strength < 8) return;
            var band = top ? new RectangleF(r.X, edge - depth, r.Width, depth) : new RectangleF(r.X, edge, r.Width, depth);
            var saved = g.Save();
            try {
                using (var plate = SkinRenderer.RoundRect(r.X, r.Y, r.Width, r.Height, 7)) g.SetClip(plate, CombineMode.Intersect);
                Color dark = Color.FromArgb(strength, 0, 0, 0), clear = Color.FromArgb(0, 0, 0, 0);
                using (var brush = new LinearGradientBrush(new RectangleF(band.X, band.Y - 0.5f, band.Width, band.Height + 1f), top ? clear : dark, top ? dark : clear, 90f)) g.FillRectangle(brush, band);
                // While the upper flap tips forward it also darkens the resting half beneath the hinge.
                if (top) {
                    float mid = r.Y + r.Height / 2f;
                    using (var below = new LinearGradientBrush(new RectangleF(r.X, mid - 0.5f, r.Width, 25f), Color.FromArgb((int)(120 * (1f - reach)), 0, 0, 0), clear, 90f)) g.FillRectangle(below, r.X, mid, r.Width, 24f);
                }
            } finally {
                g.Restore(saved);
            }
        }

        static void PaintFlapEdge(Graphics g, RectangleF r, bool top, float reach) {
            if (reach < 0.03f || reach > 0.97f) return;
            float y = FlapEdgeY(r, top, reach) + (top ? 0.8f : -0.8f);
            using (var brush = new LinearGradientBrush(new RectangleF(r.X, y - 2f, r.Width, 4f), Color.White, Color.White, 0f)) {
                Color bright = Color.FromArgb(210, 255, 240, 212), soft = Color.FromArgb(70, 255, 240, 212);
                brush.InterpolationColors = new ColorBlend(3) { Colors = new[] { soft, bright, soft }, Positions = new[] { 0f, 0.5f, 1f } };
                using (var pen = new Pen(brush, 1.4f)) g.DrawLine(pen, r.X + 3, y, r.Right - 3, y);
            }
        }

        static void PaintFlapHalf(Graphics g, RectangleF r, char digit, bool top, float scaleY) {
            if (scaleY < 0.03f) return;
            float mid = r.Y + r.Height / 2f;
            var saved = g.Save();
            try {
                g.TranslateTransform(0, mid);
                g.ScaleTransform(1f, scaleY);
                g.TranslateTransform(0, -mid);
                g.SetClip(top ? new RectangleF(r.X - 1, r.Y - 1, r.Width + 2, r.Height / 2f + 1) : new RectangleF(r.X - 1, mid, r.Width + 2, r.Height / 2f + 1), CombineMode.Intersect);
                int shade = (int)(26 * (1f - scaleY));
                Color hi = top ? Color.FromArgb(255, 46 - shade, 43 - shade, 40 - shade) : Color.FromArgb(255, 30, 28, 26);
                Color lo = top ? Color.FromArgb(255, 22, 20, 19) : Color.FromArgb(255, 40 - shade, 37 - shade, 34 - shade);
                CompanionPaint.FillRoundGradient(g, r, 7, hi, lo);
                CompanionPaint.Text(g, digit.ToString(), "Segoe UI", 66, true, Color.FromArgb(255, 250, 240, 220), new RectangleF(r.X - 10, r.Y - 5, r.Width + 20, r.Height + 8), StringAlignment.Center);
            } finally {
                g.Restore(saved);
            }
        }

        static void PaintVuMeter(Graphics g, RectangleF r, CompanionViewState state) {
            int? max, average;
            bool charging;
            state.GetOnlineLevels(out max, out average, out charging);
            bool lit = max.HasValue;
            CompanionPaint.FillRound(g, r, 8, Color.FromArgb(255, 14, 12, 10));
            var face = new RectangleF(r.X + 3, r.Y + 3, r.Width - 6, r.Height - 6);
            var saved = g.Save();
            try {
                using (var clip = SkinRenderer.RoundRect(face.X, face.Y, face.Width, face.Height, 6)) g.SetClip(clip, CombineMode.Intersect);
                using (var bg = new LinearGradientBrush(face, lit ? Color.FromArgb(255, 255, 208, 122) : Color.FromArgb(255, 122, 106, 80), lit ? Color.FromArgb(255, 226, 140, 48) : Color.FromArgb(255, 84, 72, 54), 90f)) g.FillRectangle(bg, face);
                if (lit) CompanionPaint.GlowEllipse(g, new RectangleF(face.X + 20, face.Y - 30, face.Width - 40, face.Height + 70), Color.FromArgb(150, 255, 244, 204));

                var pivot = new PointF(face.X + face.Width / 2f, face.Bottom + 52f);
                const float radius = 112f;
                Color ink = Color.FromArgb(255, 58, 34, 14);
                using (var arc = new Pen(ink, 1.6f))
                using (var low = new Pen(Color.FromArgb(255, 186, 34, 22), 3.4f)) {
                    var ring = new RectangleF(pivot.X - radius, pivot.Y - radius, radius * 2, radius * 2);
                    g.DrawArc(arc, ring, -90f - VuSweep, VuSweep * 2f);
                    g.DrawArc(low, ring, -90f - VuSweep, VuSweep * 0.4f);
                    for (int t = 0; t <= 10; t++) {
                        float len = t % 5 == 0 ? 8f : 5f;
                        g.DrawLine(arc, Polar(pivot, radius, VuAngle(t * 10)), Polar(pivot, radius - len, VuAngle(t * 10)));
                    }
                }
                DrawNeedle(g, pivot, radius + 3f, VuAngle(average), ink, 2f);
                DrawNeedle(g, pivot, radius + 3f, VuAngle(max), Color.FromArgb(255, 192, 38, 24), 1.7f);
                CompanionPaint.Text(g, "MAX " + (max.HasValue ? max.Value.ToString(CultureInfo.InvariantCulture) : "--"), CompanionPaint.MonoFont, 11, true, Color.FromArgb(255, 150, 26, 16), new RectangleF(face.X + 8, face.Bottom - 18, 70, 14), StringAlignment.Near);
                CompanionPaint.Text(g, "AVG " + (average.HasValue ? average.Value.ToString(CultureInfo.InvariantCulture) : "--"), CompanionPaint.MonoFont, 11, true, ink, new RectangleF(face.Right - 78, face.Bottom - 18, 70, 14), StringAlignment.Far);
            } finally {
                g.Restore(saved);
            }
            Color lamp = !lit ? Color.FromArgb(255, 78, 64, 50) : charging ? Color.FromArgb(255, 84, 226, 140) : Color.FromArgb(255, 255, 92, 48);
            using (var b = new SolidBrush(lamp)) g.FillEllipse(b, r.Right - 16, r.Y + 8, 7, 7);
        }

        static PointF Polar(PointF origin, float radius, float degreesFromVertical) {
            double rad = degreesFromVertical * Math.PI / 180.0;
            return new PointF(origin.X + (float)(Math.Sin(rad) * radius), origin.Y - (float)(Math.Cos(rad) * radius));
        }

        static void DrawNeedle(Graphics g, PointF pivot, float radius, float angle, Color color, float width) {
            using (var shadow = new Pen(Color.FromArgb(60, 0, 0, 0), width + 1f))
            using (var pen = new Pen(color, width)) {
                PointF tip = Polar(pivot, radius, angle);
                g.DrawLine(shadow, pivot.X + 2, pivot.Y + 2, tip.X + 2, tip.Y + 2);
                g.DrawLine(pen, pivot, tip);
            }
        }
    }

    // Pre-composited pedestal art. Rebuilt only when its key changes, so repaints are a single blit.
    internal sealed class PedestalCache : IDisposable {
        Bitmap bitmap;
        string key;
        internal int BuildCount { get; private set; }

        internal Bitmap Get(Size logicalSize, float scale, int variantRank, string kind, Bitmap device, string deviceSignature, int rimLevel) {
            string next = logicalSize + "|" + scale.ToString("R", CultureInfo.InvariantCulture) + "|" + variantRank + "|" + PedestalRenderer.NormalizeKind(kind) + "|" + (deviceSignature ?? "") + "|" + (variantRank >= 3 ? rimLevel : 0);
            if (bitmap != null && key == next) return bitmap;
            Bitmap built = DibLayeredSurface.RenderToBitmap(logicalSize, scale, delegate(Graphics g, SizeF size) {
                PedestalRenderer.PaintComposite(g, size, variantRank, kind, device, rimLevel);
            });
            Clear();
            bitmap = built;
            key = next;
            BuildCount++;
            return bitmap;
        }

        internal void Clear() {
            if (bitmap != null) bitmap.Dispose();
            bitmap = null;
            key = null;
        }

        public void Dispose() { Clear(); }
    }

    // Embedded neutral product renders. The bitmaps are shared for the process lifetime; callers must never dispose them.
    internal static class DefaultStudio {
        static readonly object Gate = new object();
        static readonly Dictionary<string, Bitmap> Loaded = new Dictionary<string, Bitmap>(StringComparer.Ordinal);

        internal static Bitmap Get(string normalizedKind) {
            string key = normalizedKind ?? "";
            lock (Gate) {
                Bitmap cached;
                if (Loaded.TryGetValue(key, out cached)) return cached;
                Bitmap image = null;
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DefaultStudio." + key)) {
                    if (stream != null) {
                        // Copied out, because GDI+ keeps reading a decoded bitmap from its stream.
                        using (var decoded = new Bitmap(stream)) image = decoded.Clone(new Rectangle(0, 0, decoded.Width, decoded.Height), PixelFormat.Format32bppPArgb);
                    }
                }
                Loaded[key] = image;
                return image;
            }
        }
    }

    // Where the visible part of a transparent device image sits inside its bitmap.
    internal struct DeviceFootprint {
        internal const int AlphaThreshold = 8;
        internal Rectangle Bounds;
        // Horizontal extent of the pixels that touch the ground (the lowest eighth of the silhouette).
        internal int ContactLeft, ContactRight;

        internal static DeviceFootprint Measure(Bitmap image) {
            var result = new DeviceFootprint();
            int w = image.Width, h = image.Height;
            int left = w, right = -1, top = -1, bottom = -1;
            var rowLeft = new int[h];
            var rowRight = new int[h];
            BitmapData data = image.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try {
                var row = new int[w];
                for (int y = 0; y < h; y++) {
                    Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, w);
                    int a = 0, b = w - 1;
                    while (a < w && ((row[a] >> 24) & 0xFF) <= AlphaThreshold) a++;
                    if (a < w) while (((row[b] >> 24) & 0xFF) <= AlphaThreshold) b--;
                    else b = -1;
                    rowLeft[y] = a;
                    rowRight[y] = b;
                    if (b < 0) continue;
                    if (top < 0) top = y;
                    bottom = y;
                    left = Math.Min(left, a);
                    right = Math.Max(right, b);
                }
            } finally {
                image.UnlockBits(data);
            }
            if (top < 0) return result;
            result.Bounds = Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
            result.ContactLeft = w;
            for (int y = Math.Max(top, bottom - result.Bounds.Height / 8); y <= bottom; y++) {
                if (rowRight[y] < 0) continue;
                result.ContactLeft = Math.Min(result.ContactLeft, rowLeft[y]);
                result.ContactRight = Math.Max(result.ContactRight, rowRight[y] + 1);
            }
            return result;
        }
    }

    internal static class PedestalRenderer {
        internal const string SampleTag = "示例外观";
        internal static readonly Size LogicalSize = new Size(236, 256);

        // Unified architectural vitrine layout: casing ends at Y=230, leaving clear room for the trial watermark at Y=235..252.
        static readonly RectangleF BodyRect = new RectangleF(6f, 4f, 224f, 226f);
        static readonly RectangleF ChamberRect = new RectangleF(16f, 14f, 204f, 150f);
        static readonly RectangleF TrackRect = new RectangleF(20f, 205f, 196f, 6f);
        const float BodyRadius = 18f;
        const float ChamberRadius = 12f;
        const float HorizonY = 136f;

        internal static string NormalizeKind(string kind) {
            string k = (kind ?? "").Trim().ToLowerInvariant();
            if (k == "mouse" || k == "keyboard" || k == "headset" || k == "earbuds" || k == "gamepad") return k;
            if (k == "tws" || k == "earbud") return "earbuds";
            return k == "controller" ? "gamepad" : "unknown";
        }

        // The founder ambient light follows the reported output volume in steps of ten; muted or unknown is the dimmest step.
        internal static int RimLevel(ApiAudioState audio) {
            if (audio == null || !audio.VolumePercent.HasValue || audio.OutputMuted == true) return 0;
            return Math.Max(0, Math.Min(10, (int)Math.Round(audio.VolumePercent.Value / 10.0)));
        }

        internal static void Paint(Graphics g, Bitmap composite, ApiDeviceSnapshot dev, int variantRank = 0) {
            var saved = g.Save();
            try {
                g.ResetTransform();
                g.DrawImage(composite, new Rectangle(0, 0, composite.Width, composite.Height), 0, 0, composite.Width, composite.Height, GraphicsUnit.Pixel);
            } finally {
                g.Restore(saved);
            }
            CompanionPaint.Prepare(g);

            bool free = variantRank <= 0;
            bool founder = variantRank >= 3;
            bool online = dev != null && dev.Online;
            bool charging = online && dev.Charging;
            Color levelColor = online ? CompanionPaint.LevelColor(dev) : (free ? Color.FromArgb(255, 146, 142, 134) : Color.FromArgb(255, 124, 132, 146));
            Color inkPrimary = free ? Color.FromArgb(255, 38, 38, 36) : (founder ? Color.FromArgb(255, 248, 242, 230) : Color.FromArgb(255, 236, 240, 248));
            Color percentInk = !online
                ? (free ? Color.FromArgb(255, 136, 132, 124) : Color.FromArgb(255, 146, 152, 164))
                : (charging || (dev.Low || (dev.Percent.HasValue && dev.Percent.Value <= 35)))
                    ? levelColor
                    : (free ? Color.FromArgb(255, 38, 38, 36) : (founder ? Color.FromArgb(255, 245, 214, 148) : levelColor));

            // Status indicator dot integrated into the lower nameplate row.
            Color dotColor = !online
                ? (free ? Color.FromArgb(255, 168, 162, 152) : Color.FromArgb(255, 92, 98, 112))
                : (charging ? Color.FromArgb(255, 58, 214, 134) : levelColor);
            if (online) {
                CompanionPaint.GlowEllipse(g, new RectangleF(16.5f, 181.5f, 14f, 14f), Color.FromArgb(charging ? 150 : 96, dotColor));
            }
            using (var dotBrush = new SolidBrush(dotColor)) {
                g.FillEllipse(dotBrush, 20.5f, 185.5f, 6f, 6f);
            }

            // Device title (left) and monospace battery percentage (right).
            string title = CompanionPaint.DeviceName(dev);
            if (founder) {
                CompanionPaint.Text(g, "★", CompanionPaint.TextFont, 10f, true, Color.FromArgb(255, 244, 204, 120), new RectangleF(30f, 178f, 14f, 20f), StringAlignment.Center);
                CompanionPaint.Text(g, title, CompanionPaint.TextFont, 11.5f, true, inkPrimary, new RectangleF(44f, 178f, 118f, 20f), StringAlignment.Near);
            } else {
                CompanionPaint.Text(g, title, CompanionPaint.TextFont, 11.5f, true, inkPrimary, new RectangleF(31f, 178f, 131f, 20f), StringAlignment.Near);
            }
            CompanionPaint.Text(g, CompanionPaint.PercentText(dev), CompanionPaint.MonoFont, 14f, true, percentInk, new RectangleF(162f, 177f, 54f, 22f), StringAlignment.Far);

            // Precision battery bar fill over the pre-baked recessed track.
            if (dev != null && dev.Percent.HasValue && dev.Percent.Value > 0) {
                int pct = Math.Max(0, Math.Min(100, dev.Percent.Value));
                float fillW = Math.Max(6f, TrackRect.Width * pct / 100f);
                var fillRect = new RectangleF(TrackRect.X, TrackRect.Y, fillW, TrackRect.Height);
                if (!online) {
                    CompanionPaint.FillRound(g, fillRect, 3f, free ? Color.FromArgb(255, 166, 160, 150) : Color.FromArgb(255, 100, 106, 120));
                } else if (founder && !dev.Low && pct > 35 && !charging) {
                    using (var path = SkinRenderer.RoundRect(fillRect.X, fillRect.Y, fillRect.Width, fillRect.Height, 3f))
                    using (var br = new LinearGradientBrush(new RectangleF(fillRect.X - 1f, fillRect.Y, fillRect.Width + 2f, fillRect.Height), Color.FromArgb(255, 228, 184, 102), Color.FromArgb(255, 92, 214, 156), 0f)) {
                        g.FillPath(br, path);
                    }
                } else if (!free && online) {
                    using (var path = SkinRenderer.RoundRect(fillRect.X, fillRect.Y, fillRect.Width, fillRect.Height, 3f))
                    using (var br = new LinearGradientBrush(new RectangleF(fillRect.X - 1f, fillRect.Y, fillRect.Width + 2f, fillRect.Height), Color.FromArgb(230, levelColor), Color.FromArgb(255, Math.Min(255, levelColor.R + 28), Math.Min(255, levelColor.G + 28), Math.Min(255, levelColor.B + 28)), 0f)) {
                        g.FillPath(br, path);
                    }
                } else {
                    CompanionPaint.FillRound(g, fillRect, 3f, levelColor);
                }
            }
        }

        internal static void PaintComposite(Graphics g, SizeF size, int variantRank, string kind, Bitmap device, int rimLevel) {
            CompanionPaint.Prepare(g);
            float cx = size.Width / 2f;
            int clampedRim = Math.Max(0, Math.Min(10, rimLevel));

            // Layer 1: unified rounded architectural showcase casing (Braun Ceramic / Ink Crystal / 18K Black-Gold).
            PaintCasing(g, variantRank);

            // Layer 2: recessed optical chamber, ambient studio backlight, shelf horizon, and subtle reflection.
            string normalized = NormalizeKind(kind);
            var foot = device == null ? new DeviceFootprint() : DeviceFootprint.Measure(device);
            bool sample = foot.Bounds.IsEmpty;
            Bitmap resolvedDevice = device;
            if (sample) {
                resolvedDevice = DefaultStudio.Get(normalized);
                if (resolvedDevice != null) foot = DeviceFootprint.Measure(resolvedDevice);
            }

            RectangleF seat = RectangleF.Empty;
            if (resolvedDevice != null && !foot.Bounds.IsEmpty) {
                seat = SeatRect(foot, cx, variantRank);
            }

            var saved = g.Save();
            try {
                using (var chamberPath = SkinRenderer.RoundRect(ChamberRect.X, ChamberRect.Y, ChamberRect.Width, ChamberRect.Height, ChamberRadius)) {
                    g.SetClip(chamberPath, CombineMode.Intersect);
                    PaintChamberBackdrop(g, cx, variantRank, clampedRim);
                    if (!seat.IsEmpty && variantRank >= 1) {
                        PaintShelfReflection(g, resolvedDevice, foot, seat, variantRank >= 3 ? 0.22f : 0.14f);
                    }
                    if (!seat.IsEmpty) {
                        PaintContactShadow(g, seat, foot);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        using (var edges = new ImageAttributes()) {
                            edges.SetWrapMode(WrapMode.TileFlipXY);
                            g.DrawImage(resolvedDevice, new[] { new PointF(seat.X, seat.Y), new PointF(seat.Right, seat.Y), new PointF(seat.X, seat.Bottom) }, foot.Bounds, GraphicsUnit.Pixel, edges);
                        }
                    }
                    if (sample && resolvedDevice != null) {
                        PaintSampleTag(g, variantRank);
                    }
                }
            } finally {
                g.Restore(saved);
            }

            // Crisp recessed inner bezel lip around the chamber cavity.
            PaintChamberBezel(g, variantRank, clampedRim);

            // Layer 3: integrated bottom nameplate divider and recessed battery track.
            PaintFooterChrome(g, variantRank);
        }

        internal static float LidCenterY(int variantRank) { return 134f; }

        // Fits any product silhouette (wide keyboard, tall headset, charging earbuds, or mouse) cleanly onto the full-width shelf deck.
        internal static RectangleF SeatRect(DeviceFootprint foot, float cx, int variantRank) {
            float ground = LidCenterY(variantRank) + 6f;
            const float maxWidth = 148f, maxHeight = 104f, maxNudge = 6f;
            Rectangle visible = foot.Bounds;
            float k = Math.Min(maxWidth / Math.Max(1, visible.Width), maxHeight / Math.Max(1, visible.Height));
            float w = visible.Width * k, h = visible.Height * k;
            float lean = (visible.X + visible.Width / 2f - (foot.ContactLeft + foot.ContactRight) / 2f) * k * 0.5f;
            return new RectangleF(cx - w / 2f + Math.Max(-maxNudge, Math.Min(maxNudge, lean)), ground - h, w, h);
        }

        static void PaintCasing(Graphics g, int variantRank) {
            bool free = variantRank <= 0;
            bool founder = variantRank >= 3;

            // Soft layered elevation shadow keeping the vitrine grounded cleanly on both light and dark wallpapers.
            CompanionPaint.FillRound(g, new RectangleF(BodyRect.X + 0.5f, BodyRect.Y + 5f, BodyRect.Width - 1f, BodyRect.Height + 0.5f), BodyRadius + 0.5f, Color.FromArgb(free ? 16 : 30, 0, 0, 0));
            CompanionPaint.FillRound(g, new RectangleF(BodyRect.X + 1.5f, BodyRect.Y + 3.5f, BodyRect.Width - 3f, BodyRect.Height - 0.5f), BodyRadius, Color.FromArgb(free ? 24 : 44, 0, 0, 0));
            CompanionPaint.FillRound(g, new RectangleF(BodyRect.X + 2f, BodyRect.Y + 2f, BodyRect.Width - 4f, BodyRect.Height - 1f), BodyRadius, Color.FromArgb(free ? 20 : 38, 0, 0, 0));

            using (var bodyPath = SkinRenderer.RoundRect(BodyRect.X, BodyRect.Y, BodyRect.Width, BodyRect.Height, BodyRadius)) {
                Color top = free ? Color.FromArgb(255, 251, 249, 244)
                    : (founder ? Color.FromArgb(246, 26, 22, 18) : Color.FromArgb(242, 22, 28, 42));
                Color bottom = free ? Color.FromArgb(255, 231, 227, 218)
                    : (founder ? Color.FromArgb(250, 14, 12, 10) : Color.FromArgb(246, 12, 16, 26));
                using (var bg = new LinearGradientBrush(new RectangleF(BodyRect.X - 1f, BodyRect.Y - 1f, BodyRect.Width + 2f, BodyRect.Height + 2f), top, bottom, 105f)) {
                    g.FillPath(bg, bodyPath);
                }

                // Reuse SkinTextureCache so surface grain matches built-in flagship skins; keep frosted noise ultra-subtle to avoid visible tile striping.
                var tex = free ? SkinTextureCache.GetOrCreate("ceramic", 0.12f, true)
                    : (founder ? SkinTextureCache.GetOrCreate("brushedmetal", 0.14f, false) : SkinTextureCache.GetOrCreate("noise", 0.055f, false));
                if (tex != null) g.FillPath(tex, bodyPath);

                // Inner specular rim for machined thickness.
                var innerRect = new RectangleF(BodyRect.X + 1.1f, BodyRect.Y + 1.1f, BodyRect.Width - 2.2f, BodyRect.Height - 2.2f);
                using (var innerPath = SkinRenderer.RoundRect(innerRect.X, innerRect.Y, innerRect.Width, innerRect.Height, BodyRadius - 1f))
                using (var innerPen = new Pen(free ? Color.FromArgb(160, 255, 255, 255) : (founder ? Color.FromArgb(72, 245, 210, 138) : Color.FromArgb(46, 180, 232, 255)), 1f)) {
                    g.DrawPath(innerPen, innerPath);
                }

                // Outer edge treatment matching tier grammar.
                if (founder) {
                    using (var borderBrush = new LinearGradientBrush(BodyRect, Color.FromArgb(238, 250, 224, 152), Color.FromArgb(212, 174, 128, 62), 38f)) {
                        borderBrush.InterpolationColors = new ColorBlend(4) {
                            Colors = new[] {
                                Color.FromArgb(242, 252, 232, 168),
                                Color.FromArgb(215, 214, 166, 86),
                                Color.FromArgb(196, 146, 108, 52),
                                Color.FromArgb(235, 246, 216, 142)
                            },
                            Positions = new[] { 0f, 0.36f, 0.70f, 1f }
                        };
                        using (var pen = new Pen(borderBrush, 1.35f)) g.DrawPath(pen, bodyPath);
                    }
                } else if (!free) {
                    using (var borderBrush = new LinearGradientBrush(BodyRect, Color.FromArgb(168, 104, 214, 255), Color.FromArgb(132, 162, 142, 240), 42f)) {
                        borderBrush.InterpolationColors = new ColorBlend(3) {
                            Colors = new[] {
                                Color.FromArgb(172, 114, 218, 255),
                                Color.FromArgb(118, 146, 172, 226),
                                Color.FromArgb(136, 168, 148, 242)
                            },
                            Positions = new[] { 0f, 0.55f, 1f }
                        };
                        using (var pen = new Pen(borderBrush, 1.15f)) g.DrawPath(pen, bodyPath);
                    }
                } else {
                    using (var pen = new Pen(Color.FromArgb(190, 186, 180, 168), 1f)) g.DrawPath(pen, bodyPath);
                }
            }
        }

        static void PaintChamberBackdrop(Graphics g, float cx, int variantRank, int rimLevel) {
            bool free = variantRank <= 0;
            bool founder = variantRank >= 3;

            // Back wall gradient.
            Color wallTop = free ? Color.FromArgb(255, 50, 52, 58)
                : (founder ? Color.FromArgb(255, 26, 22, 18) : Color.FromArgb(255, 19, 27, 42));
            Color wallBot = free ? Color.FromArgb(255, 30, 32, 36)
                : (founder ? Color.FromArgb(255, 12, 11, 10) : Color.FromArgb(255, 10, 15, 25));
            using (var wallBrush = new LinearGradientBrush(new RectangleF(ChamberRect.X - 1f, ChamberRect.Y - 1f, ChamberRect.Width + 2f, HorizonY - ChamberRect.Y + 4f), wallTop, wallBot, 90f)) {
                g.FillRectangle(wallBrush, ChamberRect.X, ChamberRect.Y, ChamberRect.Width, HorizonY - ChamberRect.Y + 2f);
            }

            // Tier-specific micro texture strictly inside the recessed rear wall.
            if (founder) {
                var mesh = SkinTextureCache.GetOrCreate("acousticmesh", 0.08f, false);
                if (mesh != null) {
                    g.FillRectangle(mesh, ChamberRect.X, ChamberRect.Y, ChamberRect.Width, HorizonY - ChamberRect.Y);
                }
            } else if (!free) {
                using (var dotBrush = new SolidBrush(Color.FromArgb(24, 148, 214, 255))) {
                    for (float y = ChamberRect.Y + 10f; y < HorizonY - 8f; y += 14f) {
                        for (float x = ChamberRect.X + 12f; x < ChamberRect.Right - 8f; x += 14f) {
                            g.FillEllipse(dotBrush, x, y, 1.5f, 1.5f);
                        }
                    }
                }
            }

            // Soft radial studio backlight centered behind the product silhouette so both white defaults and black user mice pop cleanly.
            Color haloCenter = free ? Color.FromArgb(146, 114, 118, 128)
                : (founder ? Color.FromArgb(118 + rimLevel * 9, 212, 166, 86) : Color.FromArgb(136, 76, 150, 206));
            CompanionPaint.GlowEllipse(g, new RectangleF(cx - 88f, ChamberRect.Y + 12f, 176f, 114f), haloCenter);
            Color coreLift = free ? Color.FromArgb(62, 232, 228, 220)
                : (founder ? Color.FromArgb(46 + rimLevel * 5, 255, 232, 172) : Color.FromArgb(52, 180, 232, 255));
            CompanionPaint.GlowEllipse(g, new RectangleF(cx - 56f, ChamberRect.Y + 32f, 112f, 76f), coreLift);

            // Founder hidden vertical acoustic LED strips tracking output volume (0..10), feathered cleanly at top and bottom.
            if (founder) {
                int stripAlpha = Math.Min(190, 38 + rimLevel * 14);
                Color stripCol = Color.FromArgb(stripAlpha, 248, 210, 126);
                float wallMidY = (ChamberRect.Y + HorizonY) / 2f;
                float washH = HorizonY - ChamberRect.Y - 12f;
                CompanionPaint.GlowEllipse(g, new RectangleF(ChamberRect.X - 24f, wallMidY - washH * 0.52f, 48f, washH * 1.04f), stripCol);
                CompanionPaint.GlowEllipse(g, new RectangleF(ChamberRect.Right - 24f, wallMidY - washH * 0.52f, 48f, washH * 1.04f), stripCol);
                Color railPeak = Color.FromArgb(Math.Min(235, 86 + rimLevel * 15), 255, 234, 174);
                Color railEdge = Color.FromArgb(0, railPeak);
                using (var railBrush = new LinearGradientBrush(new RectangleF(ChamberRect.X, ChamberRect.Y + 12f, 4f, HorizonY - ChamberRect.Y - 16f), railEdge, railEdge, 90f)) {
                    railBrush.InterpolationColors = new ColorBlend(3) {
                        Colors = new[] { railEdge, railPeak, railEdge },
                        Positions = new[] { 0f, 0.5f, 1f }
                    };
                    using (var rail = new Pen(railBrush, 1.3f)) {
                        g.DrawLine(rail, ChamberRect.X + 1.5f, ChamberRect.Y + 14f, ChamberRect.X + 1.5f, HorizonY - 4f);
                        g.DrawLine(rail, ChamberRect.Right - 1.5f, ChamberRect.Y + 14f, ChamberRect.Right - 1.5f, HorizonY - 4f);
                    }
                }
            }

            // Full-width architectural glass shelf deck eliminating disc-overhang clipping for keyboards & headsets.
            float deckH = ChamberRect.Bottom - HorizonY;
            Color deckTop = free ? Color.FromArgb(255, 58, 60, 66)
                : (founder ? Color.FromArgb(255, 28, 24, 19) : Color.FromArgb(255, 24, 34, 52));
            Color deckBot = free ? Color.FromArgb(255, 34, 36, 40)
                : (founder ? Color.FromArgb(255, 11, 10, 9) : Color.FromArgb(255, 10, 14, 22));
            using (var deckBrush = new LinearGradientBrush(new RectangleF(ChamberRect.X - 1f, HorizonY - 0.5f, ChamberRect.Width + 2f, deckH + 1f), deckTop, deckBot, 90f)) {
                g.FillRectangle(deckBrush, ChamberRect.X, HorizonY, ChamberRect.Width, deckH);
            }

            // Soft horizon bounce light along the shelf seam.
            Color seamCore = free ? Color.FromArgb(140, 230, 226, 218)
                : (founder ? Color.FromArgb(Math.Min(255, 140 + rimLevel * 11), 252, 222, 148) : Color.FromArgb(190, 124, 224, 255));
            Color seamEdge = Color.FromArgb(0, seamCore);
            using (var seamBrush = new LinearGradientBrush(new RectangleF(ChamberRect.X - 1f, HorizonY - 1f, ChamberRect.Width + 2f, 2f), seamEdge, seamEdge, 0f)) {
                seamBrush.InterpolationColors = new ColorBlend(3) {
                    Colors = new[] { seamEdge, seamCore, seamEdge },
                    Positions = new[] { 0f, 0.5f, 1f }
                };
                using (var seamPen = new Pen(seamBrush, 1.15f)) {
                    g.DrawLine(seamPen, ChamberRect.X, HorizonY + 0.5f, ChamberRect.Right, HorizonY + 0.5f);
                }
            }
            if (founder || !free) {
                CompanionPaint.GlowEllipse(g, new RectangleF(cx - 84f, HorizonY - 6f, 168f, 20f), Color.FromArgb(founder ? (38 + rimLevel * 5) : 44, seamCore));
            }
        }

        // Subtle vertically flipped reflection fading swiftly into the glass shelf deck.
        static void PaintShelfReflection(Graphics g, Bitmap device, DeviceFootprint foot, RectangleF seat, float startOpacity) {
            float maxHeight = Math.Max(0f, ChamberRect.Bottom - (seat.Bottom - 1f));
            int reflH = (int)Math.Floor(Math.Min(22f, maxHeight));
            int reflW = (int)Math.Ceiling(seat.Width);
            if (reflH < 3 || reflW < 4 || foot.Bounds.Width <= 0 || foot.Bounds.Height <= 0) return;

            int srcH = Math.Max(1, Math.Min(foot.Bounds.Height, (int)Math.Round(reflH * foot.Bounds.Height / Math.Max(1f, seat.Height))));
            var srcRect = new Rectangle(foot.Bounds.X, foot.Bounds.Bottom - srcH, foot.Bounds.Width, srcH);

            using (var strip = new Bitmap(reflW, reflH, PixelFormat.Format32bppArgb)) {
                using (var sg = Graphics.FromImage(strip)) {
                    sg.Clear(Color.Transparent);
                    sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    sg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    // Flip vertically inside the temporary strip so the contact edge aligns cleanly at Y=0.
                    sg.DrawImage(device, new[] { new PointF(0f, reflH), new PointF(reflW, reflH), new PointF(0f, 0f) }, srcRect, GraphicsUnit.Pixel);
                }
                BitmapData data = strip.LockBits(new Rectangle(0, 0, reflW, reflH), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
                try {
                    var row = new int[reflW];
                    for (int y = 0; y < reflH; y++) {
                        float t = y / (float)Math.Max(1, reflH - 1);
                        float factor = startOpacity * (1f - t) * (1f - t);
                        IntPtr ptr = new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride);
                        Marshal.Copy(ptr, row, 0, reflW);
                        for (int x = 0; x < reflW; x++) {
                            int px = row[x];
                            int a = (px >> 24) & 0xFF;
                            if (a == 0) continue;
                            int nextA = (int)Math.Round(a * factor);
                            row[x] = (nextA << 24) | (px & 0x00FFFFFF);
                        }
                        Marshal.Copy(row, 0, ptr, reflW);
                    }
                } finally {
                    strip.UnlockBits(data);
                }
                g.DrawImage(strip, new RectangleF(seat.X, seat.Bottom - 1f, reflW, reflH), new RectangleF(0f, 0f, reflW, reflH), GraphicsUnit.Pixel);
            }
        }

        static void PaintContactShadow(Graphics g, RectangleF seat, DeviceFootprint foot) {
            CompanionPaint.GlowEllipse(g, new RectangleF(seat.X - 6f, seat.Bottom - 11f, seat.Width + 12f, 18f), Color.FromArgb(148, 0, 0, 0));
            float k = seat.Width / Math.Max(1, foot.Bounds.Width);
            float left = seat.X + (foot.ContactLeft - foot.Bounds.X) * k;
            float width = Math.Max(18f, (foot.ContactRight - foot.ContactLeft) * k);
            CompanionPaint.GlowEllipse(g, new RectangleF(left - 6f, seat.Bottom - 5f, width + 12f, 9f), Color.FromArgb(225, 0, 0, 0));
        }

        // Discreet stock micro-tag tucked in the clear top-right margin above any device silhouette.
        static void PaintSampleTag(Graphics g, int variantRank) {
            var tag = new RectangleF(ChamberRect.Right - 55f, ChamberRect.Y + 6f, 48f, 15f);
            CompanionPaint.FillRound(g, tag, 7.5f, Color.FromArgb(132, 16, 18, 24));
            CompanionPaint.StrokeRound(g, tag, 7.5f, Color.FromArgb(variantRank >= 3 ? 96 : 64, variantRank >= 3 ? Color.FromArgb(245, 214, 148) : Color.White), 0.8f);
            CompanionPaint.Text(g, SampleTag, CompanionPaint.TextFont, 8.5f, false, Color.FromArgb(220, 240, 242, 248), tag, StringAlignment.Center);
        }

        static void PaintChamberBezel(Graphics g, int variantRank, int rimLevel) {
            bool free = variantRank <= 0;
            bool founder = variantRank >= 3;
            using (var innerPath = SkinRenderer.RoundRect(ChamberRect.X, ChamberRect.Y, ChamberRect.Width, ChamberRect.Height, ChamberRadius))
            using (var rimPen = new Pen(free ? Color.FromArgb(115, 0, 0, 0) : (founder ? Color.FromArgb(Math.Min(230, 125 + rimLevel * 9), 240, 200, 118) : Color.FromArgb(95, 114, 210, 255)), 1f)) {
                g.DrawPath(rimPen, innerPath);
            }
            if (free) {
                // Crisp outer light catch lip below the recessed cavity, mimicking milled Braun ceramic.
                using (var outer = SkinRenderer.RoundRect(ChamberRect.X - 0.8f, ChamberRect.Y - 0.8f, ChamberRect.Width + 1.6f, ChamberRect.Height + 1.6f, ChamberRadius + 0.8f))
                using (var pen = new Pen(Color.FromArgb(150, 255, 255, 255), 0.9f)) {
                    g.DrawPath(pen, outer);
                }
            }
        }

        static void PaintFooterChrome(Graphics g, int variantRank) {
            bool free = variantRank <= 0;
            bool founder = variantRank >= 3;
            Color trackFill = free ? Color.FromArgb(255, 212, 207, 197) : (founder ? Color.FromArgb(210, 14, 12, 10) : Color.FromArgb(180, 12, 18, 28));
            Color trackRim = free ? Color.FromArgb(90, 178, 172, 160) : (founder ? Color.FromArgb(62, 240, 204, 128) : Color.FromArgb(46, 160, 224, 255));
            CompanionPaint.FillRound(g, TrackRect, 3f, trackFill);
            CompanionPaint.StrokeRound(g, TrackRect, 3f, trackRim, 0.7f);
            Color lineCol = free ? Color.FromArgb(64, 172, 164, 152) : (founder ? Color.FromArgb(52, 248, 214, 138) : Color.FromArgb(36, 160, 220, 255));
            using (var pen = new Pen(lineCol, 0.8f)) g.DrawLine(pen, 20f, 171f, 216f, 171f);
        }
    }

    internal enum ConsoleRegion { None, OutputMute, MicMute, Fader }

    // Shared geometry so painting and hit-testing can never disagree.
    internal static class ConsoleRenderer {
        internal const int DetentStep = 5;

        internal static Size Measure(int variantRank) {
            return variantRank >= 2 ? new Size(304, 142) : new Size(172, 72);
        }

        internal static RectangleF Bounds(ConsoleRegion region, int variantRank) {
            if (variantRank >= 2) {
                if (region == ConsoleRegion.MicMute) return new RectangleF(20, 20, 84, 84);
                if (region == ConsoleRegion.OutputMute) return new RectangleF(250, 20, 34, 34);
                if (region == ConsoleRegion.Fader) return new RectangleF(122, 64, 162, 40);
            } else {
                if (region == ConsoleRegion.OutputMute) return new RectangleF(12, 11, 70, 44);
                if (region == ConsoleRegion.MicMute) return new RectangleF(90, 11, 70, 44);
            }
            return RectangleF.Empty;
        }

        internal static ConsoleRegion HitTest(PointF p, int variantRank) {
            ConsoleRegion[] regions = { ConsoleRegion.MicMute, ConsoleRegion.OutputMute, ConsoleRegion.Fader };
            for (int i = 0; i < regions.Length; i++) {
                RectangleF r = Bounds(regions[i], variantRank);
                if (!r.IsEmpty && r.Contains(p)) return regions[i];
            }
            return ConsoleRegion.None;
        }

        internal static bool TryVolumeAt(float x, int variantRank, out int volume) {
            volume = 0;
            RectangleF r = Bounds(ConsoleRegion.Fader, variantRank);
            if (r.IsEmpty || r.Width <= 20f) return false;
            float t = SkinAnimationMath.Clamp01((x - r.X - 10f) / (r.Width - 20f));
            volume = Math.Max(0, Math.Min(100, (int)Math.Round(t * 100f / DetentStep) * DetentStep));
            return true;
        }

        internal static int VolumeAt(float x, int variantRank) {
            int volume;
            return TryVolumeAt(x, variantRank, out volume) ? volume : 0;
        }

        internal static void Paint(Graphics g, SizeF size, CompanionViewState state, int variantRank, int? previewVolume, ConsoleRegion pressed, bool audioDenied = false) {
            CompanionPaint.Prepare(g);
            ApiAudioState audio = state.Audio;
            if (variantRank >= 2) PaintRams(g, size, audio, previewVolume, pressed);
            else PaintFlat(g, size, audio, pressed);
            if (!audioDenied) return;
            RectangleF strip = DeniedStripRect(variantRank);
            CompanionPaint.FillRound(g, strip, strip.Height / 2f, Color.FromArgb(238, 66, 52, 30));
            CompanionPaint.StrokeRound(g, strip, strip.Height / 2f, Color.FromArgb(150, 232, 184, 104), 1f);
            CompanionPaint.Text(g, DeniedText, CompanionPaint.TextFont, 10f, false, Color.FromArgb(255, 255, 226, 172), strip, StringAlignment.Center);
        }

        internal const string DeniedText = "需在设置开启音量控制";

        // Below the controls and clear of the trial watermark in both layouts.
        internal static RectangleF DeniedStripRect(int variantRank) {
            return variantRank >= 2 ? new RectangleF(134, 102.5f, 138, 14) : new RectangleF(20, 56, 132, 14);
        }

        static void PaintFlat(Graphics g, SizeF size, ApiAudioState audio, ConsoleRegion pressed) {
            var body = new RectangleF(4, 3, size.Width - 8, size.Height - 12);
            CompanionPaint.FillRound(g, body, 14, Color.FromArgb(236, 30, 33, 40));
            CompanionPaint.StrokeRound(g, body, 14, Color.FromArgb(60, 255, 255, 255), 1f);
            PaintFlatButton(g, Bounds(ConsoleRegion.OutputMute, 0), audio != null && audio.Available, audio != null && audio.OutputMuted == true, false, pressed == ConsoleRegion.OutputMute);
            PaintFlatButton(g, Bounds(ConsoleRegion.MicMute, 0), audio != null && audio.MicAvailable, audio != null && audio.MicMuted == true, true, pressed == ConsoleRegion.MicMute);
        }

        static void PaintFlatButton(Graphics g, RectangleF r, bool available, bool muted, bool mic, bool down) {
            Color fill = !available ? Color.FromArgb(40, 255, 255, 255) : muted ? Color.FromArgb(255, 200, 62, 54) : Color.FromArgb(down ? 110 : 66, 255, 255, 255);
            CompanionPaint.FillRound(g, r, 9, fill);
            Color ink = available ? Color.FromArgb(255, 244, 246, 250) : Color.FromArgb(120, 244, 246, 250);
            var icon = new RectangleF(r.X + (r.Width - 22) / 2f, r.Y + 4, 22, 22);
            if (mic) MicIcon(g, icon, ink, muted); else SpeakerIcon(g, icon, ink, muted);
            CompanionPaint.Text(g, mic ? "麦克风" : "系统声音", CompanionPaint.TextFont, 10, false, ink, new RectangleF(r.X, r.Y + 27, r.Width, 14), StringAlignment.Center);
        }

        static void PaintRams(Graphics g, SizeF size, ApiAudioState audio, int? previewVolume, ConsoleRegion pressed) {
            var body = new RectangleF(5, 4, size.Width - 10, size.Height - 28);
            CompanionPaint.FillRound(g, new RectangleF(body.X + 1, body.Y + 4, body.Width - 2, body.Height), 16, Color.FromArgb(70, 0, 0, 0));
            CompanionPaint.FillRoundGradient(g, body, 16, Color.FromArgb(255, 58, 60, 64), Color.FromArgb(255, 30, 31, 34));
            CompanionPaint.StrokeRound(g, new RectangleF(body.X + 1, body.Y + 1, body.Width - 2, body.Height - 2), 15, Color.FromArgb(64, 255, 255, 255), 1f);

            bool micOk = audio != null && audio.MicAvailable;
            bool micMuted = micOk && audio.MicMuted == true;
            RectangleF mic = Bounds(ConsoleRegion.MicMute, 2);
            using (var well = new SolidBrush(Color.FromArgb(255, 16, 16, 18))) g.FillEllipse(well, mic);
            // A muted mic latches the cap down, so the state reads without colour.
            float inset = micMuted || pressed == ConsoleRegion.MicMute ? 9f : 5f;
            var cap = new RectangleF(mic.X + inset, mic.Y + inset, mic.Width - inset * 2, mic.Height - inset * 2);
            Color capHi = !micOk ? Color.FromArgb(255, 112, 108, 104) : micMuted ? Color.FromArgb(255, 176, 74, 38) : Color.FromArgb(255, 232, 116, 66);
            Color capLo = !micOk ? Color.FromArgb(255, 78, 75, 72) : micMuted ? Color.FromArgb(255, 146, 56, 26) : Color.FromArgb(255, 196, 82, 38);
            using (var brush = new LinearGradientBrush(cap, micMuted ? capLo : capHi, micMuted ? capHi : capLo, 90f)) g.FillEllipse(brush, cap);
            using (var edge = new Pen(Color.FromArgb(90, 255, 226, 206), 1f)) g.DrawEllipse(edge, cap);
            MicIcon(g, new RectangleF(cap.X + cap.Width / 2f - 14, cap.Y + cap.Height / 2f - 15, 28, 28), Color.FromArgb(255, 255, 246, 238), micMuted);

            Color led = !micOk ? Color.FromArgb(255, 74, 74, 78) : micMuted ? Color.FromArgb(255, 255, 70, 54) : Color.FromArgb(255, 84, 222, 138);
            if (micOk) CompanionPaint.GlowEllipse(g, new RectangleF(113, 17, 22, 22), Color.FromArgb(150, led));
            using (var brush = new SolidBrush(led)) g.FillEllipse(brush, 120.5f, 24.5f, 7, 7);
            CompanionPaint.Text(g, !micOk ? "麦克风不可用" : micMuted ? "麦克风已静音" : "麦克风开启", CompanionPaint.TextFont, 11, true, Color.FromArgb(255, 226, 228, 232), new RectangleF(134, 18, 112, 20), StringAlignment.Near);

            bool outOk = audio != null && audio.Available;
            bool outMuted = outOk && audio.OutputMuted == true;
            RectangleF spk = Bounds(ConsoleRegion.OutputMute, 2);
            CompanionPaint.FillRound(g, spk, 8, outMuted ? Color.FromArgb(255, 176, 74, 38) : Color.FromArgb(pressed == ConsoleRegion.OutputMute ? 100 : 50, 255, 255, 255));
            SpeakerIcon(g, new RectangleF(spk.X + 7, spk.Y + 7, 20, 20), Color.FromArgb(outOk ? 255 : 110, 240, 242, 246), outMuted);

            int? volume = previewVolume.HasValue ? previewVolume : (audio != null ? audio.VolumePercent : null);
            CompanionPaint.Text(g, "VOL " + (volume.HasValue ? volume.Value.ToString(CultureInfo.InvariantCulture) : "--"), CompanionPaint.MonoFont, 12, true, Color.FromArgb(255, 190, 194, 200), new RectangleF(120, 42, 110, 18), StringAlignment.Near);
            RectangleF track = Bounds(ConsoleRegion.Fader, 2);
            float x0 = track.X + 10, span = track.Width - 20, midY = track.Y + 17;
            using (var tick = new Pen(Color.FromArgb(120, 200, 204, 210), 1f)) {
                for (int t = 0; t <= 10; t++) g.DrawLine(tick, x0 + span * t / 10f, midY + 14, x0 + span * t / 10f, midY + (t % 5 == 0 ? 21 : 18));
            }
            CompanionPaint.FillRound(g, new RectangleF(x0 - 3, midY - 3, span + 6, 6), 3, Color.FromArgb(255, 12, 12, 14));
            if (volume.HasValue) {
                float vx = x0 + span * Math.Max(0, Math.Min(100, volume.Value)) / 100f;
                CompanionPaint.FillRound(g, new RectangleF(x0 - 2, midY - 2, Math.Max(4f, vx - x0 + 2), 4), 2, outMuted ? Color.FromArgb(255, 120, 122, 128) : Color.FromArgb(255, 226, 110, 62));
                var knob = new RectangleF(vx - 7, midY - 12, 14, 24);
                CompanionPaint.FillRoundGradient(g, knob, 3, Color.FromArgb(255, 104, 107, 114), Color.FromArgb(255, 46, 48, 53));
                CompanionPaint.StrokeRound(g, knob, 3, Color.FromArgb(255, 14, 14, 16), 1f);
                using (var notch = new Pen(Color.FromArgb(255, 244, 236, 228), 1.4f)) g.DrawLine(notch, vx, midY - 8, vx, midY + 8);
            }
        }

        static void MicIcon(Graphics g, RectangleF r, Color color, bool slashed) {
            float cx = r.X + r.Width / 2f, u = r.Width / 22f;
            using (var pen = new Pen(color, 1.8f * u)) {
                CompanionPaint.FillRound(g, new RectangleF(cx - 3.5f * u, r.Y + 2 * u, 7 * u, 11 * u), 3.5f * u, color);
                g.DrawArc(pen, cx - 6.5f * u, r.Y + 4 * u, 13 * u, 12 * u, 10, 160);
                g.DrawLine(pen, cx, r.Y + 16 * u, cx, r.Y + 19.5f * u);
                g.DrawLine(pen, cx - 4 * u, r.Y + 19.5f * u, cx + 4 * u, r.Y + 19.5f * u);
                if (slashed) g.DrawLine(pen, r.X + 3 * u, r.Y + 2 * u, r.Right - 3 * u, r.Bottom - 2 * u);
            }
        }

        static void SpeakerIcon(Graphics g, RectangleF r, Color color, bool slashed) {
            float u = r.Width / 22f;
            using (var brush = new SolidBrush(color))
            using (var pen = new Pen(color, 1.8f * u)) {
                g.FillPolygon(brush, new[] {
                    new PointF(r.X + 2 * u, r.Y + 8 * u), new PointF(r.X + 6 * u, r.Y + 8 * u), new PointF(r.X + 11 * u, r.Y + 3.5f * u),
                    new PointF(r.X + 11 * u, r.Y + 18.5f * u), new PointF(r.X + 6 * u, r.Y + 14 * u), new PointF(r.X + 2 * u, r.Y + 14 * u) });
                if (slashed) {
                    g.DrawLine(pen, r.X + 14 * u, r.Y + 8 * u, r.X + 20 * u, r.Y + 14 * u);
                    g.DrawLine(pen, r.X + 20 * u, r.Y + 8 * u, r.X + 14 * u, r.Y + 14 * u);
                } else {
                    g.DrawArc(pen, r.X + 8 * u, r.Y + 7 * u, 8 * u, 8 * u, -50, 100);
                    g.DrawArc(pen, r.X + 6 * u, r.Y + 3.5f * u, 15 * u, 15 * u, -50, 100);
                }
            }
        }
    }

    internal enum PixelMood { Asleep, Sleepy, Normal, Happy, Charging }

    internal static class PixelCompanionRenderer {
        internal const int Grid = 16;
        internal static readonly Size LogicalSize = new Size(128, 168);

        internal static readonly string[] Slime = {
            "................", "................", "................", "......oooo......",
            "....oobbbboo....", "...obhhbbbbbo...", "..obhhbbbbbbbo..", "..obbbbbbbbbbo..",
            ".obbbbbbbbbbbbo.", ".obbbbbbbbbbbbo.", ".obbbbbbbbbbbbo.", ".obbbbbbbbbbbbo.",
            ".oobbbbbbbbbboo.", "..oooooooooooo..", "................", "................" };
        internal static readonly string[] Cat = {
            "................", "..oo........oo..", "..opo......opo..", "..occcooooccco..",
            "..occcsccsccco..", "..occcccccccco..", "..occcccccccco..", "..occcccccccco..",
            "..ocwwwnnwwwco..", "..occwwwwwwcco..", "...occcccccco...", "..occcccccccco..",
            "..occwwwwwwccot.", "..occwwwwwwccot.", "..occoccccoccot.", "...oo.oooo.oo..." };
        internal static readonly string[] Astronaut = {
            ".......rr.......", "....oooooooo....", "...owwwwwwwwo...", "..owvvvvvvvvwo..",
            "..owvvvvvvvvwo..", "..owvvvvvvvvwo..", "..owvvvvvvvvwo..", "..owwvvvvvvwwo..",
            "...owwwwwwwwo...", "..ogwwwwwwwwgo..", ".ogowwccccwwogo.", ".ogowwccccwwogo.",
            "..oowwwwwwwwoo..", "...owwwoowwwo...", "...oggo..oggo...", "...oooo..oooo..." };

        internal static PixelMood ResolveMood(CompanionViewState state) {
            var dev = state.Connected ? state.Primary : null;
            if (dev == null || !dev.Online) return PixelMood.Asleep;
            if (dev.Charging) return PixelMood.Charging;
            if (dev.Low || dev.Percent.Value <= 15) return PixelMood.Sleepy;
            return dev.Percent.Value >= 80 ? PixelMood.Happy : PixelMood.Normal;
        }

        static string MoodText(PixelMood mood) {
            if (mood == PixelMood.Asleep) return "离线休眠中";
            if (mood == PixelMood.Sleepy) return "困了，该充电了";
            if (mood == PixelMood.Charging) return "充电中";
            return mood == PixelMood.Happy ? "电量充沛" : "状态良好";
        }

        // Largest whole-number zoom that fits, computed in device pixels so sprites stay crisp at any DPI.
        internal static int IntegerScale(float dpiScale) {
            return Math.Max(1, (int)Math.Floor(112f * dpiScale / Grid));
        }

        internal static void Paint(Graphics g, SizeF size, CompanionViewState state, int variantRank, int character) {
            CompanionPaint.Prepare(g);
            PixelMood mood = ResolveMood(state);
            var dev = state.Connected ? state.Primary : null;
            int percent = dev != null && dev.Percent.HasValue ? Math.Max(0, Math.Min(100, dev.Percent.Value)) : 0;

            if (variantRank == 1) {
                CompanionPaint.FillRoundGradient(g, new RectangleF(2, 2, size.Width - 4, 118), 12, Color.FromArgb(255, 210, 206, 190), Color.FromArgb(255, 176, 172, 158));
                CompanionPaint.FillRound(g, new RectangleF(8, 8, size.Width - 16, 106), 5, Color.FromArgb(255, 155, 188, 15));
            } else {
                CompanionPaint.GlowEllipse(g, new RectangleF(14, 96, size.Width - 28, 26), Color.FromArgb(110, 0, 0, 0));
            }
            if (mood == PixelMood.Charging) CompanionPaint.GlowEllipse(g, new RectangleF(2, 4, size.Width - 4, 116), variantRank == 1 ? Color.FromArgb(150, 224, 248, 128) : variantRank == 0 ? Color.FromArgb(130, 255, 255, 255) : Color.FromArgb(150, 255, 214, 92));

            using (Bitmap sprite = BuildSprite(variantRank, character, mood, percent)) {
                float dpi;
                using (Matrix m = g.Transform) dpi = m.Elements[0];
                int zoom = IntegerScale(dpi);
                if (variantRank == 1) zoom = Math.Max(1, (int)Math.Floor(98f * dpi / Grid));
                int side = Grid * zoom;
                var saved = g.Save();
                try {
                    g.ResetTransform();
                    g.SmoothingMode = SmoothingMode.None;
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    int x = (int)Math.Round((size.Width * dpi - side) / 2f);
                    int y = (int)Math.Round((variantRank == 1 ? 61f : 58f) * dpi - side / 2f);
                    g.DrawImage(sprite, new Rectangle(x, y, side, side), 0, 0, Grid, Grid, GraphicsUnit.Pixel);
                } finally {
                    g.Restore(saved);
                }
            }

            var plate = new RectangleF(8, 124, size.Width - 16, 20);
            CompanionPaint.FillRound(g, plate, 6, Color.FromArgb(206, 18, 20, 25));
            string text = MoodText(mood) + (dev != null && dev.Percent.HasValue ? " " + CompanionPaint.PercentText(dev) : "");
            CompanionPaint.Text(g, text, CompanionPaint.TextFont, 10.5f, true, mood == PixelMood.Sleepy ? Color.FromArgb(255, 255, 160, 148) : Color.FromArgb(255, 236, 238, 242), plate, StringAlignment.Center);
        }

        internal static Bitmap BuildSprite(int variantRank, int character, PixelMood mood, int percent) {
            string[] art = variantRank >= 3 ? (character == 1 ? Astronaut : Cat) : Slime;
            bool slime = ReferenceEquals(art, Slime);
            var bmp = new Bitmap(Grid, Grid, PixelFormat.Format32bppArgb);
            try {
                // The slime doubles as a gauge: rows 4-12 fill from the bottom with charge.
                int fillFrom = 13 - (int)Math.Ceiling(percent * 9 / 100.0);
                for (int y = 0; y < Grid; y++) {
                    for (int x = 0; x < Grid; x++) {
                        char c = art[y][x];
                        if (c == '.') continue;
                        bmp.SetPixel(x, y, slime ? SlimeColor(c, variantRank, y >= fillFrom) : FullColor(c, mood));
                    }
                }
                Color ink = !slime ? (character == 1 ? Color.FromArgb(255, 126, 240, 255) : Color.FromArgb(255, 40, 28, 34))
                    : variantRank == 1 ? Color.FromArgb(255, 15, 56, 15) : Color.FromArgb(255, 20, 20, 24);
                int eyeY = slime ? 8 : character == 1 ? 4 : 6;
                PaintFace(bmp, eyeY, mood, ink, slime || character == 1);
                PaintMoodMark(bmp, mood, variantRank == 1 ? ink : variantRank == 0 ? Color.FromArgb(255, 226, 228, 232) : Color.FromArgb(255, 255, 214, 74));
                return bmp;
            } catch {
                bmp.Dispose();
                throw;
            }
        }

        static void PaintFace(Bitmap bmp, int y, PixelMood mood, Color ink, bool mouth) {
            int[] eyes = { 5, 10 };
            for (int i = 0; i < eyes.Length; i++) {
                int x = eyes[i];
                if (mood == PixelMood.Happy) {
                    bmp.SetPixel(x - 1, y + 1, ink);
                    bmp.SetPixel(x, y, ink);
                    bmp.SetPixel(x + 1, y + 1, ink);
                } else if (mood == PixelMood.Asleep || mood == PixelMood.Sleepy) {
                    bmp.SetPixel(x, y + 1, ink);
                    bmp.SetPixel(i == 0 ? x - 1 : x + 1, y + 1, ink);
                    if (mood == PixelMood.Sleepy) bmp.SetPixel(x, y, Color.FromArgb(150, ink));
                } else {
                    bmp.SetPixel(x, y, ink);
                    bmp.SetPixel(x, y + 1, ink);
                }
            }
            if (!mouth || mood == PixelMood.Asleep) return;
            bmp.SetPixel(7, y + 2, ink);
            bmp.SetPixel(8, y + 2, ink);
        }

        static void PaintMoodMark(Bitmap bmp, PixelMood mood, Color color) {
            int[] points;
            if (mood == PixelMood.Asleep) points = new[] { 13, 0, 14, 0, 15, 0, 14, 1, 13, 2, 14, 2, 15, 2 };
            else if (mood == PixelMood.Charging) points = new[] { 2, 0, 1, 1, 0, 2, 1, 2, 2, 2, 1, 3, 0, 4 };
            else return;
            for (int i = 0; i < points.Length; i += 2) bmp.SetPixel(points[i], points[i + 1], color);
        }

        static Color SlimeColor(char c, int variantRank, bool filled) {
            if (variantRank == 1) {
                if (c == 'o') return Color.FromArgb(255, 15, 56, 15);
                if (c == 'h' && filled) return Color.FromArgb(255, 180, 208, 60);
                return filled ? Color.FromArgb(255, 48, 98, 48) : Color.FromArgb(255, 139, 172, 15);
            }
            if (c == 'o') return Color.FromArgb(255, 38, 40, 46);
            if (c == 'h') return Color.FromArgb(255, 255, 255, 255);
            return filled ? Color.FromArgb(255, 206, 210, 218) : Color.FromArgb(255, 112, 116, 126);
        }

        static Color FullColor(char c, PixelMood mood) {
            Color color;
            switch (c) {
                case 'o': color = Color.FromArgb(255, 44, 32, 40); break;
                case 'c': color = Color.FromArgb(255, 240, 160, 76); break;
                case 's': color = Color.FromArgb(255, 200, 112, 44); break;
                case 'p': color = Color.FromArgb(255, 252, 168, 170); break;
                case 'n': color = Color.FromArgb(255, 226, 98, 108); break;
                case 't': color = Color.FromArgb(255, 212, 124, 50); break;
                case 'v': color = Color.FromArgb(255, 24, 40, 78); break;
                case 'g': color = Color.FromArgb(255, 142, 152, 176); break;
                case 'r': color = Color.FromArgb(255, 255, 82, 82); break;
                default: color = Color.FromArgb(255, 250, 246, 238); break;
            }
            return mood == PixelMood.Asleep ? SkinAnimationMath.LerpColor(color, Color.FromArgb(255, 74, 80, 104), 0.45f) : color;
        }
    }
}
