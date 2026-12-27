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
using MyFinder.SharedUi;

namespace MyFinderSkinWidget {
    internal static class CompanionPaint {
        internal const string TextFont = "Microsoft YaHei UI";
        internal const string DisplayFont = "Segoe UI Semibold";
        internal static readonly Color LevelGood = Color.FromArgb(255, 52, 168, 112);
        internal static readonly Color LevelWarn = Color.FromArgb(255, 226, 142, 34);
        internal static readonly Color LevelLow = Color.FromArgb(255, 220, 66, 58);
        static readonly Color LevelUnknown = Color.FromArgb(255, 138, 141, 146);

        internal static void Prepare(Graphics g) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
        }

        internal static Color LevelColor(ApiDeviceSnapshot dev) {
            if (dev == null || !dev.Online || !dev.Percent.HasValue) return LevelUnknown;
            if (dev.Charging) return LevelGood;
            if (dev.Low || dev.Percent.Value <= 15) return LevelLow;
            return dev.Percent.Value <= 35 ? LevelWarn : LevelGood;
        }

        // Ink for text on the shell. High contrast drops every tint.
        internal static Color Ink(PluginAppearance look) {
            if (look.HighContrast) return look.Dark ? Color.White : Color.Black;
            return CompanionMaterial.C(look.Dark ? 0xFFF4EFE2u : 0xFF22241Fu);
        }

        internal static Color MutedInk(PluginAppearance look) {
            return look.HighContrast ? Ink(look) : CompanionMaterial.C(look.Dark ? 0xFFA9A59Bu : 0xFF625E56u);
        }

        // Text-safe versions of the level colours: the fills themselves are too light for small type by day.
        internal static Color PercentInk(ApiDeviceSnapshot dev, PluginAppearance look) {
            if (dev == null || !dev.Online || !dev.Percent.HasValue) return MutedInk(look);
            Color level = LevelColor(dev);
            if (level == LevelLow) return CompanionMaterial.C(look.Dark ? 0xFFFF8272u : 0xFFB3261Eu);
            if (level == LevelWarn) return CompanionMaterial.C(look.Dark ? 0xFFF5B74Eu : 0xFF8F4E00u);
            if (dev.Charging) return CompanionMaterial.C(look.Dark ? 0xFF5BD79Eu : 0xFF1C6E46u);
            return Ink(look);
        }

        internal static Color[] CeramicStops(bool night) {
            return night ? CompanionMaterial.Cs(0xFF3A3C41, 0xFF26282C, 0xFF17181B) : CompanionMaterial.Cs(0xFFFFFFFF, 0xFFF6F3EC, 0xFFE2DDD2);
        }

        internal static Color[] CeramicRim(bool night) {
            return night ? CompanionMaterial.Cs(0x5CFFFFFF, 0x1AFFFFFF, 0x0DFFFFFF) : CompanionMaterial.Cs(0xFFFFFFFF, 0x99FFFFFF, 0x40FFFFFF);
        }

        internal static void StatusJewel(Graphics g, float x, float y, float r, ApiDeviceSnapshot dev) {
            CompanionMaterial.Jewel(g, x, y, r, LevelColor(dev), dev != null && dev.Online);
        }

        // The empty battery channel; the level is poured in later by BatteryTube.
        internal static void MilledTrack(Graphics g, RectangleF track, bool night) {
            float radius = track.Height / 2f;
            using (var path = CompanionMaterial.Round(track, radius)) {
                CompanionMaterial.Fill(g, path, night ? 0xFF0B0C0Du : 0xFFD3CDC0u);
                CompanionMaterial.InnerShadow(g, path, 0, 1, 2, night ? 0xCC000000u : 0x662A2620u);
            }
            CompanionMaterial.EdgeRing(g, RectangleF.Inflate(track, 0.8f, 0.8f), radius + 0.8f, 90f, 0.8f, CompanionMaterial.P(0f, 1f), night ? CompanionMaterial.Cs(0x00FFFFFF, 0x33FFFFFF) : CompanionMaterial.Cs(0x00FFFFFF, 0xF2FFFFFF));
        }

        internal static void BatteryTube(Graphics g, RectangleF track, ApiDeviceSnapshot dev, bool gold) {
            if (dev == null || !dev.Percent.HasValue || dev.Percent.Value <= 0) return;
            Color level = LevelColor(dev), lo, hi;
            if (level == LevelLow) { lo = CompanionMaterial.C(0xFFC93B32); hi = CompanionMaterial.C(0xFFF0705E); }
            else if (level == LevelWarn) { lo = CompanionMaterial.C(0xFFD08A1E); hi = CompanionMaterial.C(0xFFF5B74E); }
            else if (level == LevelUnknown) { lo = CompanionMaterial.C(0xFF75787E); hi = CompanionMaterial.C(0xFF8A8D92); }
            else if (gold && !dev.Charging) { lo = CompanionMaterial.C(0xFFC9983C); hi = CompanionMaterial.C(0xFF4FC790); }
            else { lo = CompanionMaterial.C(0xFF2B8F5F); hi = CompanionMaterial.C(0xFF45C48A); }
            CompanionMaterial.Tube(g, track, Math.Min(100, dev.Percent.Value) / 100f, lo, hi);
        }

        internal static void FillRound(Graphics g, RectangleF r, float radius, Color color) {
            using (var path = CompanionMaterial.Round(r, radius)) CompanionMaterial.Fill(g, path, color);
        }

        internal static void StrokeRound(Graphics g, RectangleF r, float radius, Color color, float width) {
            using (var path = CompanionMaterial.Round(r, radius))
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

        // Steps the type down until the whole phrase fits, so a status line is never cut short.
        internal static void FitText(Graphics g, string text, string family, float px, float minPx, bool bold, Color color, RectangleF r, StringAlignment align) {
            if (String.IsNullOrEmpty(text)) return;
            for (; px > minPx; px -= 0.5f) {
                using (var font = SkinRenderer.CreateFontSafe(family, px, bold)) if (g.MeasureString(text, font).Width <= r.Width) break;
            }
            Text(g, text, family, px, bold, color, r, align);
        }

        internal static string DeviceName(ApiDeviceSnapshot dev) {
            return dev == null ? PluginText.T("暂无外设") : SkinSecurity.SanitizeUntrustedText(dev.Name ?? "", 24);
        }

        internal static string PercentText(ApiDeviceSnapshot dev) {
            if (dev == null || !dev.Percent.HasValue) return "--";
            return Math.Max(0, Math.Min(100, dev.Percent.Value)).ToString(CultureInfo.InvariantCulture) + "%";
        }

        internal static RectangleF WatermarkRect(SizeF size) {
            return new RectangleF((size.Width - 118f) / 2f, size.Height - 21f, 118f, 17f);
        }

        internal static void TrialWatermark(Graphics g, SizeF size, string badge) { TrialWatermark(g, size, badge, PluginAppearance.Night); }

        internal static void TrialWatermark(Graphics g, SizeF size, string badge, PluginAppearance look) {
            if (String.IsNullOrEmpty(badge)) return;
            RectangleF r = WatermarkRect(size);
            FillRound(g, r, 8.5f, CompanionMaterial.C(look.Dark ? 0xD818140Eu : 0xEBFFF6E0u));
            StrokeRound(g, r, 8.5f, CompanionMaterial.C(look.Dark ? 0xC8D6B268u : 0xFFB98A48u), 1f);
            Text(g, badge, TextFont, 10f, true, CompanionMaterial.C(look.Dark ? 0xFFF6DEA4u : 0xFF6E4712u), r, StringAlignment.Center);
        }
    }

    internal static class FlipClockRenderer {
        internal const float VuSweep = 48f;
        static readonly RectangleF Body = new RectangleF(5, 4, 238, 105);
        static readonly RectangleF Lens = new RectangleF(14, 13, 154, 52);
        static readonly RectangleF Track = new RectangleF(18, 93, 212, 6);
        static readonly RectangleF WideBody = new RectangleF(5, 4, 306, 211);
        static readonly RectangleF VuBezel = new RectangleF(20, 112, 272, 86);
        static readonly RectangleF VuFace = new RectangleF(23.5f, 115.5f, 265, 79);
        static readonly PointF Pivot = new PointF(156, 205);
        const float VuRadius = 74f;
        static readonly float[] DigitAdvance = { 31, 31, 14, 31, 31 };
        static readonly float[] FlapX = { 20, 84, 0, 168, 232 };
        static readonly float[] PinX = { 19, 82, 145, 167, 230, 293 };

        internal const int TrialClearancePx = 22;

        internal static RectangleF ChassisBounds(int variantRank) {
            return variantRank >= 2 ? WideBody : Body;
        }

        internal static Size Measure(int variantRank) {
            // Reserve +22px bottom clearance on the trial-eligible wide clock so the trial watermark never overlaps the chassis.
            return variantRank >= 2 ? new Size(316, 222 + TrialClearancePx) : new Size(248, 116);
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
            Paint(g, size, state, variantRank, local, previousTime, progress, PluginAppearance.Night, null);
        }

        internal static void Paint(Graphics g, SizeF size, CompanionViewState state, int variantRank, DateTime local, string previousTime, float progress, PluginAppearance look, ChassisCache cache = null) {
            CompanionPaint.Prepare(g);
            if (variantRank >= 2) {
                int? max, average;
                bool charging;
                state.GetOnlineLevels(out max, out average, out charging);
                bool lit = max.HasValue;
                ChassisCache.Draw(g, size, cache, "clock", 2, look, lit ? "lit" : "", delegate(Graphics cg, SizeF cs) { PaintSplitFlapChassis(cg, look, lit); });
                PaintSplitFlap(g, local, previousTime, progress, look, max, average, charging);
            } else {
                ChassisCache.Draw(g, size, cache, "clock", 0, look, null, delegate(Graphics cg, SizeF cs) { PaintCeramicChassis(cg, look); });
                PaintCeramic(g, state, local, look);
            }
        }

        // v2.3 P4: the tier's photographic chassis (leica / walnut / obsidian) carries the four-flap layout for every
        // paid tier. Live digits flip on the chassis' own flap faces and the VU reading becomes a linear dial in the
        // lower window. A null shell is exactly the vector clock above.
        internal static void Paint(Graphics g, SizeF size, CompanionViewState state, int variantRank, DateTime local, string previousTime, float progress, PluginAppearance look, ChassisCache cache, ShellSpec shell, int tierRank) {
            if (shell == null) {
                Paint(g, size, state, variantRank, local, previousTime, progress, look, cache);
                return;
            }
            CompanionPaint.Prepare(g);
            int? max, average;
            bool charging;
            state.GetOnlineLevels(out max, out average, out charging);
            RectangleF dest = ShellRect(shell);
            bool lit = max.HasValue;
            ChassisCache.Draw(g, size, cache, "clock-shell", tierRank, look, shell.Stem, delegate(Graphics cg, SizeF cs) {
                if (ShellCatalog.Draw(cg, shell, dest, look)) ShellCatalog.DrawBadge(cg, tierRank, dest, 9f);
                else PaintSplitFlapChassis(cg, look, lit);
            });
            PaintShellFace(g, shell, dest, local, previousTime, progress, look, max, average, charging);
        }

        // Where the shell sits: the wide chassis box, the shell's own aspect, top-aligned (trial clearance stays below).
        internal static RectangleF ShellRect(ShellSpec shell) {
            return shell.FitInto(WideBody);
        }

        // Characters of "HH:mm" -> flap cavity (the colon is part of the chassis art).
        static readonly int[] ShellFlapOf = { 0, 1, -1, 2, 3 };

        static void PaintShellFace(Graphics g, ShellSpec shell, RectangleF dest, DateTime local, string previousTime, float progress, PluginAppearance look, int? max, int? average, bool charging) {
            string now = TimeText(local);
            string prev = previousTime != null && previousTime.Length == now.Length ? previousTime : now;
            Color ink = look.HighContrast ? (shell.DarkFaces ? Color.White : Color.Black) : CompanionMaterial.C(shell.DarkFaces ? 0xFFF3EBDAu : 0xFF1E1C19u);
            Color face = CompanionMaterial.C(shell.DarkFaces ? 0xFF25272Cu : 0xFFF1EADBu);
            for (int i = 0; i < now.Length && i < ShellFlapOf.Length; i++) {
                int flap = ShellFlapOf[i];
                if (flap < 0) continue;
                RectangleF r = shell.Cavity(flap, dest);
                if (r.Width < 4f || r.Height < 4f) continue;
                PaintShellFlap(g, r, prev[i], now[i], prev[i] == now[i] ? 1f : progress, ink, face);
            }
            PaintShellDial(g, shell.Cavity(ShellCatalog.ClockWindow, dest), look, max, average, charging);
        }

        // Same half-card mechanics as PaintFlap, but the resting halves are the chassis' own printed flaps:
        // only the moving half carries an opaque face, so the two digits never overlap.
        static void PaintShellFlap(Graphics g, RectangleF r, char from, char to, float progress, Color ink, Color face) {
            PaintShellFlapHalf(g, r, to, true, 1f, ink, null);
            if (progress >= 1f) {
                PaintShellFlapHalf(g, r, to, false, 1f, ink, null);
                return;
            }
            PaintShellFlapHalf(g, r, from, false, 1f, ink, null);
            bool falling = progress < 0.5f;
            float reach = falling ? 1f - 2f * Math.Max(0f, progress) : 2f * progress - 1f;
            PaintFlapShadow(g, r, falling, reach);
            PaintShellFlapHalf(g, r, falling ? from : to, falling, reach, ink, face);
        }

        static void PaintShellFlapHalf(Graphics g, RectangleF r, char digit, bool top, float scaleY, Color ink, Color? face) {
            if (scaleY < 0.03f) return;
            float mid = r.Y + r.Height / 2f;
            var saved = g.Save();
            try {
                g.TranslateTransform(0, mid);
                g.ScaleTransform(1f, scaleY);
                g.TranslateTransform(0, -mid);
                g.SetClip(top ? new RectangleF(r.X - 1, r.Y - 1, r.Width + 2, r.Height / 2f + 1f) : new RectangleF(r.X - 1, mid, r.Width + 2, r.Height / 2f + 1), CombineMode.Intersect);
                if (face.HasValue) {
                    using (var card = CompanionMaterial.Round(r, Math.Min(6f, r.Width * 0.1f))) {
                        CompanionMaterial.Fill(g, card, face.Value);
                        if (scaleY < 1f) CompanionMaterial.Fill(g, card, top ? Color.FromArgb((int)(150 * (1f - scaleY)), 9, 12, 23) : Color.FromArgb((int)(70 * (1f - scaleY)), 255, 253, 246));
                    }
                }
                CompanionPaint.Text(g, digit.ToString(), "Segoe UI", r.Height * 0.74f, true, ink, new RectangleF(r.X - r.Width * 0.2f, r.Y - r.Height * 0.06f, r.Width * 1.4f, r.Height * 1.1f), StringAlignment.Center);
            } finally {
                g.Restore(saved);
            }
        }

        // Linear tuning-dial reading of the two VU values (MAX red, AVG ink) across the chassis' lower window.
        static void PaintShellDial(Graphics g, RectangleF w, PluginAppearance look, int? max, int? average, bool charging) {
            if (w.Width < 40f || w.Height < 16f) return;
            Color ink = look.HighContrast ? Color.Black : CompanionMaterial.C(0xFF2A2118u);
            Color red = look.HighContrast ? Color.Black : CompanionMaterial.C(0xFFB8301Cu);
            float padX = Math.Max(10f, w.Width * 0.06f);
            float left = w.X + padX, right = w.Right - padX;
            float rowH = Math.Max(10f, w.Height * 0.36f);
            float baseY = w.Bottom - Math.Max(7f, w.Height * 0.24f);
            for (int i = 0; i <= 20; i++) {
                bool major = i % 5 == 0;
                float x = left + (right - left) * i / 20f;
                using (var pen = new Pen(Color.FromArgb(major ? 210 : 120, ink), major ? 1.1f : 0.7f)) g.DrawLine(pen, x, baseY - (major ? w.Height * 0.2f : w.Height * 0.11f), x, baseY);
                if (major) CompanionPaint.Text(g, (i * 5).ToString(CultureInfo.InvariantCulture), CompanionPaint.DisplayFont, 6.5f, false, ink, new RectangleF(x - 12f, baseY, 24f, w.Bottom - baseY), StringAlignment.Center);
            }
            float textPx = Math.Min(11f, rowH * 0.78f);
            float half = (right - left) / 2f;
            CompanionPaint.Text(g, "MAX " + Number(max), CompanionPaint.DisplayFont, textPx, false, red, new RectangleF(left, w.Y + 1f, half, rowH), StringAlignment.Near);
            CompanionPaint.Text(g, "AVG " + Number(average), CompanionPaint.DisplayFont, textPx, false, ink, new RectangleF(left + half, w.Y + 1f, half - 8f, rowH), StringAlignment.Far);
            DialPointer(g, left, right, w.Y + 1f + rowH, baseY, average, ink, 1.6f);
            DialPointer(g, left, right, w.Y + 1f + rowH, baseY, max, red, 1.3f);
            CompanionMaterial.Jewel(g, w.Right - padX * 0.45f, w.Y + rowH * 0.6f, 2.6f, CompanionMaterial.C(charging ? 0xFF54E28Cu : 0xFFFF5C30u), max.HasValue);
        }

        static void DialPointer(Graphics g, float left, float right, float top, float bottom, int? value, Color color, float width) {
            if (!value.HasValue || bottom - top < 3f) return;
            float x = left + (right - left) * Math.Max(0, Math.Min(100, value.Value)) / 100f;
            using (var pen = new Pen(color, width)) g.DrawLine(pen, x, top + 2f, x, bottom);
            using (var head = new SolidBrush(color)) g.FillPolygon(head, new[] { new PointF(x - 3f, top), new PointF(x + 3f, top), new PointF(x, top + 4f) });
        }

        // Braun desk clock: pressed ceramic shell, recessed glass lens, engraved scale and a milled channel.
        static void PaintCeramicChassis(Graphics g, PluginAppearance look) {
            bool n = look.Dark;
            CompanionPaint.Prepare(g);
            using (var body = CompanionMaterial.Round(Body, 20f)) {
                CompanionMaterial.DropShadow(g, body, 0, 3, 5, n ? 0x80000000u : 0x40221E18u);
                CompanionMaterial.FillStops(g, body, 58f, CompanionMaterial.P(0f, 0.55f, 1f), CompanionPaint.CeramicStops(n));
                CompanionMaterial.Grain(g, body, n ? 1.3f : 1f);
                CompanionMaterial.EdgeRing(g, Body, 20f, 90f, 1.6f, CompanionMaterial.P(0f, 0.5f, 1f), CompanionPaint.CeramicRim(n));
                CompanionMaterial.Stroke(g, body, n ? 0xCC08090Au : 0x2E2A2620u, 0.8f);
                if (look.HighContrast) CompanionMaterial.ContrastOutline(g, body, n);
            }
            CompanionMaterial.Lip(g, Lens, 11f, 1.2f, n);
            using (var lens = CompanionMaterial.Round(Lens, 11f)) {
                CompanionMaterial.FillStops(g, lens, 90f, CompanionMaterial.P(0f, 0.55f, 1f), n ? CompanionMaterial.Cs(0xFF08090A, 0xFF101214, 0xFF181A1D) : CompanionMaterial.Cs(0xFFC9CCC2, 0xFFD9DBD2, 0xFFE4E6DE));
                CompanionMaterial.InnerShadow(g, lens, 0, 2, 5, n ? 0xD9000000u : 0x5C2A2E24u);
                var saved = g.Save();
                g.SetClip(lens, CombineMode.Intersect);
                using (var sheen = CompanionMaterial.Polygon(Lens.X, Lens.Y, Lens.X + 74, Lens.Y, Lens.X + 34, Lens.Bottom, Lens.X, Lens.Bottom)) {
                    CompanionMaterial.FillStops(g, sheen, 38f, CompanionMaterial.P(0f, 0.55f, 1f), n ? CompanionMaterial.Cs(0x1FFFFFFF, 0x08FFFFFF, 0x00FFFFFF) : CompanionMaterial.Cs(0x66FFFFFF, 0x1FFFFFFF, 0x00FFFFFF));
                }
                g.Restore(saved);
            }
            for (int i = 0; i <= 20; i++) {
                bool major = i % 5 == 0;
                float x = Track.X + 3f + (Track.Width - 6f) * i / 20f;
                using (var pen = new Pen(CompanionMaterial.C(n ? (major ? 0x8CEDE8DCu : 0x3DEDE8DCu) : (major ? 0x8C3C3A36u : 0x3D3C3A36u)), major ? 1f : 0.7f)) g.DrawLine(pen, x, major ? 86.6f : 88f, x, 89.8f);
            }
            CompanionPaint.MilledTrack(g, Track, n);
        }

        static void PaintCeramic(Graphics g, CompanionViewState state, DateTime local, PluginAppearance look) {
            Color ink = CompanionPaint.Ink(look), muted = CompanionPaint.MutedInk(look);
            string time = TimeText(local);
            float x = Lens.X + 8f;
            for (int i = 0; i < time.Length; i++) {
                bool colon = i == 2;
                CompanionPaint.Text(g, time[i].ToString(), CompanionPaint.DisplayFont, 45f, false, ink, new RectangleF(x - 12f, Lens.Y - 3f - (colon ? 4f : 0f), DigitAdvance[i] + 24f, Lens.Height + 4f), StringAlignment.Center);
                x += DigitAdvance[i];
            }
            CompanionPaint.Text(g, local.ToString("MM.dd", CultureInfo.InvariantCulture), CompanionPaint.DisplayFont, 16f, false, ink, new RectangleF(170, 18, 64, 20), StringAlignment.Far);
            CompanionPaint.Text(g, local.ToString("ddd", CultureInfo.InvariantCulture).ToUpperInvariant(), CompanionPaint.DisplayFont, 12f, false, CompanionMaterial.C(look.Dark ? 0xFFF0704Fu : 0xFFC23A1Fu), new RectangleF(170, 39, 64, 16), StringAlignment.Far);

            var dev = state.Connected ? state.Primary : null;
            CompanionPaint.StatusJewel(g, 22.5f, 77.5f, 2.8f, dev);
            CompanionPaint.Text(g, CompanionPaint.DeviceName(dev), CompanionPaint.TextFont, 11f, false, muted, new RectangleF(29, 69, 138, 17), StringAlignment.Near);
            CompanionPaint.Text(g, CompanionPaint.PercentText(dev), CompanionPaint.DisplayFont, 13f, false, CompanionPaint.PercentInk(dev, look), new RectangleF(170, 69, 62, 17), StringAlignment.Far);
            CompanionPaint.BatteryTube(g, Track, dev, false);
        }

        // Studio aluminium by day, graphite and brass by night, around two flap wells and a back-lit meter.
        static void PaintSplitFlapChassis(Graphics g, PluginAppearance look, bool lit) {
            bool n = look.Dark;
            CompanionPaint.Prepare(g);
            using (var body = CompanionMaterial.Round(WideBody, 18f)) {
                CompanionMaterial.DropShadow(g, body, 0, 3, 5, n ? 0x99000000u : 0x4D221E18u);
                CompanionMaterial.FillStops(g, body, 90f, CompanionMaterial.P(0f, 0.06f, 0.5f, 0.94f, 1f), n
                    ? CompanionMaterial.Cs(0xFF64616D, 0xFF38353D, 0xFF24222A, 0xFF131317, 0xFF1D1D21)
                    : CompanionMaterial.Cs(0xFFFFFFFF, 0xFFECEDEE, 0xFFDADCDE, 0xFFBFC2C6, 0xFFD2D5D8));
                CompanionMaterial.Grain(g, body, 1.2f);
                CompanionMaterial.EdgeRing(g, WideBody, 18f, 34f, 1.4f, CompanionMaterial.P(0f, 0.21f, 0.43f, 0.82f, 1f), n
                    ? CompanionMaterial.Cs(0x8CFFE9C8, 0x33FFFFFF, 0x1AFFFFFF, 0x33FFE9C8, 0x80E3B064)
                    : CompanionMaterial.Cs(0xFFFFFFFF, 0xB3FFFFFF, 0x66FFFFFF, 0x4DFFFFFF, 0xD9FFFFFF));
                CompanionMaterial.Stroke(g, body, n ? 0xE6070809u : 0x40303338u, 0.8f);
                if (look.HighContrast) CompanionMaterial.ContrastOutline(g, body, n);
            }
            Color[] shellLip = n ? CompanionMaterial.Cs(0xB3000000, 0x33000000, 0x4DFFFFFF) : CompanionMaterial.Cs(0x66303338, 0x33FFFFFF, 0xFFFFFFFF);
            float[] wells = { 15f, 163f };
            for (int i = 0; i < wells.Length; i++) {
                var well = new RectangleF(wells[i], 13, 134, 94);
                using (var path = CompanionMaterial.Round(well, 11f)) {
                    CompanionMaterial.Fill(g, path, 0xFF0B0C10);
                    CompanionMaterial.InnerShadow(g, path, 0, 3, 6, 0xF0000000);
                }
                CompanionMaterial.EdgeRing(g, RectangleF.Inflate(well, 1f, 1f), 12f, 90f, 1.1f, CompanionMaterial.P(0f, 0.5f, 1f), shellLip);
            }
            float[] lamps = { 47.5f, 72.5f };
            for (int i = 0; i < lamps.Length; i++) {
                using (var socket = CompanionMaterial.Ellipse(156, lamps[i], 4.8f, 4.8f)) {
                    CompanionMaterial.Fill(g, socket, 0xFF0E121D);
                    CompanionMaterial.Stroke(g, socket, n ? 0x40FFFFFFu : 0xE6FFFFFFu, 0.9f);
                }
                CompanionMaterial.Haze(g, 156, lamps[i], 8, 8, CompanionMaterial.C(n ? 0xB3F18D48u : 0x59F18D48u));
                using (var lamp = CompanionMaterial.Ellipse(156, lamps[i], 2.9f, 2.9f)) CompanionMaterial.Fill(g, lamp, 0xFFFFE2A0);
            }

            using (var bezel = CompanionMaterial.Round(VuBezel, 9f)) CompanionMaterial.Fill(g, bezel, 0xFF09090B);
            CompanionMaterial.EdgeRing(g, RectangleF.Inflate(VuBezel, 1f, 1f), 10f, 90f, 1.1f, CompanionMaterial.P(0f, 0.5f, 1f), shellLip);
            using (var face = CompanionMaterial.Round(VuFace, 6.5f)) {
                var saved = g.Save();
                g.SetClip(face, CombineMode.Intersect);
                CompanionMaterial.FillStops(g, face, 90f, CompanionMaterial.P(0f, 0.55f, 1f), n ? CompanionMaterial.Cs(0xFFC98F45, 0xFFB97934, 0xFF9A5C22) : CompanionMaterial.Cs(0xFFFBFAF6, 0xFFF2F1EC, 0xFFE0DFD8));
                if (!n) {
                    CompanionMaterial.Haze(g, Pivot.X, VuFace.Y + 6, 150, 60, CompanionMaterial.C(0xCCFFFFFF));
                } else if (lit) {
                    CompanionMaterial.Haze(g, Pivot.X, VuFace.Bottom - 4, 150, 92, CompanionMaterial.C(0xFFFFEDBE));
                    CompanionMaterial.Haze(g, Pivot.X, VuFace.Bottom, 74, 58, CompanionMaterial.C(0xB3FFF7DC));
                }
                Color ink = VuInk(look), red = VuRed(n);
                var arc = new RectangleF(Pivot.X - VuRadius, Pivot.Y - VuRadius, VuRadius * 2, VuRadius * 2);
                using (var pen = new Pen(CompanionMaterial.C(n ? 0xFFB52B24u : 0xFFD8412Bu), 3.4f)) g.DrawArc(pen, RectangleF.Inflate(arc, -2f, -2f), -90f - VuSweep, VuSweep * 0.4f);
                using (var pen = new Pen(ink, 1.4f)) g.DrawArc(pen, arc, -90f - VuSweep, VuSweep * 2f);
                for (int i = 0; i <= 20; i++) {
                    bool major = i % 5 == 0;
                    float angle = VuAngle(i * 5);
                    using (var pen = new Pen(ink, major ? 1.5f : 0.8f)) g.DrawLine(pen, Polar(VuRadius, angle), Polar(VuRadius - (major ? 8f : 4.5f), angle));
                }
                for (int i = 0; i <= 4; i++) {
                    PointF at = Polar(VuRadius + 7.5f, VuAngle(i * 25));
                    CompanionPaint.Text(g, (i * 25).ToString(CultureInfo.InvariantCulture), CompanionPaint.DisplayFont, 8f, false, i == 0 ? red : ink, new RectangleF(at.X - 14, at.Y - 6, 28, 12), StringAlignment.Center);
                }
                CompanionPaint.Text(g, "MAX", CompanionPaint.DisplayFont, 8.5f, false, red, new RectangleF(33, 143, 50, 12), StringAlignment.Near);
                CompanionPaint.Text(g, "AVG", CompanionPaint.DisplayFont, 8.5f, false, ink, new RectangleF(229, 143, 50, 12), StringAlignment.Far);
                CompanionMaterial.InnerShadow(g, face, 0, 3, 7, n ? 0xB3301804u : 0x59303338u);
                g.Restore(saved);
            }
        }

        static Color VuInk(PluginAppearance look) { return look.HighContrast ? Color.Black : CompanionMaterial.C(look.Dark ? 0xFF2A2118u : 0xFF1F2328u); }

        // Deep enough to stay legible on the amber night dial.
        static Color VuRed(bool night) { return CompanionMaterial.C(night ? 0xFF5E0E06u : 0xFFB8301Cu); }

        static void PaintSplitFlap(Graphics g, DateTime local, string previousTime, float progress, PluginAppearance look, int? max, int? average, bool charging) {
            bool n = look.Dark;
            string now = TimeText(local);
            string prev = previousTime != null && previousTime.Length == now.Length ? previousTime : now;
            for (int i = 0; i < now.Length; i++) {
                if (i == 2) continue;
                PaintFlap(g, new RectangleF(FlapX[i], 18, 60, 84), prev[i], now[i], prev[i] == now[i] ? 1f : progress);
            }
            for (int i = 0; i < PinX.Length; i++) PaintHingePin(g, PinX[i], 60f, n);

            using (var face = CompanionMaterial.Round(VuFace, 6.5f)) {
                var saved = g.Save();
                try {
                    g.SetClip(face, CombineMode.Intersect);
                    Needle(g, VuAngle(average), CompanionMaterial.C(n ? 0xFF181614u : 0xFF20242Au), 2f);
                    Needle(g, VuAngle(max), CompanionMaterial.C(n ? 0xFFC02618u : 0xFFD8412Bu), 1.6f);
                    CompanionPaint.Text(g, Number(max), CompanionPaint.DisplayFont, 22f, false, VuRed(n), new RectangleF(31, 153, 52, 26), StringAlignment.Near);
                    CompanionPaint.Text(g, Number(average), CompanionPaint.DisplayFont, 22f, false, VuInk(look), new RectangleF(229, 153, 52, 26), StringAlignment.Far);
                    using (var cap = CompanionMaterial.Ellipse(Pivot.X, Pivot.Y - 5f, 18, 18)) {
                        CompanionMaterial.FillStops(g, cap, 60f, CompanionMaterial.P(0f, 0.3f, 0.52f, 0.78f, 1f), n
                            ? CompanionMaterial.Cs(0xFFFFF2BF, 0xFFE3B064, 0xFFBD7930, 0xFF775132, 0xFF5B371B)
                            : CompanionMaterial.Cs(0xFFFFFFFF, 0xFFD5D8DB, 0xFFA2A7AD, 0xFF73787F, 0xFF565B62));
                        CompanionMaterial.Stroke(g, cap, 0x73201408, 0.8f);
                    }
                    using (var ring = CompanionMaterial.Ellipse(Pivot.X, Pivot.Y - 5f, 13.5f, 13.5f)) CompanionMaterial.Stroke(g, ring, 0x59FFFFFF, 0.7f);
                    // The curved cover glass lies over the needles.
                    using (var sweep = CompanionMaterial.Polygon(VuFace.X, VuFace.Y, VuFace.X + 108, VuFace.Y, VuFace.X + 58, VuFace.Bottom, VuFace.X, VuFace.Bottom)) {
                        CompanionMaterial.FillStops(g, sweep, 20f, CompanionMaterial.P(0f, 0.45f, 1f), CompanionMaterial.Cs(0x38FFFFFF, 0x14FFFFFF, 0x00FFFFFF));
                    }
                    using (var cover = new GraphicsPath()) {
                        cover.AddBezier(VuFace.X, VuFace.Y + 13, VuFace.X + 70, VuFace.Y + 4, VuFace.Right - 70, VuFace.Y + 4, VuFace.Right, VuFace.Y + 13);
                        cover.AddLine(VuFace.Right, VuFace.Y, VuFace.X, VuFace.Y);
                        cover.CloseFigure();
                        CompanionMaterial.FillStops(g, cover, 90f, CompanionMaterial.P(0f, 1f), CompanionMaterial.Cs(0x66FFFFFF, 0x0DFFFFFF));
                    }
                } finally {
                    g.Restore(saved);
                }
            }
            CompanionMaterial.Jewel(g, 277, 125, 3.2f, CompanionMaterial.C(charging ? 0xFF54E28Cu : 0xFFFF5C30u), max.HasValue);
        }

        static string Number(int? value) { return value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : "--"; }

        static void PaintFlap(Graphics g, RectangleF r, char from, char to, float progress) {
            PaintFlapHalf(g, r, to, true, 1f);
            if (progress >= 1f) {
                PaintFlapHalf(g, r, to, false, 1f);
            } else {
                PaintFlapHalf(g, r, from, false, 1f);
                bool falling = progress < 0.5f;
                float reach = falling ? 1f - 2f * Math.Max(0f, progress) : 2f * progress - 1f;
                PaintFlapShadow(g, r, falling, reach);
                PaintFlapHalf(g, r, falling ? from : to, falling, reach);
                PaintFlapGlint(g, r, falling, reach);
            }
            float mid = r.Y + r.Height / 2f;
            using (var seam = new SolidBrush(CompanionMaterial.C(0xFF070810))) g.FillRectangle(seam, r.X, mid - 0.9f, r.Width, 1.8f);
            using (var light = new SolidBrush(CompanionMaterial.C(0x2EFFFFFF))) g.FillRectangle(light, r.X, mid + 0.9f, r.Width, 0.8f);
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
                using (var plate = CompanionMaterial.Round(r, 7f)) g.SetClip(plate, CombineMode.Intersect);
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

        static void PaintFlapGlint(Graphics g, RectangleF r, bool top, float reach) {
            if (reach < 0.03f || reach > 0.97f) return;
            float y = FlapEdgeY(r, top, reach);
            using (var brush = CompanionMaterial.Lin(new RectangleF(r.X, y - 1f, r.Width, 2f), 0f, CompanionMaterial.P(0f, 0.5f, 1f), CompanionMaterial.Cs(0x33FFF0D4, 0xE6FFF0D4, 0x33FFF0D4)))
            using (var pen = new Pen(brush, 1.3f)) g.DrawLine(pen, r.X + 3, y, r.Right - 3, y);
        }

        static void PaintFlapHalf(Graphics g, RectangleF r, char digit, bool top, float scaleY) {
            if (scaleY < 0.03f) return;
            float mid = r.Y + r.Height / 2f;
            var saved = g.Save();
            try {
                g.TranslateTransform(0, mid);
                g.ScaleTransform(1f, scaleY);
                g.TranslateTransform(0, -mid);
                g.SetClip(top ? new RectangleF(r.X - 1, r.Y - 1, r.Width + 2, r.Height / 2f + 1.2f) : new RectangleF(r.X - 1, mid, r.Width + 2, r.Height / 2f + 1), CombineMode.Intersect);
                using (var card = CompanionMaterial.Round(r, 7f)) {
                    CompanionMaterial.FillStops(g, card, 90f, CompanionMaterial.P(0f, 0.48f, 0.50f, 0.51f, 0.89f, 1f), CompanionMaterial.Cs(0xFF494D5B, 0xFF252937, 0xFF232533, 0xFF161925, 0xFF242733, 0xFF303340));
                    CompanionMaterial.EdgeRing(g, r, 7f, 90f, 0.9f, CompanionMaterial.P(0f, 0.5f, 1f), CompanionMaterial.Cs(0x4DFFFFFF, 0x14FFFFFF, 0x2BFFFFFF));
                    CompanionPaint.Text(g, digit.ToString(), "Segoe UI", 66, true, CompanionMaterial.C(top ? 0xFFFFFCF2u : 0xFFEEE9DDu), new RectangleF(r.X - 10, r.Y - 5, r.Width + 20, r.Height + 8), StringAlignment.Center);
                    // A tipping card turns away from the light above, or towards it below.
                    if (scaleY < 1f) CompanionMaterial.Fill(g, card, top ? Color.FromArgb((int)(161 * (1f - scaleY)), 9, 12, 23) : Color.FromArgb((int)(79 * (1f - scaleY)), 255, 253, 246));
                }
            } finally {
                g.Restore(saved);
            }
        }

        static void PaintHingePin(Graphics g, float x, float y, bool night) {
            using (var pocket = CompanionMaterial.Round(new RectangleF(x - 3f, y - 8f, 6f, 16f), 2.2f)) {
                CompanionMaterial.Fill(g, pocket, 0xFF0C0D11);
                CompanionMaterial.Stroke(g, pocket, 0x2BFFFFFF, 0.7f);
            }
            using (var pin = CompanionMaterial.Round(new RectangleF(x - 2.1f, y - 6.8f, 4.2f, 13.6f), 1.3f)) {
                CompanionMaterial.FillStops(g, pin, 90f, CompanionMaterial.P(0f, 0.18f, 0.46f, 0.72f, 1f), night
                    ? CompanionMaterial.Cs(0xFF5B371B, 0xFFE3B064, 0xFFFFF2BF, 0xFFBD7930, 0xFF775132)
                    : CompanionMaterial.Cs(0xFF151922, 0xFFA7B0C0, 0xFFFFFFFF, 0xFF647388, 0xFF212731));
            }
            using (var slot = new SolidBrush(CompanionMaterial.C(night ? 0xFF2E251Eu : 0xFF11151Cu))) g.FillRectangle(slot, x - 2.1f, y - 0.7f, 4.2f, 1.4f);
        }

        static PointF Polar(float radius, float degreesFromVertical) {
            double rad = degreesFromVertical * Math.PI / 180.0;
            return new PointF(Pivot.X + (float)(Math.Sin(rad) * radius), Pivot.Y - (float)(Math.Cos(rad) * radius));
        }

        static void Needle(Graphics g, float angle, Color color, float width) {
            PointF root = Polar(6f, angle), tip = Polar(VuRadius + 1f, angle);
            using (var shadow = new Pen(Color.FromArgb(56, 30, 22, 12), width + 0.8f)) g.DrawLine(shadow, root.X + 1.6f, root.Y + 2.2f, tip.X + 1.6f, tip.Y + 2.2f);
            using (var blade = new SolidBrush(color)) g.FillPolygon(blade, new[] { Polar(6f, angle - 14f), Polar(VuRadius + 1f, angle - 0.28f * width), Polar(VuRadius + 1f, angle + 0.28f * width), Polar(6f, angle + 14f) });
        }
    }

    // Pre-composited pedestal art. Rebuilt only when its key changes, so repaints are a single blit.
    internal sealed class PedestalCache : IDisposable {
        readonly ChassisCache cache = new ChassisCache();
        internal int BuildCount { get { return cache.BuildCount; } }

        internal Bitmap Get(Size logicalSize, float scale, int variantRank, string kind, Bitmap device, string deviceSignature, int rimLevel) {
            return Get(logicalSize, scale, variantRank, kind, device, deviceSignature, rimLevel, PluginAppearance.Night);
        }

        internal Bitmap Get(Size logicalSize, float scale, int variantRank, string kind, Bitmap device, string deviceSignature, int rimLevel, PluginAppearance look) {
            return Get(logicalSize, scale, variantRank, kind, device, deviceSignature, rimLevel, look, null, 0);
        }

        internal Bitmap Get(Size logicalSize, float scale, int variantRank, string kind, Bitmap device, string deviceSignature, int rimLevel, PluginAppearance look, ShellSpec shell, int tierRank) {
            string extra = PedestalRenderer.NormalizeKind(kind) + "|" + (deviceSignature ?? "") + "|" + (variantRank >= 3 ? rimLevel : 0)
                + "|" + (shell == null ? "" : shell.Stem + "|" + tierRank.ToString(CultureInfo.InvariantCulture));
            return cache.Get(ChassisCache.Key("pedestal", logicalSize, scale, variantRank, look, extra), logicalSize, scale, delegate(Graphics g, SizeF size) {
                PedestalRenderer.PaintComposite(g, size, variantRank, kind, device, rimLevel, look, shell, tierRank);
            });
        }

        internal void Clear() { cache.Clear(); }
        public void Dispose() { cache.Dispose(); }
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
        internal static string SampleTag { get { return PluginText.T("示例外观"); } }
        internal static readonly Size LogicalSize = new Size(236, 256);

        // Unified architectural vitrine layout: casing ends at Y=230, leaving clear room for the trial watermark at Y=235..252.
        static readonly RectangleF BodyRect = new RectangleF(6f, 4f, 224f, 226f);
        static readonly RectangleF ChamberRect = new RectangleF(16f, 14f, 204f, 150f);
        static readonly RectangleF PocketRect = new RectangleF(14f, 171.5f, 208f, 50f);
        static readonly RectangleF TrackRect = new RectangleF(24f, 206f, 188f, 6f);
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

        internal static void Paint(Graphics g, Bitmap composite, ApiDeviceSnapshot dev, int variantRank = 0) { Paint(g, composite, dev, variantRank, PluginAppearance.Night); }

        // Everything that follows the battery sits in the nameplate pocket, over the cached vitrine.
        internal static void Paint(Graphics g, Bitmap composite, ApiDeviceSnapshot dev, int variantRank, PluginAppearance look) {
            Paint(g, composite, dev, variantRank, look, null);
        }

        // With a v2.3 P5 card frame the same nameplate is laid into the frame's lower window (always dark glass).
        internal static void Paint(Graphics g, Bitmap composite, ApiDeviceSnapshot dev, int variantRank, PluginAppearance look, ShellSpec shell) {
            ChassisCache.Blit(g, composite);
            if (shell == null) {
                PaintPlate(g, dev, variantRank, look);
                return;
            }
            RectangleF lower = shell.Cavity(ShellCatalog.PedestalLower, ShellRect(shell));
            var glass = new PluginAppearance(true, look.HighContrast, look.ThemeKey);
            ShellCatalog.PaintMapped(g, PocketRect, lower, false, delegate(Graphics mg) { PaintPlate(mg, dev, variantRank, glass); });
        }

        internal static RectangleF ShellRect(ShellSpec shell) {
            return shell.FitInto(BodyRect);
        }

        static void PaintPlate(Graphics g, ApiDeviceSnapshot dev, int variantRank, PluginAppearance look) {
            CompanionPaint.Prepare(g);
            bool founder = variantRank >= 3;
            CompanionPaint.StatusJewel(g, 28f, 189f, 2.8f, dev);
            Color ink = CompanionPaint.Ink(look);
            Color gold = look.HighContrast ? ink : CompanionMaterial.C(look.Dark ? 0xFFF5D694u : 0xFF7A5318u);
            float nameX = 35f;
            CompanionPaint.Text(g, CompanionPaint.DeviceName(dev), CompanionPaint.TextFont, 11.5f, true, ink, new RectangleF(nameX, 179f, 160f - nameX, 20f), StringAlignment.Near);
            Color percentInk = CompanionPaint.PercentInk(dev, look);
            CompanionPaint.Text(g, CompanionPaint.PercentText(dev), CompanionPaint.DisplayFont, 14.5f, false, founder && percentInk == ink ? gold : percentInk, new RectangleF(156f, 178f, 58f, 22f), StringAlignment.Far);
            CompanionPaint.BatteryTube(g, TrackRect, dev, founder);
        }

        internal static void PaintComposite(Graphics g, SizeF size, int variantRank, string kind, Bitmap device, int rimLevel) {
            PaintComposite(g, size, variantRank, kind, device, rimLevel, PluginAppearance.Night);
        }

        internal static void PaintComposite(Graphics g, SizeF size, int variantRank, string kind, Bitmap device, int rimLevel, PluginAppearance look) {
            PaintComposite(g, size, variantRank, kind, device, rimLevel, look, null, 0);
        }

        internal static void PaintComposite(Graphics g, SizeF size, int variantRank, string kind, Bitmap device, int rimLevel, PluginAppearance look, ShellSpec shell, int tierRank) {
            CompanionPaint.Prepare(g);
            float cx = size.Width / 2f;
            int rim = Math.Max(0, Math.Min(10, rimLevel));
            bool night = look.Dark;
            RectangleF frame = shell == null ? RectangleF.Empty : ShellRect(shell);
            bool framed = shell != null && ShellCatalog.Draw(g, shell, frame, look);

            if (!framed) PaintCasing(g, variantRank, look);

            var foot = device == null ? new DeviceFootprint() : DeviceFootprint.Measure(device);
            bool sample = foot.Bounds.IsEmpty;
            Bitmap shown = device;
            if (sample) {
                shown = DefaultStudio.Get(NormalizeKind(kind));
                if (shown != null) foot = DeviceFootprint.Measure(shown);
            }
            bool seated = shown != null && !foot.Bounds.IsEmpty;

            if (framed) {
                // The vitrine interior is scaled to cover the frame's upper window and clipped to it.
                RectangleF upper = shell.Cavity(ShellCatalog.PedestalUpper, frame);
                using (var window = CompanionMaterial.Round(upper, Math.Min(6f, upper.Width * 0.04f))) {
                    var saved = g.Save();
                    try {
                        g.SetClip(window, CombineMode.Intersect);
                        ShellCatalog.PaintMapped(g, ChamberRect, upper, true, delegate(Graphics mg) {
                            PaintChamberWindow(mg, cx, variantRank, rim, night, shown, foot, seated, false, false);
                        });
                    } finally {
                        g.Restore(saved);
                    }
                }
                // The stock tag is placed against the real window, so the cover crop never cuts it.
                if (sample && seated) PaintSampleTag(g, variantRank, night, upper);
                RectangleF lower = shell.Cavity(ShellCatalog.PedestalLower, frame);
                ShellCatalog.PaintMapped(g, PocketRect, lower, false, delegate(Graphics mg) { CompanionPaint.MilledTrack(mg, TrackRect, true); });
                ShellCatalog.DrawBadge(g, tierRank, frame, 7f, true);
                return;
            }

            PaintChamberWindow(g, cx, variantRank, rim, night, shown, foot, seated, sample, true);
            PaintChamberBezel(g, variantRank, rim, night);
            PaintNameplate(g, variantRank, look);
        }

        static void PaintChamberWindow(Graphics g, float cx, int variantRank, int rim, bool night, Bitmap shown, DeviceFootprint foot, bool seated, bool sample, bool stroke) {
            using (var chamber = CompanionMaterial.Round(ChamberRect, ChamberRadius)) {
                var saved = g.Save();
                try {
                    g.SetClip(chamber, CombineMode.Intersect);
                    PaintChamber(g, cx, variantRank, rim, night);
                    if (seated) {
                        RectangleF seat = SeatRect(foot, cx, variantRank);
                        if (variantRank >= 1) PaintShelfReflection(g, shown, foot, seat, variantRank >= 3 ? 0.22f : 0.14f);
                        PaintContactShadow(g, seat, foot, night);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        using (var edges = new ImageAttributes()) {
                            edges.SetWrapMode(WrapMode.TileFlipXY);
                            g.DrawImage(shown, new[] { new PointF(seat.X, seat.Y), new PointF(seat.Right, seat.Y), new PointF(seat.X, seat.Bottom) }, foot.Bounds, GraphicsUnit.Pixel, edges);
                        }
                    }
                    PaintFrontGlass(g, night);
                    CompanionMaterial.InnerShadow(g, chamber, 0, 3, 8, night ? 0xD9000000u : 0x73202830u);
                    if (sample && seated) PaintSampleTag(g, variantRank, night, ChamberRect);
                } finally {
                    g.Restore(saved);
                }
                if (stroke) CompanionMaterial.Stroke(g, chamber, night ? 0xCC000000u : 0x73303840u, 0.9f);
            }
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

        static Color[] ByTier(int variantRank, Color[] free, Color[] supporter, Color[] founder) {
            return variantRank <= 0 ? free : variantRank >= 3 ? founder : supporter;
        }

        static void PaintCasing(Graphics g, int variantRank, PluginAppearance look) {
            bool n = look.Dark;
            bool founder = variantRank >= 3;
            using (var body = CompanionMaterial.Round(BodyRect, BodyRadius)) {
                CompanionMaterial.DropShadow(g, body, 0, 3.5f, 6, n ? 0x99000000u : 0x47221E18u);
                CompanionMaterial.FillStops(g, body, 58f, CompanionMaterial.P(0f, 0.55f, 1f), n
                    ? ByTier(variantRank, CompanionPaint.CeramicStops(true), CompanionMaterial.Cs(0xFF24304A, 0xFF161E30, 0xFF0C101A), CompanionMaterial.Cs(0xFF2C2620, 0xFF1A1612, 0xFF0E0C0A))
                    : ByTier(variantRank, CompanionPaint.CeramicStops(false), CompanionMaterial.Cs(0xFFFBFCFD, 0xFFE3E7EC, 0xFFC6CCD4), CompanionMaterial.Cs(0xFFFFFCF4, 0xFFF0E8D8, 0xFFD8CBB2)));
                CompanionMaterial.Grain(g, body, 1.1f);
                CompanionMaterial.EdgeRing(g, BodyRect, BodyRadius, 34f, founder ? 1.6f : 1.3f, CompanionMaterial.P(0f, 0.21f, 0.43f, 0.82f, 1f), n
                    ? ByTier(variantRank,
                        CompanionMaterial.Cs(0x66FFFFFF, 0x26FFFFFF, 0x12FFFFFF, 0x26FFFFFF, 0x59FFFFFF),
                        CompanionMaterial.Cs(0xCC72DAFF, 0x5992ACE2, 0x26FFFFFF, 0x59A894F2, 0xB3A894F2),
                        CompanionMaterial.Cs(0xF2FCE8A8, 0xB3D6A656, 0x66926C34, 0x99D6A656, 0xEBF6D88E))
                    : ByTier(variantRank,
                        CompanionMaterial.Cs(0xFFFFFFFF, 0xCCFFFFFF, 0x80FFFFFF, 0x66FFFFFF, 0xE6FFFFFF),
                        CompanionMaterial.Cs(0xFFFFFFFF, 0xCCFFFFFF, 0x808FB8D8, 0x66FFFFFF, 0xCC8FA6DC),
                        CompanionMaterial.Cs(0xFFFFF6DC, 0xCCE0BC78, 0x80C99A55, 0xB3E0BC78, 0xF2B98A48)));
                CompanionMaterial.Stroke(g, body, n ? 0xD9060709u : 0x38303338u, 0.8f);
                if (look.HighContrast) CompanionMaterial.ContrastOutline(g, body, n);
            }
        }

        // The day walls are mid-tone on purpose: white studio products vanish on a pale wall and black ones on a dark one.
        static void PaintChamber(Graphics g, float cx, int variantRank, int rimLevel, bool n) {
            bool free = variantRank <= 0;
            bool founder = variantRank >= 3;
            using (var wall = new GraphicsPath()) {
                wall.AddRectangle(new RectangleF(ChamberRect.X, ChamberRect.Y, ChamberRect.Width, HorizonY - ChamberRect.Y + 1f));
                CompanionMaterial.FillStops(g, wall, 90f, CompanionMaterial.P(0f, 0.6f, 1f), n
                    ? ByTier(variantRank, CompanionMaterial.Cs(0xFF32343A, 0xFF282A2F, 0xFF1E2024), CompanionMaterial.Cs(0xFF131B2A, 0xFF0F1624, 0xFF0A0F19), CompanionMaterial.Cs(0xFF1A1612, 0xFF14110E, 0xFF0C0B0A))
                    : ByTier(variantRank, CompanionMaterial.Cs(0xFF9AA0A8, 0xFFAEB4BB, 0xFFC0C5CB), CompanionMaterial.Cs(0xFF8796A8, 0xFF9DABBB, 0xFFB4C0CD), CompanionMaterial.Cs(0xFFA3967F, 0xFFB6A98F, 0xFFC9BDA4)));
            }
            // Studio back light behind the product; only the founder light answers to the volume.
            Color back = n ? free ? CompanionMaterial.C(0xA0727680) : founder ? Color.FromArgb(120 + rimLevel * 9, 212, 166, 86) : CompanionMaterial.C(0xA84C96CE)
                : founder ? Color.FromArgb(104 + rimLevel * 11, 255, 246, 222) : CompanionMaterial.C(0x8CFFFFFF);
            CompanionMaterial.Haze(g, cx, 72f, 100f, 68f, back);
            if (founder) {
                float wallMid = (ChamberRect.Y + HorizonY) / 2f, wash = (HorizonY - ChamberRect.Y - 12f) * 0.52f;
                Color strip = n ? Color.FromArgb(Math.Min(190, 38 + rimLevel * 14), 248, 210, 126) : Color.FromArgb(Math.Min(210, 48 + rimLevel * 16), 255, 238, 196);
                CompanionPaint.GlowEllipse(g, new RectangleF(ChamberRect.X - 24f, wallMid - wash, 48f, wash * 2f), strip);
                CompanionPaint.GlowEllipse(g, new RectangleF(ChamberRect.Right - 24f, wallMid - wash, 48f, wash * 2f), strip);
                Color peak = Color.FromArgb(Math.Min(235, 86 + rimLevel * 15), 255, 234, 174), edge = Color.FromArgb(0, peak);
                using (var brush = CompanionMaterial.Lin(new RectangleF(ChamberRect.X, ChamberRect.Y + 12f, 4f, HorizonY - ChamberRect.Y - 16f), 90f, CompanionMaterial.P(0f, 0.5f, 1f), new[] { edge, peak, edge }))
                using (var rail = new Pen(brush, 1.3f)) {
                    g.DrawLine(rail, ChamberRect.X + 1.5f, ChamberRect.Y + 14f, ChamberRect.X + 1.5f, HorizonY - 4f);
                    g.DrawLine(rail, ChamberRect.Right - 1.5f, ChamberRect.Y + 14f, ChamberRect.Right - 1.5f, HorizonY - 4f);
                }
            }
            // Polished shelf; its bright front stop doubles as the horizon line.
            using (var shelf = new GraphicsPath()) {
                shelf.AddRectangle(new RectangleF(ChamberRect.X, HorizonY, ChamberRect.Width, ChamberRect.Bottom - HorizonY));
                CompanionMaterial.FillStops(g, shelf, 90f, CompanionMaterial.P(0f, 0.07f, 1f), n
                    ? ByTier(variantRank, CompanionMaterial.Cs(0xFF8E9096, 0xFF3A3C42, 0xFF222428), CompanionMaterial.Cs(0xFF7CE0FF, 0xFF182234, 0xFF0A0E16), CompanionMaterial.Cs(0xFFFCDE94, 0xFF1C1813, 0xFF0B0A09))
                    : ByTier(variantRank, CompanionMaterial.Cs(0xFFFFFFFF, 0xFFD3D7DC, 0xFFA4AAB2), CompanionMaterial.Cs(0xFFFFFFFF, 0xFFD3D7DC, 0xFFA4AAB2), CompanionMaterial.Cs(0xFFFFFFFF, 0xFFE9DEC9, 0xFFBFB093)));
            }
            if (founder) CompanionPaint.GlowEllipse(g, new RectangleF(cx - 84f, HorizonY - 6f, 168f, 20f), Color.FromArgb(38 + rimLevel * 5, 252, 222, 148));
        }

        // A wedge of reflected light that stops short of the centre, one streak on the right, and a glint in the corner.
        static void PaintFrontGlass(Graphics g, bool n) {
            using (var wedge = CompanionMaterial.Polygon(16, 14, 94, 14, 46, 164, 16, 164)) {
                CompanionMaterial.FillStops(g, wedge, 18f, CompanionMaterial.P(0f, 0.5f, 0.97f, 1f), n ? CompanionMaterial.Cs(0x26FFFFFF, 0x0FFFFFFF, 0x05FFFFFF, 0x00FFFFFF) : CompanionMaterial.Cs(0x73FFFFFF, 0x2EFFFFFF, 0x12FFFFFF, 0x00FFFFFF));
            }
            using (var streak = CompanionMaterial.Polygon(206, 14, 212, 14, 188, 164, 182, 164)) CompanionMaterial.Fill(g, streak, n ? 0x0DFFFFFFu : 0x2EFFFFFFu);
            using (var pen = new Pen(CompanionMaterial.C(n ? 0x8CFFFFFFu : 0xF2FFFFFFu), 1.1f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(pen, ChamberRect.X + 1.4f, ChamberRect.Y + 1.4f, 21f, 21f, 196f, 58f);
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

        static void PaintContactShadow(Graphics g, RectangleF seat, DeviceFootprint foot, bool night) {
            CompanionPaint.GlowEllipse(g, new RectangleF(seat.X - 6f, seat.Bottom - 11f, seat.Width + 12f, 18f), Color.FromArgb(night ? 148 : 92, 0, 0, 0));
            float k = seat.Width / Math.Max(1, foot.Bounds.Width);
            float left = seat.X + (foot.ContactLeft - foot.Bounds.X) * k;
            float width = Math.Max(18f, (foot.ContactRight - foot.ContactLeft) * k);
            CompanionPaint.GlowEllipse(g, new RectangleF(left - 6f, seat.Bottom - 5f, width + 12f, 9f), Color.FromArgb(night ? 225 : 180, 0, 0, 0));
        }

        // Discreet stock micro-tag tucked in the clear top-right margin above any device silhouette.
        static void PaintSampleTag(Graphics g, int variantRank, bool night, RectangleF chamber) {
            var tag = new RectangleF(chamber.Right - 55f, chamber.Y + 6f, 48f, 15f);
            bool founder = variantRank >= 3;
            CompanionPaint.FillRound(g, tag, 7.5f, CompanionMaterial.C(night ? 0x99101218u : 0xD9FFFFFFu));
            CompanionPaint.StrokeRound(g, tag, 7.5f, CompanionMaterial.C(night ? (founder ? 0x60F5D694u : 0x40FFFFFFu) : (founder ? 0x99B98A48u : 0x59303840u)), 0.8f);
            CompanionPaint.Text(g, SampleTag, CompanionPaint.TextFont, 8.5f, false, CompanionMaterial.C(night ? 0xE6F0F2F8u : 0xFF33383Fu), tag, StringAlignment.Center);
        }

        static void PaintChamberBezel(Graphics g, int variantRank, int rimLevel, bool n) {
            Color[] ring = !n ? CompanionMaterial.Cs(0x47303840, 0x33FFFFFF, 0xFFFFFFFF)
                : variantRank >= 3 ? new[] { CompanionMaterial.C(0x80000000), Color.FromArgb(40 + rimLevel * 8, 240, 200, 118), Color.FromArgb(150 + rimLevel * 10, 240, 200, 118) }
                : CompanionMaterial.Cs(0x80000000, 0x1FFFFFFF, 0x66FFFFFF);
            CompanionMaterial.EdgeRing(g, RectangleF.Inflate(ChamberRect, 1.1f, 1.1f), ChamberRadius + 1.1f, 90f, 1.1f, CompanionMaterial.P(0f, 0.5f, 1f), ring);
        }

        // Recessed pocket that carries the status jewel, name, percentage and battery channel.
        static void PaintNameplate(Graphics g, int variantRank, PluginAppearance look) {
            bool n = look.Dark;
            uint fill = n ? (variantRank <= 0 ? 0xFF1A1B1Eu : variantRank >= 3 ? 0xFF0C0A08u : 0xFF0B101Au) : (variantRank <= 0 ? 0xFFE9E5DBu : variantRank >= 3 ? 0xFFE4DAC5u : 0xFFD6DBE1u);
            if (look.HighContrast) fill = n ? 0xFF000000u : 0xFFFFFFFFu;
            using (var pocket = CompanionMaterial.Round(PocketRect, 9f)) {
                CompanionMaterial.Fill(g, pocket, fill);
                if (!look.HighContrast) CompanionMaterial.InnerShadow(g, pocket, 0, 1.5f, 4, n ? 0xCC000000u : 0x4D302C24u);
            }
            CompanionMaterial.EdgeRing(g, RectangleF.Inflate(PocketRect, 0.9f, 0.9f), 9.9f, 90f, 0.9f, CompanionMaterial.P(0f, 0.5f, 1f), n ? CompanionMaterial.Cs(0x59000000, 0x14FFFFFF, 0x40FFFFFF) : CompanionMaterial.Cs(0x292A2620, 0x33FFFFFF, 0xFFFFFFFF));
            CompanionPaint.MilledTrack(g, TrackRect, n);
        }
    }

    internal enum ConsoleRegion { None, OutputMute, MicMute, Fader, OutputSwitch }

    // Console geometry for one frame: the vector intercom (0) / broadcast desk (2), or the v2.3 P6 five-cavity
    // shell (always the broadcast family). Painting and hit-testing both read it, so they can never disagree.
    internal sealed class ConsoleLayout {
        internal readonly int VariantRank;
        internal readonly ShellSpec Shell;
        internal readonly RectangleF ShellRect;

        ConsoleLayout(int variantRank, ShellSpec shell) {
            Shell = shell;
            VariantRank = shell != null || variantRank >= 2 ? 2 : 0;
            if (shell != null) ShellRect = new RectangleF(5f, 4f, 294f, Math.Min(118f, 294f / shell.Aspect));
        }

        internal static ConsoleLayout For(int variantRank, ShellSpec shell) { return new ConsoleLayout(variantRank, shell); }

        internal bool Wide { get { return VariantRank >= 2; } }

        internal RectangleF Bounds(ConsoleRegion region) {
            if (Shell == null) return ConsoleRenderer.VectorBounds(region, VariantRank);
            switch (region) {
                case ConsoleRegion.MicMute: return Shell.Cavity(ShellCatalog.ConsoleCircle, ShellRect);
                case ConsoleRegion.OutputMute: return Shell.Cavity(ShellCatalog.ConsoleSpeaker, ShellRect);
                case ConsoleRegion.OutputSwitch: return Shell.Cavity(ShellCatalog.ConsoleSwitch, ShellRect);
                case ConsoleRegion.Fader: {
                    RectangleF slot = Shell.Cavity(ShellCatalog.ConsoleSlot, ShellRect);
                    return new RectangleF(slot.X, slot.Y + slot.Height / 2f - 16f, slot.Width, 32f);
                }
                default: return RectangleF.Empty;
            }
        }
    }

    // Shared geometry so painting and hit-testing can never disagree.
    internal static class ConsoleRenderer {
        internal const int DetentStep = 1;
        internal const string OutputToggleCapability = "output_toggle";

        internal static Size Measure(int variantRank) {
            return variantRank >= 2 ? new Size(304, 142) : new Size(232, 72);
        }

        internal static RectangleF Bounds(ConsoleRegion region, int variantRank) {
            return VectorBounds(region, variantRank);
        }

        internal static RectangleF VectorBounds(ConsoleRegion region, int variantRank) {
            if (variantRank >= 2) {
                if (region == ConsoleRegion.MicMute) return new RectangleF(20, 20, 84, 84);
                if (region == ConsoleRegion.OutputMute) return new RectangleF(250, 20, 34, 34);
                if (region == ConsoleRegion.Fader) return new RectangleF(122, 64, 162, 40);
                if (region == ConsoleRegion.OutputSwitch) return new RectangleF(196, 17, 50, 20);
            } else {
                if (region == ConsoleRegion.OutputMute) return new RectangleF(12, 11, 70, 44);
                if (region == ConsoleRegion.MicMute) return new RectangleF(90, 11, 70, 44);
            }
            return RectangleF.Empty;
        }

        internal static ConsoleRegion HitTest(PointF p, int variantRank) {
            return HitTest(p, ConsoleLayout.For(variantRank, null), false);
        }

        internal static ConsoleRegion HitTest(PointF p, ConsoleLayout layout, bool outputSwitch) {
            ConsoleRegion[] regions = { ConsoleRegion.MicMute, ConsoleRegion.OutputMute, ConsoleRegion.OutputSwitch, ConsoleRegion.Fader };
            for (int i = 0; i < regions.Length; i++) {
                if (regions[i] == ConsoleRegion.OutputSwitch && !outputSwitch) continue;
                RectangleF r = layout.Bounds(regions[i]);
                if (!r.IsEmpty && r.Contains(p)) return regions[i];
            }
            return ConsoleRegion.None;
        }

        // P6 Mode 2: offered while the host has both a speaker and a headset and speaks the output-switch contract.
        internal static bool OutputSwitchOffered(ApiSnapshot snapshot) {
            if (snapshot == null || snapshot.Audio == null) return false;
            if (!snapshot.Audio.SpeakerAvailable || !snapshot.Audio.HeadsetAvailable) return false;
            return snapshot.ContractVersion >= 6 || (snapshot.Capabilities != null && Array.IndexOf(snapshot.Capabilities, OutputToggleCapability) >= 0);
        }

        // Clickable unless a switch is already in flight or the user has revoked audio control.
        internal static bool OutputSwitchEnabled(ApiSnapshot snapshot) {
            return OutputSwitchOffered(snapshot) && !snapshot.Audio.SwitchPending && snapshot.AudioControlAuthorized != false;
        }

        internal static bool IsHeadsetActive(ApiAudioState audio) {
            return audio != null && String.Equals(audio.ActiveOutput, "headset", StringComparison.OrdinalIgnoreCase);
        }

        internal static string ActiveOutputLabel(ApiAudioState audio) {
            if (audio == null) return PluginText.T("输出");
            if (audio.SwitchPending) return PluginText.T("切换中");
            if (IsHeadsetActive(audio)) return PluginText.T("耳机");
            return String.Equals(audio.ActiveOutput, "speaker", StringComparison.OrdinalIgnoreCase) ? PluginText.T("扬声器") : PluginText.T("输出");
        }

        // The battery of the online headset, when the main app reports one.
        internal static int? HeadsetBattery(ApiSnapshot snapshot) {
            if (snapshot == null || snapshot.Devices == null) return null;
            for (int i = 0; i < snapshot.Devices.Count; i++) {
                var dev = snapshot.Devices[i];
                if (dev == null || !dev.Online || !dev.Percent.HasValue) continue;
                if (!String.Equals(dev.Kind, "headset", StringComparison.OrdinalIgnoreCase)) continue;
                if (String.Equals(dev.Capability, "none", StringComparison.OrdinalIgnoreCase)) continue;
                return Math.Max(0, Math.Min(100, dev.Percent.Value));
            }
            return null;
        }

        internal static string OutputSwitchCaption(ApiSnapshot snapshot) {
            ApiAudioState audio = snapshot == null ? null : snapshot.Audio;
            string label = ActiveOutputLabel(audio);
            int? battery = audio != null && !audio.SwitchPending && IsHeadsetActive(audio) ? HeadsetBattery(snapshot) : null;
            return battery.HasValue ? label + " " + battery.Value.ToString(CultureInfo.InvariantCulture) + "%" : label;
        }

        internal static bool TryVolumeAt(float x, int variantRank, out int volume) {
            return TryVolumeAt(x, ConsoleLayout.For(variantRank, null), out volume);
        }

        internal static bool TryVolumeAt(float x, ConsoleLayout layout, out int volume) {
            volume = 0;
            RectangleF r = layout.Bounds(ConsoleRegion.Fader);
            if (r.IsEmpty || r.Width <= 20f) return false;
            float t = SkinAnimationMath.Clamp01((x - r.X - 10f) / (r.Width - 20f));
            volume = Math.Max(0, Math.Min(100, (int)Math.Round(t * 100f / DetentStep) * DetentStep));
            return true;
        }

        // Saddle centre for a volume: the inverse of TryVolumeAt.
        internal static float FaderX(RectangleF fader, int volume) {
            return fader.X + 10f + (fader.Width - 20f) * Math.Max(0, Math.Min(100, volume)) / 100f;
        }

        internal static int VolumeAt(float x, int variantRank) {
            int volume;
            return TryVolumeAt(x, variantRank, out volume) ? volume : 0;
        }

        const int WheelDelta = 120;
        internal static int StepVolumeByWheel(int currentVolume, int wheelDelta) {
            int remainder = 0;
            return StepVolumeByWheel(currentVolume, wheelDelta, ref remainder);
        }

        internal static int StepVolumeByWheel(int currentVolume, int wheelDelta, ref int remainder) {
            long total = (long)remainder + wheelDelta;
            remainder = (int)(total % WheelDelta);
            long steps = total / WheelDelta;
            int clamped = Math.Max(0, Math.Min(100, currentVolume));
            return (int)Math.Max(0L, Math.Min(100L, clamped + steps * DetentStep));
        }

        internal static void Paint(Graphics g, SizeF size, CompanionViewState state, int variantRank, int? previewVolume, ConsoleRegion pressed, bool audioDenied = false) {
            Paint(g, size, state, variantRank, previewVolume, pressed, audioDenied, PluginAppearance.Night, null);
        }

        internal static void Paint(Graphics g, SizeF size, CompanionViewState state, int variantRank, int? previewVolume, ConsoleRegion pressed, bool audioDenied, PluginAppearance look, ChassisCache cache = null) {
            Paint(g, size, state, ConsoleLayout.For(variantRank, null), previewVolume, pressed, audioDenied, false, false, look, cache);
        }

        internal static void Paint(Graphics g, SizeF size, CompanionViewState state, ConsoleLayout layout, int? previewVolume, ConsoleRegion pressed, bool audioDenied, bool switchOffered, bool switchEnabled, PluginAppearance look, ChassisCache cache) {
            CompanionPaint.Prepare(g);
            if (layout.Shell != null) {
                ShellSpec shell = layout.Shell;
                RectangleF dest = layout.ShellRect;
                ChassisCache.Draw(g, size, cache, "console-shell", 2, look, shell.Stem, delegate(Graphics cg, SizeF cs) {
                    if (!ShellCatalog.Draw(cg, shell, dest, look)) PaintBroadcastChassis(cg, look);
                });
                PaintShellDesk(g, layout, state, previewVolume, pressed, switchOffered, switchEnabled, look);
            } else if (layout.Wide) {
                ChassisCache.Draw(g, size, cache, "console", 2, look, null, delegate(Graphics cg, SizeF cs) { PaintBroadcastChassis(cg, look); });
                PaintBroadcast(g, state.Audio, previewVolume, pressed, look, switchOffered);
                if (switchOffered) PaintOutputSwitch(g, VectorBounds(ConsoleRegion.OutputSwitch, 2), state.Snapshot, switchEnabled, pressed == ConsoleRegion.OutputSwitch, look, false);
            } else {
                ChassisCache.Draw(g, size, cache, "console", 0, look, null, delegate(Graphics cg, SizeF cs) { PaintIntercomChassis(cg, look); });
                PaintIntercom(g, state.Audio, pressed, look);
            }
            if (!audioDenied) return;
            RectangleF strip = DeniedStripRect(layout.VariantRank);
            CompanionPaint.FillRound(g, strip, strip.Height / 2f, CompanionMaterial.C(look.Dark ? 0xFF42341Eu : 0xFFFFF0CEu));
            CompanionPaint.StrokeRound(g, strip, strip.Height / 2f, CompanionMaterial.C(look.Dark ? 0x96E8B868u : 0xFFB98A48u), 1f);
            CompanionPaint.Text(g, DeniedText, CompanionPaint.TextFont, 10f, false, CompanionMaterial.C(look.Dark ? 0xFFFFE2ACu : 0xFF6E4712u), strip, StringAlignment.Center);
        }

        internal static string DeniedText { get { return PluginText.T("需在设置开启音量控制"); } }

        // Below the controls and clear of the trial watermark in both layouts.
        internal static RectangleF DeniedStripRect(int variantRank) {
            return variantRank >= 2 ? new RectangleF(134, 102.5f, 138, 14) : new RectangleF(20, 56, 132, 14);
        }

        // Braun intercom: ceramic shell, 61 drilled speaker holes in five rings, two wells for the travelling keys.
        static void PaintIntercomChassis(Graphics g, PluginAppearance look) {
            bool n = look.Dark;
            CompanionPaint.Prepare(g);
            var shell = new RectangleF(4, 3, 224, 60);
            using (var body = CompanionMaterial.Round(shell, 15f)) {
                CompanionMaterial.DropShadow(g, body, 0, 3, 4, n ? 0x80000000u : 0x40221E18u);
                CompanionMaterial.FillStops(g, body, 58f, CompanionMaterial.P(0f, 0.55f, 1f), CompanionPaint.CeramicStops(n));
                CompanionMaterial.Grain(g, body, 1.2f);
                CompanionMaterial.EdgeRing(g, shell, 15f, 90f, 1.4f, CompanionMaterial.P(0f, 0.5f, 1f), CompanionPaint.CeramicRim(n));
                CompanionMaterial.Stroke(g, body, n ? 0xCC08090Au : 0x2E2A2620u, 0.8f);
                if (look.HighContrast) CompanionMaterial.ContrastOutline(g, body, n);
            }
            int[] holes = { 1, 6, 12, 18, 24 };
            for (int ring = 0; ring < holes.Length; ring++) {
                for (int i = 0; i < holes[ring]; i++) {
                    double a = Math.PI * 2 * i / holes[ring] - Math.PI / 2;
                    float x = 196f + (float)Math.Cos(a) * ring * 6f, y = 33f + (float)Math.Sin(a) * ring * 6f;
                    using (var catchLight = CompanionMaterial.Ellipse(x, y + 0.55f, 1.55f, 1.55f)) CompanionMaterial.Fill(g, catchLight, n ? 0x40FFFFFFu : 0xE6FFFFFFu);
                    using (var hole = CompanionMaterial.Ellipse(x, y, 1.45f, 1.45f)) CompanionMaterial.Fill(g, hole, n ? 0xFF070809u : 0xFF262523u);
                }
            }
            ConsoleRegion[] keys = { ConsoleRegion.OutputMute, ConsoleRegion.MicMute };
            for (int i = 0; i < keys.Length; i++) {
                RectangleF well = Bounds(keys[i], 0);
                using (var path = CompanionMaterial.Round(well, 11f)) {
                    CompanionMaterial.Fill(g, path, n ? 0xFF111214u : 0xFFDBD6CBu);
                    CompanionMaterial.InnerShadow(g, path, 0, 1.5f, 3, n ? 0xCC000000u : 0x59221E18u);
                }
                CompanionMaterial.EdgeRing(g, RectangleF.Inflate(well, 0.9f, 0.9f), 11.9f, 90f, 0.9f, CompanionMaterial.P(0f, 0.5f, 1f), n ? CompanionMaterial.Cs(0x66000000, 0x1A000000, 0x38FFFFFF) : CompanionMaterial.Cs(0x292A2620, 0x0A2A2620, 0xFFFFFFFF));
            }
        }

        static void PaintIntercom(Graphics g, ApiAudioState audio, ConsoleRegion pressed, PluginAppearance look) {
            bool outOk = audio != null && audio.Available, micOk = audio != null && audio.MicAvailable;
            PaintKey(g, Bounds(ConsoleRegion.OutputMute, 0), false, outOk, outOk && audio.OutputMuted == true, pressed == ConsoleRegion.OutputMute, look);
            PaintKey(g, Bounds(ConsoleRegion.MicMute, 0), true, micOk, micOk && audio.MicMuted == true, pressed == ConsoleRegion.MicMute, look);
            CompanionMaterial.Jewel(g, 219f, 54.5f, 2.2f, CompanionMaterial.C(0xFFE5482D), outOk || micOk);
        }

        // Muted keys stay latched part-way down, so the state reads without colour.
        static void PaintKey(Graphics g, RectangleF well, bool mic, bool available, bool muted, bool down, PluginAppearance look) {
            bool n = look.Dark;
            float travel = down ? 2.2f : muted ? 1.4f : 0f;
            var cap = new RectangleF(well.X + 3f, well.Y + 2.2f + travel, 64f, 37.4f);
            if (!down) {
                float spread = muted ? 0.5f : 1f;
                for (int k = 3; k >= 1; k--) CompanionPaint.FillRound(g, new RectangleF(cap.X - k * 0.5f, cap.Y + k * spread, cap.Width + k, cap.Height), 9f + k * 0.5f, CompanionMaterial.C(n ? 0x40000000u : 0x17221E18u));
            }
            using (var path = CompanionMaterial.Round(cap, 9f)) {
                CompanionMaterial.FillStops(g, path, 90f, CompanionMaterial.P(0f, 0.08f, 1f), muted ? CompanionMaterial.Cs(0xFFEE6A4A, 0xFFD0452A, 0xFFB5371D)
                    : n ? CompanionMaterial.Cs(0xFF5A5D64, 0xFF44474D, 0xFF303237)
                    : down ? CompanionMaterial.Cs(0xFFEFEBE2, 0xFFEDE9E0, 0xFFE4DED3) : CompanionMaterial.Cs(0xFFFFFFFF, 0xFFFBF9F4, 0xFFEAE5DB));
                CompanionMaterial.Stroke(g, path, muted ? 0x59821E0Fu : n ? 0x99000000u : 0x242A2620u, 0.8f);
                if (look.HighContrast) CompanionMaterial.Stroke(g, path, n ? 0xFFFFFFFFu : 0xFF000000u, 1.2f);
            }
            CompanionMaterial.EdgeRing(g, RectangleF.Inflate(cap, -0.8f, -0.8f), 8.2f, 90f, 0.8f, CompanionMaterial.P(0f, 0.3f, 1f), muted ? CompanionMaterial.Cs(0x80FFFFFF, 0x14FFFFFF, 0x00FFFFFF)
                : n ? CompanionMaterial.Cs(0x66FFFFFF, 0x14FFFFFF, 0x05FFFFFF) : CompanionMaterial.Cs(0xFFFFFFFF, 0x80FFFFFF, 0x00FFFFFF));
            Color ink = muted ? CompanionMaterial.C(0xFFFFF9F4) : CompanionPaint.Ink(look);
            if (!available) ink = Color.FromArgb(120, ink);
            var icon = new RectangleF(cap.X + cap.Width / 2f - 10f, cap.Y + 2f, 20f, 20f);
            if (mic) MicIcon(g, icon, ink, muted); else SpeakerIcon(g, icon, ink, muted);
            CompanionPaint.Text(g, mic ? PluginText.T("麦克风") : PluginText.T("系统声音"), CompanionPaint.TextFont, 10f, false, ink, new RectangleF(cap.X, cap.Y + 22f, cap.Width, 13f), StringAlignment.Center);
        }

        // Broadcast desk: brushed silver by day, obsidian and brass by night.
        static void PaintBroadcastChassis(Graphics g, PluginAppearance look) {
            bool n = look.Dark;
            CompanionPaint.Prepare(g);
            var shell = new RectangleF(5, 4, 294, 114);
            using (var body = CompanionMaterial.Round(shell, 17f)) {
                CompanionMaterial.DropShadow(g, body, 0, 3, 5, n ? 0x99000000u : 0x4D221E18u);
                CompanionMaterial.FillStops(g, body, 58f, CompanionMaterial.P(0f, 0.5f, 1f), n ? CompanionMaterial.Cs(0xFF33343A, 0xFF1B1C22, 0xFF0D0E11) : CompanionMaterial.Cs(0xFFF7F8F9, 0xFFDFE1E4, 0xFFC4C8CD));
                CompanionMaterial.Brushed(g, body);
                CompanionMaterial.EdgeRing(g, shell, 17f, 34f, 1.4f, CompanionMaterial.P(0f, 0.21f, 0.43f, 0.82f, 1f), n
                    ? CompanionMaterial.Cs(0xCCF2D79C, 0x4DDFC48C, 0x1ADFC48C, 0x40DFC48C, 0xB3C99A55)
                    : CompanionMaterial.Cs(0xFFFFFFFF, 0xB3FFFFFF, 0x66FFFFFF, 0x4DFFFFFF, 0xE6FFFFFF));
                CompanionMaterial.Stroke(g, body, n ? 0xE6050608u : 0x4D3A3E44u, 0.8f);
                if (look.HighContrast) CompanionMaterial.ContrastOutline(g, body, n);
            }
            CompanionMaterial.Bolt(g, 13.5f, 12.5f, 2.7f, n);
            CompanionMaterial.Bolt(g, 290.5f, 12.5f, 2.7f, n);
            CompanionMaterial.Bolt(g, 13.5f, 109.5f, 2.7f, n);
            CompanionMaterial.Bolt(g, 290.5f, 109.5f, 2.7f, n);

            using (var collar = CompanionMaterial.Ellipse(62, 62, 42, 42)) {
                CompanionMaterial.FillStops(g, collar, 55f, CompanionMaterial.P(0f, 0.18f, 0.48f, 0.52f, 0.82f, 1f), n
                    ? CompanionMaterial.Cs(0xFFFFF2BF, 0xFFC99A55, 0xFF6B4A22, 0xFF5B371B, 0xFFB98A48, 0xFF775132)
                    : CompanionMaterial.Cs(0xFFFFFFFF, 0xFFD5D8DB, 0xFF8E9399, 0xFF7E838A, 0xFFE4E6E8, 0xFFA2A7AD));
                CompanionMaterial.Stroke(g, collar, 0x80000000, 0.8f);
            }
            using (var socket = CompanionMaterial.Ellipse(62, 62, 38.4f, 38.4f)) {
                CompanionMaterial.Fill(g, socket, 0xFF0C0D10);
                CompanionMaterial.InnerShadow(g, socket, 0, 3, 5, 0xFF000000);
            }
            using (var well = CompanionMaterial.Round(Bounds(ConsoleRegion.OutputMute, 2), 9f)) {
                CompanionMaterial.Fill(g, well, n ? 0xFF0A0B0Du : 0xFFAEB3B9u);
                CompanionMaterial.InnerShadow(g, well, 0, 1.5f, 3, n ? 0xD9000000u : 0x66303338u);
            }
            using (var window = CompanionMaterial.Round(new RectangleF(162, 42.2f, 84, 14.6f), 3f)) {
                CompanionMaterial.Fill(g, window, 0xFF090A0C);
                CompanionMaterial.Stroke(g, window, n ? 0x24FFFFFFu : 0xCCFFFFFFu, 0.8f);
            }
            using (var slot = CompanionMaterial.Round(new RectangleF(126, 77.5f, 154, 7), 3.5f)) {
                CompanionMaterial.Fill(g, slot, 0xFF060709);
                CompanionMaterial.Stroke(g, slot, n ? 0x38FFFFFFu : 0xE6FFFFFFu, 0.9f);
            }
            // The main app reports a volume percentage, so the scale is in percent.
            for (int i = 0; i <= 20; i++) {
                bool major = i % 5 == 0;
                float x = 132f + 142f * i / 20f;
                using (var pen = new Pen(CompanionMaterial.C(n ? (major ? 0xB3F0ECE4u : 0x57F0ECE4u) : (major ? 0xB32C3036u : 0x572C3036u)), major ? 1f : 0.7f)) g.DrawLine(pen, x, 97f, x, major ? 101.5f : 99.5f);
                if (major) CompanionPaint.Text(g, (i * 5).ToString(CultureInfo.InvariantCulture), CompanionPaint.DisplayFont, 7.5f, false, CompanionMaterial.C(i == 20 ? (n ? 0xFFDFC48Cu : 0xFFB5371Du) : (n ? 0xC8F0ECE4u : 0xD92C3036u)), new RectangleF(x - 12f, 102f, 24f, 10f), StringAlignment.Center);
            }
        }

        static int? DisplayVolume(ApiAudioState audio, int? previewVolume) {
            int? volume = previewVolume.HasValue ? previewVolume : (audio != null ? audio.VolumePercent : null);
            if (volume.HasValue) volume = Math.Max(0, Math.Min(100, volume.Value));
            return volume;
        }

        static void PaintBroadcast(Graphics g, ApiAudioState audio, int? previewVolume, ConsoleRegion pressed, PluginAppearance look, bool switchOffered) {
            bool n = look.Dark;
            PaintMicDome(g, audio, pressed);
            Color ink = look.HighContrast ? CompanionPaint.Ink(look) : CompanionMaterial.C(n ? 0xFFECE8DEu : 0xFF24282Eu);
            Color quiet = CompanionMaterial.C(n ? 0xFF8E9097u : 0xFF656B73u);
            bool outOk = audio != null && audio.Available;
            bool outMuted = outOk && audio.OutputMuted == true;
            int? volume = DisplayVolume(audio, previewVolume);
            // The title gives way to the Mode 2 output switch when the host offers one.
            PaintReadout(g, audio, volume, outMuted, ink, quiet, switchOffered ? 74f : 124f);
            PaintSpeakerKey(g, audio, pressed == ConsoleRegion.OutputMute, n, ink);
            if (!volume.HasValue) return;
            PaintFader(g, VectorBounds(ConsoleRegion.Fader, 2), 128f, 81f, volume.Value, outMuted, pressed == ConsoleRegion.Fader, n);
        }

        // Microphone dome with its live ring, in broadcast-desk coordinates (centre 62, 62).
        static void PaintMicDome(Graphics g, ApiAudioState audio, ConsoleRegion pressed) {
            bool micOk = audio != null && audio.MicAvailable;
            bool micMuted = micOk && audio.MicMuted == true;
            bool sunk = micMuted || pressed == ConsoleRegion.MicMute;
            if (micOk) {
                Color ring = CompanionMaterial.C(micMuted ? 0xFFFF4636u : 0xFF54DE8Au);
                var halo = new RectangleF(62f - 35.6f, 62f - 35.6f, 71.2f, 71.2f);
                using (var pen = new Pen(Color.FromArgb(60, ring), 6f)) g.DrawEllipse(pen, halo);
                using (var pen = new Pen(ring, 2f)) g.DrawEllipse(pen, halo);
            }
            float r = sunk ? 30.5f : 32f, cy = sunk ? 63f : 61f;
            if (!sunk) for (int k = 4; k >= 1; k--) using (var shadow = CompanionMaterial.Ellipse(62f, cy + k * 0.9f, r + k * 0.25f, r + k * 0.25f)) CompanionMaterial.Fill(g, shadow, 0x38000000);
            using (var dome = CompanionMaterial.Ellipse(62f, cy, r, r)) {
                using (var brush = new PathGradientBrush(dome)) {
                    brush.CenterPoint = new PointF(53f, cy - 13f);
                    brush.InterpolationColors = new ColorBlend(4) {
                        Positions = CompanionMaterial.P(0f, 0.28f, 0.7f, 1f),
                        Colors = !micOk ? CompanionMaterial.Cs(0xFF3E3C3A, 0xFF5A5754, 0xFF74706C, 0xFF9A9590)
                            : micMuted ? CompanionMaterial.Cs(0xFF6E2410, 0xFF93381A, 0xFFAE4A26, 0xFFBE5A34) : CompanionMaterial.Cs(0xFFA83F1A, 0xFFD0592C, 0xFFE87442, 0xFFFFB48A)
                    };
                    g.FillPath(brush, dome);
                }
                CompanionMaterial.Stroke(g, dome, 0x66000000, 0.8f);
            }
            CompanionMaterial.EdgeRing(g, new RectangleF(62f - r + 0.9f, cy - r + 0.9f, r * 2f - 1.8f, r * 2f - 1.8f), r, 90f, 1f, CompanionMaterial.P(0f, 0.35f, 1f), CompanionMaterial.Cs(sunk ? 0x40FFE2CEu : 0xA6FFE2CEu, 0x1AFFE2CE, 0x00FFE2CE));
            MicIcon(g, new RectangleF(48f, cy - 15f, 28f, 28f), Color.FromArgb(micOk ? 255 : 150, 255, 246, 238), micMuted);
        }

        // Mic status line, volume number and the two 16-cell level rows (broadcast-desk coordinates).
        static void PaintReadout(Graphics g, ApiAudioState audio, int? volume, bool outMuted, Color ink, Color quiet, float titleWidth) {
            bool micOk = audio != null && audio.MicAvailable;
            bool micMuted = micOk && audio.MicMuted == true;
            string title = !micOk ? PluginText.T("麦克风不可用") : micMuted ? PluginText.T("麦克风已静音") : PluginText.T("麦克风开启");
            var titleRect = new RectangleF(120, 18, titleWidth, 20);
            if (titleWidth >= 124f) CompanionPaint.Text(g, title, CompanionPaint.TextFont, 11f, true, ink, titleRect, StringAlignment.Near);
            else CompanionPaint.FitText(g, title, CompanionPaint.TextFont, 11f, 8.5f, true, ink, titleRect, StringAlignment.Near);
            CompanionPaint.Text(g, volume.HasValue ? volume.Value.ToString(CultureInfo.InvariantCulture) : "--", CompanionPaint.DisplayFont, 18f, false, outMuted ? quiet : ink, new RectangleF(118, 38, 44, 23), StringAlignment.Near);

            // Both rows show the set volume; this is a level display, not a signal meter.
            int lit = outMuted || !volume.HasValue ? 0 : (int)Math.Round(volume.Value / 100f * 16f);
            for (int row = 0; row < 2; row++) {
                for (int i = 0; i < 16; i++) {
                    uint cell = i >= lit ? 0x1CFFFFFFu : i < 9 ? 0xFFE8E3D5u : i < 13 ? 0xFFDFBF80u : 0xFFE0503Cu;
                    CompanionPaint.FillRound(g, new RectangleF(164.4f + i * 5f, 44.4f + row * 5.8f, 4f, 4.4f), 0.9f, CompanionMaterial.C(cell));
                }
            }
        }

        // The latching speaker key (broadcast-desk coordinates, well at 250, 20, 34 x 34).
        static void PaintSpeakerKey(Graphics g, ApiAudioState audio, bool speakerDown, bool n, Color ink) {
            bool outOk = audio != null && audio.Available;
            bool outMuted = outOk && audio.OutputMuted == true;
            var cap = new RectangleF(252.6f, 22f + (speakerDown ? 2f : outMuted ? 1.4f : 0f), 28.8f, 28.8f);
            if (!speakerDown) for (int k = 3; k >= 1; k--) CompanionPaint.FillRound(g, new RectangleF(cap.X - k * 0.4f, cap.Y + k * 0.9f, cap.Width + k * 0.8f, cap.Height), 7.5f, CompanionMaterial.C(n ? 0x40000000u : 0x1F1A1E24u));
            using (var key = CompanionMaterial.Round(cap, 7f)) {
                CompanionMaterial.FillStops(g, key, 90f, CompanionMaterial.P(0f, 0.08f, 1f), outMuted ? CompanionMaterial.Cs(0xFFEE6A4A, 0xFFD0452A, 0xFFB5371D)
                    : n ? CompanionMaterial.Cs(0xFF5A5D64, 0xFF44474D, 0xFF2C2E33) : CompanionMaterial.Cs(0xFFFFFFFF, 0xFFF6F7F8, 0xFFD8DBDF));
                CompanionMaterial.Stroke(g, key, 0x66000000, 0.7f);
            }
            SpeakerIcon(g, new RectangleF(cap.X + 5.4f, cap.Y + 5.4f, 18f, 18f), Color.FromArgb(outOk ? 255 : 110, outMuted ? CompanionMaterial.C(0xFFFFF9F4) : ink), outMuted);
        }

        // Lit travel from the slot's left end to the saddle, then the milled saddle on the track line.
        static void PaintFader(Graphics g, RectangleF fader, float slotLeft, float trackY, int volume, bool outMuted, bool held, bool n) {
            float vx = FaderX(fader, volume);
            using (var fill = CompanionMaterial.Round(new RectangleF(slotLeft, trackY - 1.8f, Math.Max(4f, vx - slotLeft), 3.6f), 1.8f)) {
                CompanionMaterial.FillStops(g, fill, 0f, CompanionMaterial.P(0f, 0.75f, 1f), outMuted ? CompanionMaterial.Cs(0xFF6A6D74, 0xFF7A7D84, 0xFF7A7D84)
                    : n ? CompanionMaterial.Cs(0xFFB6945A, 0xFFE4C88E, 0xFFF5E9CE) : CompanionMaterial.Cs(0xFFB5371D, 0xFFD64527, 0xFFEE6A4A));
            }
            PaintSaddle(g, vx, trackY, n, outMuted, held);
        }

        // Canonical broadcast-desk groups that the v2.3 shell cavities receive.
        static readonly RectangleF MicGroup = new RectangleF(24f, 23f, 76f, 76f);
        static readonly RectangleF ReadoutGroup = new RectangleF(116f, 15f, 132f, 44f);
        static readonly RectangleF SpeakerGroup = new RectangleF(250f, 20f, 34f, 34f);

        // v2.3 P6: the live controls are laid into the shell's five cavities (dark glass in every material).
        static void PaintShellDesk(Graphics g, ConsoleLayout layout, CompanionViewState state, int? previewVolume, ConsoleRegion pressed, bool switchOffered, bool switchEnabled, PluginAppearance look) {
            ApiAudioState audio = state.Audio;
            bool n = look.Dark;
            Color lcdInk = look.HighContrast ? Color.White : CompanionMaterial.C(0xFFECE8DEu);
            Color lcdQuiet = look.HighContrast ? Color.White : CompanionMaterial.C(0xFF8E9097u);
            Color capInk = look.HighContrast ? CompanionPaint.Ink(look) : CompanionMaterial.C(n ? 0xFFECE8DEu : 0xFF24282Eu);
            bool outMuted = audio != null && audio.Available && audio.OutputMuted == true;
            int? volume = DisplayVolume(audio, previewVolume);
            RectangleF circle = layout.Bounds(ConsoleRegion.MicMute);
            ShellCatalog.PaintMapped(g, MicGroup, RectangleF.Inflate(circle, -circle.Width * 0.03f, -circle.Height * 0.03f), false, delegate(Graphics mg) { PaintMicDome(mg, audio, pressed); });
            RectangleF display = layout.Shell.Cavity(ShellCatalog.ConsoleDisplay, layout.ShellRect);
            ShellCatalog.PaintMapped(g, ReadoutGroup, RectangleF.Inflate(display, -3f, -2f), false, delegate(Graphics mg) { PaintReadout(mg, audio, volume, outMuted, lcdInk, lcdQuiet, 124f); });
            ShellCatalog.PaintMapped(g, SpeakerGroup, layout.Bounds(ConsoleRegion.OutputMute), false, delegate(Graphics mg) { PaintSpeakerKey(mg, audio, pressed == ConsoleRegion.OutputMute, n, capInk); });
            if (switchOffered) PaintOutputSwitch(g, layout.Bounds(ConsoleRegion.OutputSwitch), state.Snapshot, switchEnabled, pressed == ConsoleRegion.OutputSwitch, look, true);
            if (!volume.HasValue) return;
            RectangleF slot = layout.Shell.Cavity(ShellCatalog.ConsoleSlot, layout.ShellRect);
            PaintFader(g, layout.Bounds(ConsoleRegion.Fader), slot.X + 2f, slot.Y + slot.Height / 2f, volume.Value, outMuted, pressed == ConsoleRegion.Fader, n);
        }

        // P6 Mode 2 output switch: active output glyph plus its name (and the headset battery when known).
        static void PaintOutputSwitch(Graphics g, RectangleF r, ApiSnapshot snapshot, bool enabled, bool down, PluginAppearance look, bool inCavity) {
            if (r.Width < 8f || r.Height < 8f || snapshot == null || snapshot.Audio == null) return;
            bool n = look.Dark;
            ApiAudioState audio = snapshot.Audio;
            RectangleF cap = inCavity ? RectangleF.Inflate(r, -r.Width * 0.1f, -r.Height * 0.1f) : r;
            if (down) cap.Offset(0f, 1.2f);
            float radius = inCavity ? Math.Min(cap.Width, cap.Height) * 0.2f : cap.Height / 2f;
            if (!down) CompanionPaint.FillRound(g, new RectangleF(cap.X - 0.4f, cap.Y + 1f, cap.Width + 0.8f, cap.Height), radius + 0.4f, CompanionMaterial.C(n ? 0x40000000u : 0x1F1A1E24u));
            using (var path = CompanionMaterial.Round(cap, radius)) {
                CompanionMaterial.FillStops(g, path, 90f, CompanionMaterial.P(0f, 0.08f, 1f), n ? CompanionMaterial.Cs(0xFF5A5D64, 0xFF44474D, 0xFF2C2E33) : CompanionMaterial.Cs(0xFFFFFFFF, 0xFFF6F7F8, 0xFFD8DBDF));
                CompanionMaterial.Stroke(g, path, 0x66000000, 0.7f);
                if (look.HighContrast) CompanionMaterial.Stroke(g, path, n ? 0xFFFFFFFFu : 0xFF000000u, 1.2f);
            }
            Color ink = look.HighContrast ? CompanionPaint.Ink(look) : CompanionMaterial.C(n ? 0xFFECE8DEu : 0xFF24282Eu);
            if (!enabled) ink = Color.FromArgb(120, ink);
            string icon = IsHeadsetActive(audio) ? "headset" : "speaker";
            string caption = OutputSwitchCaption(snapshot);
            RectangleF iconRect, textRect;
            float textPx;
            if (inCavity) {
                float side = Math.Min(cap.Width * 0.52f, cap.Height * 0.48f);
                iconRect = new RectangleF(cap.X + (cap.Width - side) / 2f, cap.Y + cap.Height * 0.1f, side, side);
                textRect = new RectangleF(cap.X + 1f, iconRect.Bottom, cap.Width - 2f, Math.Max(6f, cap.Bottom - iconRect.Bottom - 1f));
                textPx = Math.Max(6.5f, Math.Min(9f, cap.Height * 0.24f));
            } else {
                float side = cap.Height - 6f;
                iconRect = new RectangleF(cap.X + 5f, cap.Y + 3f, side, side);
                textRect = new RectangleF(iconRect.Right + 1f, cap.Y, cap.Right - iconRect.Right - 4f, cap.Height);
                textPx = 8.5f;
            }
            if (!VectorIconRegistry.Draw(g, icon, iconRect, ink, IconRenderMode.Duotone)) SpeakerIcon(g, iconRect, ink, false);
            CompanionPaint.FitText(g, caption, CompanionPaint.TextFont, textPx, 5.5f, false, ink, textRect, StringAlignment.Center);
        }

        // Milled fader cap with a concave grip: the hard break in the middle is the bottom of the saddle.
        static void PaintSaddle(Graphics g, float x, float y, bool n, bool muted, bool held) {
            var cap = new RectangleF(x - 10f, y - 14f, 20f, 28f);
            for (int k = held ? 3 : 5; k >= 1; k--) CompanionPaint.FillRound(g, new RectangleF(cap.X - k * 0.5f, cap.Y + k * 1.1f, cap.Width + k, cap.Height), 3.5f + k * 0.4f, CompanionMaterial.C(n ? 0x33000000u : 0x1A1A1E24u));
            using (var path = CompanionMaterial.Round(cap, 3.4f)) {
                CompanionMaterial.FillStops(g, path, 0f, CompanionMaterial.P(0f, 0.18f, 0.48f, 0.52f, 0.82f, 1f), n
                    ? CompanionMaterial.Cs(0xFFF4F3EE, 0xFFB8B8B2, 0xFF6B6C6E, 0xFF5E5F61, 0xFFD8D7D1, 0xFF8A8B87)
                    : CompanionMaterial.Cs(0xFF5A5E65, 0xFF43474D, 0xFF24272B, 0xFF1D1F23, 0xFF565A61, 0xFF33363B));
                CompanionMaterial.FillStops(g, path, 90f, CompanionMaterial.P(0f, 0.12f, 0.88f, 1f), CompanionMaterial.Cs(0x59FFFFFF, 0x00FFFFFF, 0x00000000, 0x59000000));
                CompanionMaterial.Stroke(g, path, 0x8C000000, 0.8f);
            }
            using (var bevel = CompanionMaterial.Round(RectangleF.Inflate(cap, -0.8f, -0.8f), 2.7f)) CompanionMaterial.Stroke(g, bevel, n ? 0x7AFFFFFFu : 0x40FFFFFFu, 0.7f);
            using (var line = new SolidBrush(CompanionMaterial.C(muted ? 0xFFDFC48Cu : n ? 0xFF141518u : 0xFFF2602Fu))) g.FillRectangle(line, x - 1f, y - 11f, 2f, 22f);
            using (var light = new SolidBrush(CompanionMaterial.C(0x59FFFFFF))) g.FillRectangle(light, x + 1f, y - 11f, 0.6f, 22f);
        }

        static void MicIcon(Graphics g, RectangleF r, Color color, bool slashed) {
            float cx = r.X + r.Width / 2f, u = r.Width / 22f;
            using (var pen = new Pen(color, 1.8f * u) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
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
            using (var pen = new Pen(color, 1.8f * u) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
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
            if (mood == PixelMood.Asleep) return PluginText.T("离线休眠中");
            if (mood == PixelMood.Sleepy) return PluginText.T("困了，该充电了");
            if (mood == PixelMood.Charging) return PluginText.T("充电中");
            return mood == PixelMood.Happy ? PluginText.T("电量充沛") : PluginText.T("状态良好");
        }

        // Largest whole-number zoom that fits, computed in device pixels so sprites stay crisp at any DPI.
        internal static int IntegerScale(float dpiScale) {
            return Math.Max(1, (int)Math.Floor(80f * dpiScale / Grid));
        }

        internal static void Paint(Graphics g, SizeF size, CompanionViewState state, int variantRank, int character) { Paint(g, size, state, variantRank, character, PluginAppearance.Night, null); }

        internal static void Paint(Graphics g, SizeF size, CompanionViewState state, int variantRank, int character, PluginAppearance look, ChassisCache cache = null) {
            Paint(g, size, state, variantRank, character, look, cache, 0, false);
        }

        // v2.3 P7 baked voxel sheets: 6 states (columns) x 4 frames (rows) of 64 x 64.
        internal const int SheetCell = 64;
        internal const int SheetStates = 6;
        internal const int SheetFrames = 4;

        // The character's sheet from assets/ui-v2, or null (vector sprites are drawn instead).
        internal static Image Sheet(int character) {
            Image sheet = UiV2Assets.TryGet(ShellCatalog.PetSheetStem(character));
            if (sheet == null || sheet.Width < SheetCell * SheetStates || sheet.Height < SheetCell * SheetFrames) return null;
            return sheet;
        }

        // Sheet columns: 0 idle, 1 happy, 2 charging (cyan rim), 3 low battery (red rim), 4 asleep, 5 hover/click reaction.
        internal static int SheetColumn(PixelMood mood, bool reacting) {
            if (reacting) return 5;
            switch (mood) {
                case PixelMood.Happy: return 1;
                case PixelMood.Charging: return 2;
                case PixelMood.Sleepy: return 3;
                case PixelMood.Asleep: return 4;
                default: return 0;
            }
        }

        // Whole-number zoom of a 64 px cell, so every voxel stays a crisp square block.
        internal static int SheetZoom(float dpiScale) {
            return Math.Max(1, (int)Math.Floor(dpiScale + 0.5f));
        }

        // Draws one sheet cell on whole device pixels with nearest-neighbour sampling. Returns the device rectangle.
        internal static Rectangle BlitSheet(Graphics g, Image sheet, int column, int frame, float centerY) {
            float dpi;
            using (Matrix m = g.Transform) dpi = m.Elements[0];
            int zoom = SheetZoom(dpi), side = SheetCell * zoom;
            int x = (int)Math.Round((LogicalSize.Width * dpi - side) / 2f), y = (int)Math.Round(centerY * dpi - side / 2f);
            var target = new Rectangle(x, y, side, side);
            int col = Math.Max(0, Math.Min(SheetStates - 1, column)), row = Math.Max(0, Math.Min(SheetFrames - 1, frame));
            var saved = g.Save();
            try {
                g.ResetTransform();
                g.SmoothingMode = SmoothingMode.None;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(sheet, target, col * SheetCell, row * SheetCell, SheetCell, SheetCell, GraphicsUnit.Pixel);
            } finally {
                g.Restore(saved);
            }
            return target;
        }

        // Housings end at y = 143, above the trial watermark. Glass and light always sit under the sprite, never over it.
        // frame/reacting only matter while an event-driven animation runs; at rest frame 0 of the mood column is shown.
        internal static void Paint(Graphics g, SizeF size, CompanionViewState state, int variantRank, int character, PluginAppearance look, ChassisCache cache, int frame, bool reacting) {
            CompanionPaint.Prepare(g);
            PixelMood mood = ResolveMood(state);
            var dev = state.Connected ? state.Primary : null;
            int percent = dev != null && dev.Percent.HasValue ? Math.Max(0, Math.Min(100, dev.Percent.Value)) : 0;
            bool n = look.Dark, charging = mood == PixelMood.Charging;
            string text = MoodText(mood) + (dev != null && dev.Percent.HasValue ? " " + CompanionPaint.PercentText(dev) : "");
            ChassisCache.Draw(g, size, cache, "pixel", variantRank, look, null, delegate(Graphics cg, SizeF cs) {
                CompanionPaint.Prepare(cg);
                if (variantRank >= 3) PaintTerrarium(cg, look);
                else if (variantRank == 1) PaintHandheld(cg, look);
                else PaintKeycapStand(cg, look);
            });
            Image sheet = Sheet(character);
            int column = SheetColumn(mood, reacting);
            using (Bitmap sprite = sheet == null ? BuildSprite(variantRank, character, mood, percent, look) : null) {
                if (variantRank == 1) {
                    if (sheet != null) PaintLcdSheet(g, sheet, column, frame, charging);
                    else PaintLcd(g, sprite, charging);
                    CompanionMaterial.Jewel(g, 16.5f, 46f, 1.9f, charging ? CompanionPaint.LevelGood : CompanionMaterial.C(0xFFFF3B30), mood != PixelMood.Asleep);
                    CompanionPaint.FitText(g, text, CompanionPaint.TextFont, 10f, 8f, true, MoodInk(mood, look, n ? 0xFFE4E5EAu : 0xFF33353Fu), new RectangleF(8, 102.5f, 112, 16), StringAlignment.Center);
                } else if (variantRank >= 3) {
                    if (charging) CompanionMaterial.Haze(g, 64, 58, 48, 42, CompanionMaterial.C(n ? 0x96FFD65Cu : 0xB4FFE08Au));
                    if (sheet != null) BlitSheet(g, sheet, column, frame, 58f);
                    else BlitSprite(g, sprite, 58f, 1f, 0);
                    CompanionPaint.StatusJewel(g, 21.5f, 125.5f, 2.2f, dev);
                    CompanionPaint.FitText(g, text, CompanionPaint.TextFont, 10.5f, 8f, true, MoodInk(mood, look, n ? 0xFFF5DDA8u : 0xFF2B2E33u), new RectangleF(26, 115, 88, 21), StringAlignment.Center);
                } else {
                    if (charging) CompanionMaterial.Haze(g, 64, 66, 54, 46, CompanionMaterial.C(n ? 0x82FFFFFFu : 0x6E45C48Au));
                    if (sheet != null) BlitSheet(g, sheet, column, frame, 69f);
                    else BlitSprite(g, sprite, 69f, 1f, 0);
                    CompanionPaint.StatusJewel(g, 20f, 130.5f, 2.2f, dev);
                    CompanionPaint.FitText(g, text, CompanionPaint.TextFont, 10.5f, 8f, true, MoodInk(mood, look, n ? 0xFFECEEF2u : 0xFF2A2E35u), new RectangleF(24, 120.5f, 94, 20), StringAlignment.Center);
                }
            }
        }

        static void PaintLcdSheet(Graphics g, Image sheet, int column, int frame, bool charging) {
            var saved = g.Save();
            try {
                g.SetClip(Lcd, CombineMode.Intersect);
                if (charging) CompanionMaterial.Haze(g, 64, 54.5f, 46, 46, CompanionMaterial.C(0x96E0F880));
                BlitSheet(g, sheet, column, frame, 54.5f);
            } finally {
                g.Restore(saved);
            }
        }

        static Color MoodInk(PixelMood mood, PluginAppearance look, uint normal) {
            if (mood == PixelMood.Sleepy) return CompanionMaterial.C(look.Dark ? 0xFFFFA094u : 0xFFA3231Bu);
            return look.HighContrast ? CompanionPaint.Ink(look) : CompanionMaterial.C(normal);
        }

        // Draws the sprite on whole device pixels. Returns its left, top, cell size and side.
        static Rectangle BlitSprite(Graphics g, Bitmap sprite, float centerY, float alpha, int offset) {
            float dpi;
            using (Matrix m = g.Transform) dpi = m.Elements[0];
            int zoom = IntegerScale(dpi), side = Grid * zoom;
            int x = (int)Math.Round((LogicalSize.Width * dpi - side) / 2f), y = (int)Math.Round(centerY * dpi - side / 2f);
            var target = new Rectangle(x + offset, y + offset, side, side);
            var saved = g.Save();
            try {
                g.ResetTransform();
                g.SmoothingMode = SmoothingMode.None;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                if (alpha >= 1f) {
                    g.DrawImage(sprite, target, 0, 0, Grid, Grid, GraphicsUnit.Pixel);
                } else {
                    using (var ghost = new ImageAttributes()) {
                        ghost.SetColorMatrix(new ColorMatrix(new[] { new float[] { 0, 0, 0, 0, 0 }, new float[] { 0, 0, 0, 0, 0 }, new float[] { 0, 0, 0, 0, 0 }, new float[] { 0, 0, 0, alpha, 0 }, new float[] { 0.06f, 0.22f, 0.06f, 0, 1 } }));
                        g.DrawImage(sprite, target, 0, 0, Grid, Grid, GraphicsUnit.Pixel, ghost);
                    }
                }
            } finally {
                g.Restore(saved);
            }
            return new Rectangle(x, y, zoom, side);
        }

        // Frosted keycap with a dished top that the slime rests in.
        static void PaintKeycapStand(Graphics g, PluginAppearance look) {
            bool n = look.Dark;
            var cap = new RectangleF(7, 88, 114, 55);
            using (var path = CompanionMaterial.Round(cap, 14f)) {
                CompanionMaterial.DropShadow(g, path, 0, 2, 4, n ? 0x80000000u : 0x40221E18u);
                CompanionMaterial.FillStops(g, path, 90f, CompanionMaterial.P(0f, 0.45f, 1f), n ? CompanionMaterial.Cs(0xF25A5F69, 0xF23A3E46, 0xF2262930) : CompanionMaterial.Cs(0xF7FFFFFF, 0xF7EEF1F4, 0xF7CDD3DA));
                CompanionMaterial.Stroke(g, path, n ? 0xB3101216u : 0x403A424Cu, 0.8f);
                if (look.HighContrast) CompanionMaterial.ContrastOutline(g, path, n);
            }
            CompanionMaterial.EdgeRing(g, cap, 14f, 90f, 1.2f, CompanionMaterial.P(0f, 0.4f, 1f), n ? CompanionMaterial.Cs(0x80FFFFFF, 0x1FFFFFFF, 0x0AFFFFFF) : CompanionMaterial.Cs(0xFFFFFFFF, 0x99FFFFFF, 0x33FFFFFF));
            using (var dish = CompanionMaterial.Round(new RectangleF(15, 90.5f, 98, 27), 11f)) {
                CompanionMaterial.FillStops(g, dish, 90f, CompanionMaterial.P(0f, 0.6f, 1f), n ? CompanionMaterial.Cs(0xFF30343B, 0xFF454A53, 0xFF5C626D) : CompanionMaterial.Cs(0xFFD5DAE0, 0xFFEDF0F3, 0xFFFFFFFF));
                CompanionMaterial.InnerShadow(g, dish, 0, 1.5f, 4, n ? 0x8C000000u : 0x3D3A424Cu);
                CompanionMaterial.Stroke(g, dish, n ? 0x26FFFFFFu : 0xB3FFFFFFu, 0.8f);
            }
            CompanionMaterial.Haze(g, 64, 107, 38, 7.5f, CompanionMaterial.C(n ? 0xC0000000u : 0x80303844u));
        }

        // Rounded rectangle whose bottom-right corner has its own, larger radius.
        static GraphicsPath HandheldShape(RectangleF r, float radius, float corner) {
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, radius * 2, radius * 2, 180, 90);
            path.AddArc(r.Right - radius * 2, r.Y, radius * 2, radius * 2, 270, 90);
            path.AddArc(r.Right - corner * 2, r.Bottom - corner * 2, corner * 2, corner * 2, 0, 90);
            path.AddArc(r.X, r.Bottom - radius * 2, radius * 2, radius * 2, 90, 90);
            path.CloseFigure();
            return path;
        }

        static readonly RectangleF Lcd = new RectangleF(23, 13, 82, 83);

        static void PaintHandheld(Graphics g, PluginAppearance look) {
            bool n = look.Dark;
            using (var shell = HandheldShape(new RectangleF(4, 3, 120, 140), 10f, 24f)) {
                CompanionMaterial.DropShadow(g, shell, 0, 2, 4, n ? 0x80000000u : 0x40221E18u);
                CompanionMaterial.FillStops(g, shell, 58f, CompanionMaterial.P(0f, 0.5f, 1f), n ? CompanionMaterial.Cs(0xFF4C4F5A, 0xFF363842, 0xFF24252D) : CompanionMaterial.Cs(0xFFECE9E0, 0xFFD8D4C8, 0xFFBDB8AA));
                CompanionMaterial.Grain(g, shell, 1.4f);
                CompanionMaterial.Stroke(g, shell, n ? 0xB3101116u : 0x59403C32u, 0.9f);
                if (look.HighContrast) CompanionMaterial.ContrastOutline(g, shell, n);
            }
            using (var rim = HandheldShape(new RectangleF(5.1f, 4.1f, 117.8f, 137.8f), 9f, 23f))
            using (var brush = CompanionMaterial.Lin(rim.GetBounds(), 90f, CompanionMaterial.P(0f, 0.4f, 1f), n ? CompanionMaterial.Cs(0x66FFFFFF, 0x1AFFFFFF, 0x00FFFFFF) : CompanionMaterial.Cs(0xF2FFFFFF, 0x66FFFFFF, 0x00FFFFFF)))
            using (var pen = new Pen(brush, 1.1f)) g.DrawPath(pen, rim);
            using (var bezel = HandheldShape(new RectangleF(10, 8, 108, 93), 6f, 16f)) {
                CompanionMaterial.FillStops(g, bezel, 90f, CompanionMaterial.P(0f, 0.5f, 1f), n ? CompanionMaterial.Cs(0xFF101116, 0xFF1A1B22, 0xFF24262E) : CompanionMaterial.Cs(0xFF4A4C58, 0xFF5B5E6B, 0xFF6B6E7C));
                CompanionMaterial.InnerShadow(g, bezel, 0, 1.5f, 3, 0x80000000);
                CompanionMaterial.Stroke(g, bezel, n ? 0x26FFFFFFu : 0xA6FFFFFFu, 0.8f);
            }
            using (var screen = CompanionMaterial.Round(Lcd, 2.5f)) {
                CompanionMaterial.FillStops(g, screen, 58f, CompanionMaterial.P(0f, 0.5f, 1f), n ? CompanionMaterial.Cs(0xFF8BA31A, 0xFF9DBB12, 0xFF86A012) : CompanionMaterial.Cs(0xFFA9C42A, 0xFF9BBC0F, 0xFF8BAA10));
                CompanionMaterial.InnerShadow(g, screen, 1, 2, 4, 0x8C1A2404);
            }
            // D-pad, A and B, speaker slits.
            Color pad = CompanionMaterial.C(n ? 0xFF121318u : 0xFF34363Fu);
            CompanionPaint.FillRound(g, new RectangleF(17, 126.5f, 17, 5.6f), 1.3f, pad);
            CompanionPaint.FillRound(g, new RectangleF(22.7f, 120.8f, 5.6f, 17), 1.3f, pad);
            for (int i = 0; i < 2; i++) {
                using (var button = CompanionMaterial.Ellipse(66 - i * 13, 127 + i * 4, 4.4f, 4.4f)) {
                    CompanionMaterial.FillStops(g, button, 90f, CompanionMaterial.P(0f, 1f), CompanionMaterial.Cs(0xFFC4467A, 0xFF8E2452));
                    CompanionMaterial.Stroke(g, button, 0x40000000, 0.7f);
                }
            }
            for (int i = 0; i < 5; i++) {
                float x = 86 + i * 5.2f, y0 = 136 - i * 0.6f, y1 = 122.5f + i * 0.3f;
                using (var slit = new Pen(CompanionMaterial.C(n ? 0xE60C0D11u : 0x8C403C32u), 2.1f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(slit, x, y0, x + 5, y1);
                using (var light = new Pen(CompanionMaterial.C(n ? 0x1FFFFFFFu : 0x99FFFFFFu), 0.7f)) g.DrawLine(light, x + 1.6f, y0, x + 6.6f, y1);
            }
        }

        // Sprite, its faint double image and a one-pixel dot matrix on the sprite's own cell pitch.
        static void PaintLcd(Graphics g, Bitmap sprite, bool charging) {
            var saved = g.Save();
            try {
                g.SetClip(Lcd, CombineMode.Intersect);
                if (charging) CompanionMaterial.Haze(g, 64, 54.5f, 46, 46, CompanionMaterial.C(0x96E0F880));
                float dpi;
                using (Matrix m = g.Transform) dpi = m.Elements[0];
                BlitSprite(g, sprite, 54.5f, 0.22f, (int)Math.Ceiling(dpi));
                Rectangle placed = BlitSprite(g, sprite, 54.5f, 1f, 0);
                g.ResetTransform();
                g.SmoothingMode = SmoothingMode.None;
                int pitch = placed.Width, left = (int)(Lcd.X * dpi), top = (int)(Lcd.Y * dpi), right = (int)(Lcd.Right * dpi), bottom = (int)(Lcd.Bottom * dpi);
                using (var line = new SolidBrush(Color.FromArgb(34, 196, 214, 60))) {
                    for (int x = placed.X % pitch; x < right; x += pitch) if (x >= left) g.FillRectangle(line, x, top, 1, bottom - top);
                    for (int y = placed.Y % pitch; y < bottom; y += pitch) if (y >= top) g.FillRectangle(line, left, y, right - left, 1);
                }
            } finally {
                g.Restore(saved);
            }
        }

        // Titanium and glass cockpit with a lit tray for the cat or the astronaut.
        static void PaintTerrarium(Graphics g, PluginAppearance look) {
            bool n = look.Dark;
            var shell = new RectangleF(4, 3, 120, 140);
            using (var body = CompanionMaterial.Round(shell, 13f)) {
                CompanionMaterial.DropShadow(g, body, 0, 2, 4, n ? 0x99000000u : 0x4D221E18u);
                CompanionMaterial.FillStops(g, body, 58f, CompanionMaterial.P(0f, 0.12f, 0.28f, 0.45f, 0.67f, 0.9f, 1f), n
                    ? CompanionMaterial.Cs(0xFF585859, 0xFF211F20, 0xFF454447, 0xFF2A292B, 0xFF1E1D1E, 0xFF4A463F, 0xFF242122)
                    : CompanionMaterial.Cs(0xFFFFFFFF, 0xFFD9DBDE, 0xFFF4F5F6, 0xFFCDD0D4, 0xFFBFC3C8, 0xFFEBEDEF, 0xFFB6BAC0));
                CompanionMaterial.EdgeRing(g, shell, 13f, 34f, 1.3f, CompanionMaterial.P(0f, 0.21f, 0.43f, 0.82f, 1f), n
                    ? CompanionMaterial.Cs(0xE6F2D79C, 0x66DFC48C, 0x26DFC48C, 0x59DFC48C, 0xCCC99A55)
                    : CompanionMaterial.Cs(0xFFFFFFFF, 0xB3FFFFFF, 0x66FFFFFF, 0x66C99A55, 0xCCC99A55));
                CompanionMaterial.Stroke(g, body, n ? 0xE6050608u : 0x593A3E44u, 0.7f);
                if (look.HighContrast) CompanionMaterial.ContrastOutline(g, body, n);
            }
            using (var window = CompanionMaterial.Round(new RectangleF(11, 10, 106, 99), 14f)) {
                CompanionMaterial.FillStops(g, window, 90f, CompanionMaterial.P(0f, 0.7f, 1f), n ? CompanionMaterial.Cs(0xFF0B1420, 0xFF16283A, 0xFF1D3546) : CompanionMaterial.Cs(0xFFB9D3E0, 0xFFDCEBF1, 0xFFEFF7F9));
                var saved = g.Save();
                g.SetClip(window, CombineMode.Intersect);
                CompanionMaterial.Haze(g, 64, 52, 54, 46, CompanionMaterial.C(n ? 0x8C4FA6C8u : 0xCCFFFFFFu));
                using (var tray = new GraphicsPath()) {
                    tray.AddRectangle(new RectangleF(11, 93, 106, 16));
                    CompanionMaterial.FillStops(g, tray, 90f, CompanionMaterial.P(0f, 0.08f, 1f), n ? CompanionMaterial.Cs(0xFF7FD3EA, 0xFF20404F, 0xFF0C1820) : CompanionMaterial.Cs(0xFFFFFFFF, 0xFFC4D6DE, 0xFF9DB4BF));
                }
                CompanionMaterial.Haze(g, 64, 99, 42, 6.5f, CompanionMaterial.C(n ? 0xD9000000u : 0x8C20303Au));
                CompanionMaterial.InnerShadow(g, window, 0, 2.5f, 6, n ? 0xCC000000u : 0x59203040u);
                using (var sheen = CompanionMaterial.Polygon(11, 10, 46, 10, 18, 109, 11, 109)) {
                    CompanionMaterial.FillStops(g, sheen, 20f, CompanionMaterial.P(0f, 0.5f, 1f), n ? CompanionMaterial.Cs(0x33FFFFFF, 0x12FFFFFF, 0x00FFFFFF) : CompanionMaterial.Cs(0x99FFFFFF, 0x33FFFFFF, 0x00FFFFFF));
                }
                g.Restore(saved);
                CompanionMaterial.Stroke(g, window, 0x99000000, 0.9f);
            }
            CompanionMaterial.EdgeRing(g, new RectangleF(10, 9, 108, 101), 15f, 90f, 1f, CompanionMaterial.P(0f, 0.5f, 1f), n ? CompanionMaterial.Cs(0x80000000, 0x26FFFFFF, 0x66FFFFFF) : CompanionMaterial.Cs(0x66303840, 0x33FFFFFF, 0xFFFFFFFF));
            CompanionMaterial.Bolt(g, 10.3f, 9.3f, 2.2f, n);
            CompanionMaterial.Bolt(g, 117.7f, 9.3f, 2.2f, n);
            var plate = new RectangleF(13, 115, 102, 21);
            using (var path = CompanionMaterial.Round(plate, 6f)) {
                CompanionMaterial.Fill(g, path, look.HighContrast ? (n ? 0xFF000000u : 0xFFFFFFFFu) : n ? 0xFF0C0D10u : 0xFFC3C7CCu);
                CompanionMaterial.InnerShadow(g, path, 0, 1.5f, 3, n ? 0xE6000000u : 0x66303840u);
            }
            CompanionMaterial.EdgeRing(g, RectangleF.Inflate(plate, 0.8f, 0.8f), 6.8f, 90f, 0.8f, CompanionMaterial.P(0f, 1f), n ? CompanionMaterial.Cs(0x00FFFFFF, 0x40DFC48C) : CompanionMaterial.Cs(0x00FFFFFF, 0xFFFFFFFF));
        }

        internal static Bitmap BuildSprite(int variantRank, int character, PixelMood mood, int percent) { return BuildSprite(variantRank, character, mood, percent, PluginAppearance.Night); }

        internal static Bitmap BuildSprite(int variantRank, int character, PixelMood mood, int percent, PluginAppearance look) {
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
                        bmp.SetPixel(x, y, slime ? SlimeColor(c, variantRank, y >= fillFrom, look.Dark) : FullColor(c, mood));
                    }
                }
                Color ink = !slime ? (character == 1 ? Color.FromArgb(255, 126, 240, 255) : Color.FromArgb(255, 40, 28, 34))
                    : variantRank == 1 ? Color.FromArgb(255, 15, 56, 15) : Color.FromArgb(255, 20, 20, 24);
                int eyeY = slime ? 8 : character == 1 ? 4 : 6;
                PaintFace(bmp, eyeY, mood, ink, slime || character == 1);
                Color mark = variantRank == 1 ? ink : variantRank == 0 ? CompanionMaterial.C(look.Dark ? 0xFFE2E4E8u : 0xFF4A5160u) : CompanionMaterial.C(look.Dark ? 0xFFFFD64Au : 0xFFB26A00u);
                PaintMoodMark(bmp, mood, mark);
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

        static Color SlimeColor(char c, int variantRank, bool filled, bool night) {
            if (variantRank == 1) {
                if (c == 'o') return Color.FromArgb(255, 15, 56, 15);
                if (c == 'h' && filled) return Color.FromArgb(255, 180, 208, 60);
                return filled ? Color.FromArgb(255, 48, 98, 48) : Color.FromArgb(255, 139, 172, 15);
            }
            // A near-black outline would disappear on a dark desktop.
            if (c == 'o') return CompanionMaterial.C(night ? 0xFF6A7180u : 0xFF26282Eu);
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
