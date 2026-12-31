using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using MyFinder.SharedUi;

namespace AtkBatteryTray {
    internal enum MicroAnimEventType {
        None = 0,
        Charge = 1,
        FirstAdapt = 2,
        FullCharge = 3
    }

    internal sealed class MicroAnimSlot {
        internal string Id;
        internal string Name;
        internal string ShortName;
        internal string Kind;
        internal int? Percent;
        internal bool Fresh;
        internal bool Charging;
        internal bool WiredCharging;
        internal bool Low;
        internal int WarningThreshold = 20;
        internal int CriticalThreshold = 15;
        internal AtkBattery.WirelessBudsInfo Buds;
        internal bool IsMonitor;
        internal string ValueText;
        internal bool Present = true;
        internal float Weight = 1f;
        internal float WeightVel;
        internal float Alpha = 1f;
        internal float Pulse;
    }

    internal sealed class MicroAnimPalette {
        internal Color Surface;
        internal Color SurfaceSub;
        internal Color Border;
        internal Color ChargeBorder;
        internal Color MonoBorder;
        internal Color NewBorder;
        internal Color TopRim;
        internal Color Divider;
        internal Color RowDivider;
        internal Color Foreground;
        internal Color ForegroundSoft;
        internal Color Muted;
        internal Color Track;
        internal Color Charge;
        internal Color ChargeTint;
        internal Color MonoTint;
        internal Color Healthy;
        internal Color Warn;
        internal Color Critical;
        internal Color NewTagBg;
        internal Color NewTagFg;
        internal Color SpotTint;
        internal Color CheckStroke;

        internal static MicroAnimPalette For(bool dark) {
            if (dark) {
                return new MicroAnimPalette {
                    Surface = Color.FromArgb(255, 35, 37, 43),          // #23252B
                    SurfaceSub = Color.FromArgb(255, 27, 29, 34),       // #1B1D22
                    Border = Color.FromArgb(34, 255, 255, 255),
                    ChargeBorder = Color.FromArgb(112, 52, 211, 153),
                    MonoBorder = Color.FromArgb(72, 255, 255, 255),
                    NewBorder = Color.FromArgb(108, 125, 211, 252),
                    TopRim = Color.FromArgb(24, 255, 255, 255),
                    Divider = Color.FromArgb(26, 255, 255, 255),
                    RowDivider = Color.FromArgb(14, 255, 255, 255),
                    Foreground = Color.FromArgb(255, 243, 244, 246),    // #F3F4F6
                    ForegroundSoft = Color.FromArgb(255, 209, 213, 219),// #D1D5DB
                    Muted = Color.FromArgb(255, 142, 148, 160),         // #8E94A0
                    Track = Color.FromArgb(32, 255, 255, 255),
                    Charge = Color.FromArgb(255, 52, 211, 153),         // #34D399
                    ChargeTint = Color.FromArgb(18, 52, 211, 153),
                    MonoTint = Color.FromArgb(14, 255, 255, 255),
                    Healthy = Color.FromArgb(255, 61, 212, 135),        // #3DD487
                    Warn = Color.FromArgb(255, 245, 180, 56),           // #F5B438
                    Critical = Color.FromArgb(255, 248, 113, 113),      // #F87171
                    NewTagBg = Color.FromArgb(38, 125, 211, 252),
                    NewTagFg = Color.FromArgb(255, 125, 211, 252),      // #7DD3FC
                    SpotTint = Color.FromArgb(12, 255, 255, 255),
                    CheckStroke = Color.FromArgb(255, 13, 14, 17)
                };
            }
            return new MicroAnimPalette {
                Surface = Color.FromArgb(255, 255, 255, 255),           // #FFFFFF
                SurfaceSub = Color.FromArgb(255, 255, 255, 255),
                Border = Color.FromArgb(31, 15, 23, 42),
                ChargeBorder = Color.FromArgb(98, 21, 128, 61),
                MonoBorder = Color.FromArgb(72, 15, 23, 42),
                NewBorder = Color.FromArgb(98, 2, 132, 199),
                TopRim = Color.FromArgb(217, 255, 255, 255),
                Divider = Color.FromArgb(26, 15, 23, 42),
                RowDivider = Color.FromArgb(16, 15, 23, 42),
                Foreground = Color.FromArgb(255, 20, 23, 31),           // #14171F
                ForegroundSoft = Color.FromArgb(255, 63, 70, 84),       // #3F4654
                Muted = Color.FromArgb(255, 102, 112, 133),             // #667085
                Track = Color.FromArgb(26, 15, 23, 42),
                Charge = Color.FromArgb(255, 21, 128, 61),              // #15803D
                ChargeTint = Color.FromArgb(17, 21, 128, 61),
                MonoTint = Color.FromArgb(12, 15, 23, 42),
                Healthy = Color.FromArgb(255, 26, 138, 80),             // #1A8A50
                Warn = Color.FromArgb(255, 217, 119, 6),                // #D97706
                Critical = Color.FromArgb(255, 201, 42, 34),            // #C92A22
                NewTagBg = Color.FromArgb(28, 2, 132, 199),
                NewTagFg = Color.FromArgb(255, 3, 105, 161),            // #0369A1
                SpotTint = Color.FromArgb(10, 15, 23, 42),
                CheckStroke = Color.FromArgb(255, 255, 255, 255)
            };
        }
    }

    internal struct SemanticDeviceColors {
        internal Color Icon;
        internal Color Text;
        internal Color Gauge;
        internal bool Low;
    }

    // Pure flat precision GDI+ micro-animation engine (v7.2 approved spec):
    // - 3 geometric flat styles: native / matrix / ring
    // - 3 unified semantic color policies: neutral / tricolor / mono
    // - Critically damped SmoothDamp (zeta >= 1.0, guaranteed zero overshoot)
    // - Continuous gap weighting on connect/disconnect (zero 6px snap)
    // - Zero font scaling during layer cross-fade (opacity + 2.5px gentle slide)
    // - C-infinity cosine breathing & smooth RGBA border interpolation
    // - Strictly event-driven: 0% idle CPU once settled.
    internal static class MicroAnimationEngine {
        internal static readonly string[] StyleKeys = { "native", "matrix", "ring" };
        internal static readonly string[] StyleNames = { "极简细条", "精密刻度", "极简微环" };
        internal static readonly string[] SemanticModeKeys = { "neutral", "tricolor", "mono" };
        internal static readonly string[] SemanticModeNames = { "中性静谧", "经典三色", "极简单色" };

        static readonly float[] MotePhases = { 0.00f, 0.25f, 0.50f, 0.75f };
        static readonly float[] MoteSpeeds = { 0.78f, 0.92f, 0.84f, 0.98f };
        static readonly float[] MoteRadii = { 1.15f, 1.00f, 1.20f, 0.95f };

        internal static string NormalizeStyle(string raw) {
            if (String.Equals(raw, "matrix", StringComparison.OrdinalIgnoreCase)) return "matrix";
            if (String.Equals(raw, "ring", StringComparison.OrdinalIgnoreCase)) return "ring";
            return "native";
        }

        internal static string NormalizeSemanticMode(string raw) {
            if (String.Equals(raw, "tricolor", StringComparison.OrdinalIgnoreCase)) return "tricolor";
            if (String.Equals(raw, "mono", StringComparison.OrdinalIgnoreCase)) return "mono";
            return "neutral";
        }

        internal static float SmoothTimeForStyle(string style) {
            string s = NormalizeStyle(style);
            if (s == "matrix") return 0.18f;
            if (s == "ring") return 0.23f;
            return 0.21f;
        }

        internal static float PillRadiusForStyle(string style) {
            string s = NormalizeStyle(style);
            if (s == "matrix") return 3f;
            if (s == "ring") return 15f;
            return 7f;
        }

        internal static float WidgetRadiusForStyle(string style) {
            string s = NormalizeStyle(style);
            if (s == "matrix") return 6f;
            if (s == "ring") return 14f;
            return 10f;
        }

        internal static bool IsFinite(float v) {
            return !Single.IsNaN(v) && !Single.IsInfinity(v);
        }

        internal static bool IsFinite(double v) {
            return !Double.IsNaN(v) && !Double.IsInfinity(v);
        }

        internal static float Clamp01(float v) {
            if (Single.IsNaN(v)) return 0f;
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }

        internal static float EaseInOutSine(float t) {
            float c = Clamp01(t);
            return -(float)(Math.Cos(Math.PI * c) - 1.0) * 0.5f;
        }

        internal static float EaseOutCubic(float t) {
            float u = 1f - Clamp01(t);
            return 1f - u * u * u;
        }

        // C-infinity smooth cosine wave in [0, 1] — zero V-cusp twitch.
        internal static float SmoothWave01(double radians) {
            if (!IsFinite(radians)) return 0f;
            return (float)(0.5 - 0.5 * Math.Cos(radians));
        }

        // Analytical critically-damped SmoothDamp (Game Programming Gems 4, zeta >= 1.0):
        // guaranteed monotonic convergence with zero overshoot and zero micro-wobble.
        internal static float SmoothDamp(float current, float target, ref float velocity, float smoothTime, float dt) {
            if (Single.IsNaN(target) || Single.IsInfinity(target)) {
                velocity = 0f;
                return (Single.IsNaN(current) || Single.IsInfinity(current)) ? 0f : current;
            }
            if (Single.IsNaN(current) || Single.IsInfinity(current)) {
                velocity = 0f;
                return target;
            }
            if (Single.IsNaN(velocity) || Single.IsInfinity(velocity)) velocity = 0f;
            float st = (Single.IsNaN(smoothTime) || Single.IsInfinity(smoothTime)) ? 0.145f : Math.Max(0.01f, smoothTime);
            float safeDt = (Single.IsNaN(dt) || Single.IsInfinity(dt)) ? 0.016f : Math.Max(0.0001f, Math.Min(0.05f, dt));
            float omega = 2.0f / st;
            float x = omega * safeDt;
            float exp = 1.0f / (1.0f + x + 0.48f * x * x + 0.235f * x * x * x);
            float change = current - target;
            float temp = (velocity + omega * change) * safeDt;
            float nextVel = (velocity - omega * temp) * exp;
            float nextVal = target + (change + temp) * exp;
            if (Single.IsNaN(nextVal) || Single.IsInfinity(nextVal) || Single.IsNaN(nextVel) || Single.IsInfinity(nextVel)) {
                velocity = 0f;
                return target;
            }
            if ((target - current > 0f) == (nextVal > target)) {
                nextVal = target;
                nextVel = 0f;
            }
            if (Math.Abs(target - nextVal) < 0.0005f && Math.Abs(nextVel) < 0.005f) {
                velocity = 0f;
                return target;
            }
            velocity = nextVel;
            return nextVal;
        }

        internal static Color LerpColor(Color a, Color b, float t) {
            float k = Clamp01(t);
            return Color.FromArgb(
                Math.Max(0, Math.Min(255, (int)Math.Round(a.A + (b.A - a.A) * k))),
                Math.Max(0, Math.Min(255, (int)Math.Round(a.R + (b.R - a.R) * k))),
                Math.Max(0, Math.Min(255, (int)Math.Round(a.G + (b.G - a.G) * k))),
                Math.Max(0, Math.Min(255, (int)Math.Round(a.B + (b.B - a.B) * k))));
        }

        internal static Color WithAlpha(Color c, float alphaScale) {
            int a = Math.Max(0, Math.Min(255, (int)Math.Round(c.A * Clamp01(alphaScale))));
            return Color.FromArgb(a, c.R, c.G, c.B);
        }

        internal static Color ChargeInk(MicroAnimPalette pal, string semanticMode, bool dark) {
            if (VisualDesign.HighContrast) return SystemColors.WindowText;
            if (NormalizeSemanticMode(semanticMode) == "mono") {
                return dark ? Color.White : Color.FromArgb(17, 24, 39);
            }
            return pal.Charge;
        }

        internal static SemanticDeviceColors ResolveSemantics(int? percent, bool fresh, bool charging, string semanticMode, MicroAnimPalette pal, bool dark, int warningThreshold = 20, int criticalThreshold = 15) {
            if (VisualDesign.HighContrast) {
                return new SemanticDeviceColors {
                    Icon = SystemColors.WindowText,
                    Text = SystemColors.WindowText,
                    Gauge = SystemColors.WindowText,
                    Low = false
                };
            }
            if (!fresh) {
                return new SemanticDeviceColors {
                    Icon = pal.Muted,
                    Text = pal.Muted,
                    Gauge = pal.Muted,
                    Low = false
                };
            }
            string mode = NormalizeSemanticMode(semanticMode);
            if (charging) {
                Color ci = ChargeInk(pal, mode, dark);
                return new SemanticDeviceColors { Icon = ci, Text = ci, Gauge = ci, Low = false };
            }
            if (!percent.HasValue) {
                return new SemanticDeviceColors { Icon = pal.Muted, Text = pal.Muted, Gauge = pal.Muted, Low = false };
            }
            int pct = percent.Value;
            int effWarn = Math.Max(1, Math.Min(99, warningThreshold));
            int effCrit = Math.Max(1, Math.Min(effWarn, criticalThreshold));
            if (pct <= effCrit) {
                return new SemanticDeviceColors { Icon = pal.Critical, Text = pal.Critical, Gauge = pal.Critical, Low = true };
            }
            if (pct <= effWarn) {
                return new SemanticDeviceColors { Icon = pal.Warn, Text = pal.Warn, Gauge = pal.Warn, Low = true };
            }
            if (mode == "mono") {
                return new SemanticDeviceColors {
                    Icon = pal.ForegroundSoft,
                    Text = pal.Foreground,
                    Gauge = dark ? Color.FromArgb(180, 186, 196) : Color.FromArgb(75, 85, 99),
                    Low = false
                };
            }
            if (mode == "tricolor") {
                Color lvl = ThemePalette.LevelColor(pct, dark);
                return new SemanticDeviceColors {
                    Icon = pal.ForegroundSoft,
                    Text = lvl,
                    Gauge = lvl,
                    Low = false
                };
            }
            // neutral (default)
            return new SemanticDeviceColors {
                Icon = pal.ForegroundSoft,
                Text = pal.Foreground,
                Gauge = dark ? Color.FromArgb(196, 202, 212) : Color.FromArgb(63, 70, 84),
                Low = false
            };
        }

        internal static float ComputeContinuousPillWidth(IList<MicroAnimSlot> slots, string style, bool showIcons, string layoutMode = "standard", string earbudsMode = "inline") {
            string s = NormalizeStyle(style);
            string lm = layoutMode ?? "standard";
            string ebMode = AtkBattery.TaskbarOverlaySettings.NormalizeEarbudsDisplayMode(earbudsMode);
            bool stacked = String.Equals(lm, "stacked", StringComparison.OrdinalIgnoreCase);
            bool ringCompact = String.Equals(lm, "ring_compact", StringComparison.OrdinalIgnoreCase);
            float itemBaseW = ringCompact ? 28f
                : (stacked ? 34f
                : (showIcons
                    ? (s == "ring" ? 66f : (s == "matrix" ? 72f : 68f))
                    : (s == "matrix" ? 50f : 48f)));
            float hGap = ringCompact ? 3f : (stacked ? 4f : 6f);
            float padX = ringCompact ? 5f : (stacked ? 6f : (s == "ring" ? 11f : 9f));
            float weightSum = 0f;
            float widthSum = 0f;
            if (slots != null) {
                for (int i = 0; i < slots.Count; i++) {
                    var sl = slots[i];
                    if (sl != null && IsFinite(sl.Weight) && sl.Weight > 0.002f) {
                        weightSum += sl.Weight;
                        float slotBaseW = itemBaseW;
                        if (!ringCompact && !stacked && sl.Kind == "earbuds" && sl.Buds != null && sl.Buds.HasAnyReading && ebMode == "inline") {
                            slotBaseW = Math.Max(itemBaseW, showIcons ? 84f : 66f);
                        }
                        if (sl.IsMonitor || TaskbarOverlayRenderer.IsNetworkMonitor(sl.Id)) {
                            slotBaseW = TaskbarOverlayRenderer.MonitorItemWidth(sl.Id, itemBaseW, showIcons, stacked, ringCompact);
                        }
                        widthSum += sl.Weight * slotBaseW;
                    }
                }
            }
            float minEmpty = ringCompact ? 42f : (stacked ? 48f : (showIcons ? 82f : 64f));
            if (weightSum <= 0.002f) return minEmpty;
            float continuousGaps = Math.Max(0f, weightSum - Math.Min(1f, weightSum)) * hGap;
            return Math.Max(minEmpty, padX * 2f + widthSum + continuousGaps);
        }

        internal static void PaintTransparentHitBacking(Graphics g, RectangleF bounds, float radius) {
            if (g == null || bounds.Width <= 0f || bounds.Height <= 0f) return;
            var prevComp = g.CompositingMode;
            var prevSmooth = g.SmoothingMode;
            try {
                // Alpha=1/255 premultiplied (0,0,0,1) is invisible on screen while preventing Win32
                // WS_EX_LAYERED/ULW_ALPHA click-through inside the interactive pill bounds (#4685).
                g.CompositingMode = CompositingMode.SourceCopy;
                g.SmoothingMode = SmoothingMode.None;
                using (var path = VisualDesign.RoundRect(bounds.X, bounds.Y, bounds.Width, bounds.Height, Math.Max(0f, radius)))
                using (var brush = new SolidBrush(Color.FromArgb(1, 0, 0, 0))) {
                    g.FillPath(brush, path);
                }
            } finally {
                g.SmoothingMode = prevSmooth;
                g.CompositingMode = prevComp;
            }
        }

        // Pure flat precision surface: zero shadows, zero glows; pixel-snapped when settled.
        internal static void DrawPrecisionSurface(Graphics g, float x, float y, float w, float h, float r, Color fill, Color border, Color topRim, bool settled) {
            if (g == null || !IsFinite(x) || !IsFinite(y) || !IsFinite(w) || !IsFinite(h) || w < 4f || h < 4f) return;
            float sx = settled ? (float)Math.Round(x) : x;
            float sy = settled ? (float)Math.Round(y) : y;
            float sw = settled ? (float)Math.Round(w) : w;
            float sh = settled ? (float)Math.Round(h) : h;
            float safeR = IsFinite(r) ? r : 1f;
            float rr = Math.Max(1f, Math.Min(safeR, Math.Min(sw / 2f, sh / 2f)));

            if (fill.A > 0) {
                using (var path = VisualDesign.RoundRect(sx, sy, sw, sh, rr))
                using (var br = new SolidBrush(fill)) {
                    g.FillPath(br, path);
                }
            }
            if (border.A > 0 && sw > 2f && sh > 2f) {
                using (var bpath = VisualDesign.RoundRect(sx + 0.5f, sy + 0.5f, sw - 1f, sh - 1f, Math.Max(1f, rr - 0.5f)))
                using (var pen = new Pen(border, 1f)) {
                    g.DrawPath(pen, bpath);
                }
            }
            // Pure flat perimeter only: intentionally omit straight topRim highlight bars that appear as detached white stripes on capsules.
        }

        internal static void DrawFlatBolt(Graphics g, float cx, float cy, float size, Color color, float alphaScale = 1f) {
            if (g == null || !IsFinite(cx) || !IsFinite(cy) || !IsFinite(size) || size <= 1f) return;
            Color c = WithAlpha(color, alphaScale);
            if (c.A == 0) return;
            float k = size * 0.52f;
            PointF[] pts = {
                new PointF(cx + k * 0.16f, cy - k * 0.98f),
                new PointF(cx - k * 0.64f, cy + k * 0.08f),
                new PointF(cx - k * 0.06f, cy + k * 0.08f),
                new PointF(cx - k * 0.22f, cy + k * 0.98f),
                new PointF(cx + k * 0.64f, cy - k * 0.10f),
                new PointF(cx + k * 0.06f, cy - k * 0.10f)
            };
            using (var br = new SolidBrush(c)) g.FillPolygon(br, pts);
        }

        internal static void DrawFlatCheck(Graphics g, float cx, float cy, float radius, Color fillCol, Color strokeCol, float progress, float alphaScale = 1f) {
            if (g == null || !IsFinite(cx) || !IsFinite(cy) || !IsFinite(radius) || radius <= 1f) return;
            Color fc = WithAlpha(fillCol, alphaScale);
            Color sc = WithAlpha(strokeCol, alphaScale);
            if (fc.A == 0) return;
            using (var br = new SolidBrush(fc)) g.FillEllipse(br, cx - radius, cy - radius, radius * 2f, radius * 2f);
            float p = Clamp01(progress);
            if (p <= 0.02f) return;
            using (var pen = new Pen(sc, 1.65f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) {
                float x0 = cx - radius * 0.38f;
                float y0 = cy + radius * 0.04f;
                float p1 = Clamp01(p / 0.4f);
                float x1 = x0 + radius * 0.28f * p1;
                float y1 = y0 + radius * 0.28f * p1;
                g.DrawLine(pen, x0, y0, x1, y1);
                if (p > 0.4f) {
                    float p2 = Clamp01((p - 0.4f) / 0.6f);
                    float x2 = (cx - radius * 0.10f) + radius * 0.52f * p2;
                    float y2 = (cy + radius * 0.32f) - radius * 0.64f * p2;
                    g.DrawLine(pen, cx - radius * 0.10f, cy + radius * 0.32f, x2, y2);
                }
            }
        }

        internal static float DrawTagPill(Graphics g, float x, float cy, string text, Color bg, Color fg, float alphaScale = 1f) {
            if (g == null || String.IsNullOrEmpty(text) || !IsFinite(x) || !IsFinite(cy)) return 0f;
            float pw = Math.Max(26f, text.Length * 9.5f + 10f);
            float ph = 14f;
            var rect = new RectangleF(x, cy - ph / 2f, pw, ph);
            Color cBg = WithAlpha(bg, alphaScale);
            Color cFg = WithAlpha(fg, alphaScale);
            if (cBg.A > 0) CompactRenderer.Fill(g, rect, cBg, 4f);
            if (cFg.A > 0) CompactRenderer.DrawLabel(g, text, rect, 9.5f, true, cFg, StringAlignment.Center);
            return pw;
        }

        // Style A: Continuous flat bar + 4 inline motes strictly on track centerline.
        internal static void DrawFlatBarWithMotes(Graphics g, float x, float y, float w, float h, float pct, Color color, Color trackCol, bool showMotes, double nowMs, float intensity, float alphaScale = 1f) {
            if (g == null || !IsFinite(x) || !IsFinite(y) || !IsFinite(w) || !IsFinite(h) || h <= 0f) return;
            float sw = Math.Max(8f, w);
            float r = h / 2f;
            Color tCol = WithAlpha(trackCol, alphaScale);
            Color fCol = WithAlpha(color, alphaScale);
            if (tCol.A > 0) CompactRenderer.Fill(g, new RectangleF(x, y, sw, h), tCol, r);
            float safePct = IsFinite(pct) ? pct : 0f;
            float clampedPct = Math.Max(0f, Math.Min(100f, safePct));
            float fw = clampedPct > 0f ? Math.Max(h, sw * clampedPct / 100f) : 0f;
            if (fw > 0.5f && fCol.A > 0) CompactRenderer.Fill(g, new RectangleF(x, y, fw, h), fCol, r);

            float safeIntensity = Clamp01(intensity);
            double safeNowMs = IsFinite(nowMs) ? nowMs : 0.0;
            if (showMotes && safeIntensity > 0.05f && sw - fw >= 10f) {
                double tSec = safeNowMs * 0.001;
                float rightSpace = sw - fw;
                float midY = y + h / 2f;
                for (int i = 0; i < MotePhases.Length; i++) {
                    double phase = (tSec * MoteSpeeds[i] + MotePhases[i]) % 1.0;
                    if (phase < 0.0) phase += 1.0;
                    float u = (float)phase;
                    float ease = EaseInOutSine(u);
                    float px = (x + sw - 1.5f) - ease * rightSpace;
                    float env = (float)Math.Sin(u * Math.PI);
                    Color mc = WithAlpha(color, alphaScale * safeIntensity * env * 0.88f);
                    if (mc.A > 0) {
                        float rad = MoteRadii[i];
                        using (var br = new SolidBrush(mc)) g.FillEllipse(br, px - rad, midY - rad, rad * 2f, rad * 2f);
                    }
                }
            }
        }

        // Style B: Continuous-width precision ticks + C-infinity cosine pulse + 2x2 pixel motes.
        internal static void DrawPrecisionTicks(Graphics g, float x, float y, float w, float h, float pct, int count, Color color, Color trackCol, bool showMotes, double nowMs, float intensity, float alphaScale = 1f) {
            if (g == null || count <= 0 || !IsFinite(x) || !IsFinite(y) || !IsFinite(w) || !IsFinite(h) || h <= 0f) return;
            float sw = Math.Max(12f, w);
            float gap = 2f;
            float cellW = Math.Max(1.6f, (sw - gap * (count - 1)) / count);
            float safePct = IsFinite(pct) ? pct : 0f;
            int lit = Math.Max(0, Math.Min(count, (int)Math.Round(Math.Max(0f, Math.Min(100f, safePct)) / 100f * count)));
            int activeCell = Math.Min(count - 1, lit);
            double safeNowMs = IsFinite(nowMs) ? nowMs : 0.0;
            float safeIntensity = Clamp01(intensity);
            float pulse = 0.28f + 0.72f * SmoothWave01(safeNowMs * 0.0052);

            for (int i = 0; i < count; i++) {
                float cx = x + i * (cellW + gap);
                Color cellCol;
                if (i < lit) cellCol = WithAlpha(color, alphaScale);
                else if (showMotes && i == activeCell) cellCol = WithAlpha(color, alphaScale * pulse * safeIntensity);
                else cellCol = WithAlpha(trackCol, alphaScale);
                if (cellCol.A > 0) {
                    using (var br = new SolidBrush(cellCol)) g.FillRectangle(br, cx, y, cellW, h);
                }
            }

            if (showMotes && safeIntensity > 0.05f && lit < count) {
                float targetX = x + lit * (cellW + gap) + cellW / 2f;
                float endX = x + sw;
                float span = Math.Max(10f, endX - targetX);
                double tSec = safeNowMs * 0.001;
                float midY = y + h / 2f - 1f;
                for (int i = 0; i < 3; i++) {
                    double phase = (tSec * (MoteSpeeds[i] * 1.04) + i * 0.333) % 1.0;
                    if (phase < 0.0) phase += 1.0;
                    float u = (float)phase;
                    float ease = EaseInOutSine(u);
                    float px = endX - ease * span;
                    float env = (float)Math.Sin(u * Math.PI);
                    Color mc = WithAlpha(color, alphaScale * safeIntensity * env * 0.90f);
                    if (mc.A > 0) {
                        using (var br = new SolidBrush(mc)) g.FillRectangle(br, px - 1f, midY, 2f, 2f);
                    }
                }
            }
        }

        // Style C: 1.8px precision circular ring + 3 orbiting motes along ring arc.
        internal static void DrawPrecisionRing(Graphics g, float cx, float cy, float r, float pct, Color color, Color trackCol, bool showMotes, double nowMs, float intensity, float alphaScale = 1f) {
            if (g == null || !IsFinite(cx) || !IsFinite(cy) || !IsFinite(r) || r <= 2f) return;
            var rect = new RectangleF(cx - r, cy - r, r * 2f, r * 2f);
            Color tCol = WithAlpha(trackCol, alphaScale);
            if (tCol.A > 0) {
                using (var tp = new Pen(tCol, 1.8f)) g.DrawEllipse(tp, rect);
            }
            float safePct = IsFinite(pct) ? pct : 0f;
            float clampedPct = Math.Max(0f, Math.Min(100f, safePct));
            Color fCol = WithAlpha(color, alphaScale);
            if (clampedPct > 0.5f && fCol.A > 0) {
                float sweep = 360f * clampedPct / 100f;
                using (var ap = new Pen(fCol, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                    g.DrawArc(ap, rect, -90f, sweep);
                }
            }
            float safeIntensity = Clamp01(intensity);
            double safeNowMs = IsFinite(nowMs) ? nowMs : 0.0;
            if (showMotes && safeIntensity > 0.05f && clampedPct < 100f) {
                double tSec = safeNowMs * 0.001;
                double startA = -Math.PI / 2.0;
                double remAngle = Math.PI * 2.0 * (1.0 - clampedPct / 100.0);
                for (int i = 0; i < 3; i++) {
                    double phase = (tSec * (0.72 + i * 0.10) + i * 0.333) % 1.0;
                    if (phase < 0.0) phase += 1.0;
                    float u = (float)phase;
                    double a = startA + Math.PI * 2.0 - EaseInOutSine(u) * (remAngle + 0.22);
                    float env = (float)Math.Sin(u * Math.PI);
                    Color mc = WithAlpha(color, alphaScale * safeIntensity * env * 0.88f);
                    if (mc.A > 0) {
                        float mx = cx + (float)(Math.Cos(a) * r);
                        float my = cy + (float)(Math.Sin(a) * r);
                        using (var br = new SolidBrush(mc)) g.FillEllipse(br, mx - 1.25f, my - 1.25f, 2.5f, 2.5f);
                    }
                }
            }
        }

        internal static void DrawMonospaceLabel(Graphics g, string text, RectangleF rect, float size, bool bold, Color color, StringAlignment align, StringTrimming trimming = StringTrimming.EllipsisCharacter) {
            if (g == null || String.IsNullOrEmpty(text) || color.A == 0 || !IsFinite(size) || size <= 0f
                || !IsFinite(rect.X) || !IsFinite(rect.Y) || !IsFinite(rect.Width) || !IsFinite(rect.Height)
                || rect.Width <= 1f || rect.Height <= 1f) return;
            using (var font = new Font("Consolas", size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(color))
            using (var fmt = new StringFormat(StringFormatFlags.NoWrap) { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = trimming }) {
                g.DrawString(text, font, brush, rect, fmt);
            }
        }

        internal static string ShortenName(string name) {
            if (String.IsNullOrWhiteSpace(name)) return "外设";
            string trimmed = name.Trim();
            if (trimmed.Length <= 11) return trimmed;
            int len = 10;
            if (Char.IsHighSurrogate(trimmed[len - 1])) len--;
            return trimmed.Substring(0, len) + "…";
        }

        // Supporter+ (Rank >= 1): gentle cosine-breathing soft pulse halo during charging.
        internal static void DrawSupporterChargePulse(Graphics g, RectangleF rect, double nowMs, Color chargeColor, float alphaScale = 1f) {
            if (g == null || VisualDesign.HighContrast || rect.Width <= 2f || rect.Height <= 2f) return;
            double safeMs = IsFinite(nowMs) ? nowMs : 0.0;
            float wave = SmoothWave01(safeMs * 0.0042);
            Color pulseCol = WithAlpha(Color.FromArgb(72, chargeColor), alphaScale * (0.35f + 0.65f * wave));
            if (pulseCol.A <= 2) return;
            var outer = RectangleF.Inflate(rect, 1.5f + wave * 1.4f, 1.5f + wave * 1.4f);
            float rad = Math.Min(outer.Width, outer.Height) / 2f;
            using (var path = VisualDesign.RoundRect(outer.X, outer.Y, outer.Width, outer.Height, rad))
            using (var pen = new Pen(pulseCol, 1.25f)) {
                g.DrawPath(pen, path);
            }
        }

        // Founder exclusive (Rank >= 3, vivid mode): 18K obsidian-gold stardust full-charge celebration burst.
        internal static void DrawFounderGoldFireworks(Graphics g, float cx, float cy, float radius, float progress, float alphaScale = 1f) {
            if (g == null || VisualDesign.HighContrast || !IsFinite(cx) || !IsFinite(cy) || !IsFinite(radius) || radius <= 2f) return;
            float p = Clamp01(progress);
            float env = (float)Math.Sin(Math.PI * p);
            if (env <= 0.02f) return;
            float spread = EaseOutCubic(p);
            Color[] goldShades = {
                Color.FromArgb(255, 245, 200),
                Color.FromArgb(245, 190, 66),
                Color.FromArgb(217, 146, 26)
            };
            const int sparkCount = 8;
            for (int i = 0; i < sparkCount; i++) {
                double angle = (i / (double)sparkCount) * Math.PI * 2.0 - Math.PI / 4.0;
                float dist = radius * (0.45f + 0.85f * spread);
                float sx = cx + (float)(Math.Cos(angle) * dist);
                float sy = cy + (float)(Math.Sin(angle) * dist);
                Color col = WithAlpha(goldShades[i % goldShades.Length], alphaScale * env * 0.92f);
                if (col.A <= 2) continue;
                if ((i & 1) == 0) {
                    float arm = 2.0f * (1f - p * 0.45f);
                    using (var pen = new Pen(col, 1.15f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        g.DrawLine(pen, sx - arm, sy, sx + arm, sy);
                        g.DrawLine(pen, sx, sy - arm, sx, sy + arm);
                    }
                } else {
                    float dot = 1.6f * (1f - p * 0.40f);
                    using (var br = new SolidBrush(col)) {
                        g.FillEllipse(br, sx - dot, sy - dot, dot * 2f, dot * 2f);
                    }
                }
            }
        }
    }

    // Event-driven 60fps micro-animation state machine for TaskbarBatteryOverlay and ControlCenter live preview.
    // Advances strictly while IsAnimating == true; callers stop their 16ms Timer immediately once settled (0% idle CPU).
    internal sealed class MicroAnimationController {
        readonly List<MicroAnimSlot> slots = new List<MicroAnimSlot>();
        MicroAnimEventType activeEvent = MicroAnimEventType.None;
        string activeTargetId;
        double activeStartMs;
        double activeDurationMs;
        float pillWidthCur;
        float targetPillWidth;
        float pillWidthVel;
        bool initialized;

        internal IList<MicroAnimSlot> Slots { get { return slots; } }
        internal MicroAnimEventType ActiveEvent { get { return activeEvent; } }
        internal string ActiveTargetId { get { return activeTargetId; } }
        internal float CurrentPillWidth { get { return pillWidthCur; } }
        internal float PillWidthVelocity { get { return pillWidthVel; } }

        internal bool IsAnimating {
            get {
                if (activeEvent != MicroAnimEventType.None) return true;
                if (MicroAnimationEngine.IsFinite(pillWidthVel) && Math.Abs(pillWidthVel) >= 0.05f) return true;
                if (initialized && MicroAnimationEngine.IsFinite(pillWidthCur) && MicroAnimationEngine.IsFinite(targetPillWidth) && Math.Abs(pillWidthCur - targetPillWidth) >= 0.5f) return true;
                for (int i = 0; i < slots.Count; i++) {
                    var s = slots[i];
                    if (s == null) continue;
                    float targetW = s.Present ? 1f : 0f;
                    if (!MicroAnimationEngine.IsFinite(s.Weight) || !MicroAnimationEngine.IsFinite(s.WeightVel) || Math.Abs(s.Weight - targetW) >= 0.005f || Math.Abs(s.WeightVel) >= 0.01f) return true;
                    if (!MicroAnimationEngine.IsFinite(s.Alpha) || Math.Abs(s.Alpha - targetW) >= 0.01f || (MicroAnimationEngine.IsFinite(s.Pulse) && s.Pulse > 0.01f)) return true;
                }
                return false;
            }
        }

        internal void ResetImmediate(IList<TaskbarOverlayRenderer.Item> items, string style, bool showIcons, string layoutMode = "standard", string earbudsMode = "inline") {
            slots.Clear();
            activeEvent = MicroAnimEventType.None;
            activeTargetId = null;
            if (items != null) {
                for (int i = 0; i < items.Count; i++) {
                    var it = items[i];
                    if (it == null) continue;
                    slots.Add(new MicroAnimSlot {
                        Id = it.Id ?? ("dev-" + i),
                        Name = it.Name ?? "外设",
                        ShortName = MicroAnimationEngine.ShortenName(it.Name),
                        Kind = it.Kind ?? "device",
                        Percent = it.Percent,
                        Fresh = it.Fresh,
                        Charging = it.Charging,
                        WiredCharging = it.WiredCharging,
                        Low = it.Low,
                        WarningThreshold = it.WarningThreshold,
                        CriticalThreshold = it.CriticalThreshold,
                        Buds = it.Buds,
                        IsMonitor = it.IsMonitor,
                        ValueText = it.ValueText,
                        Present = true,
                        Weight = 1f,
                        WeightVel = 0f,
                        Alpha = 1f,
                        Pulse = 0f
                    });
                }
            }
            pillWidthCur = MicroAnimationEngine.ComputeContinuousPillWidth(slots, style, showIcons, layoutMode, earbudsMode);
            targetPillWidth = pillWidthCur;
            pillWidthVel = 0f;
            initialized = slots.Count > 0;
        }

        internal void SyncItems(IList<TaskbarOverlayRenderer.Item> items, string style, bool showIcons, bool animate, double nowMs, string firstAdaptedId = null, string layoutMode = "standard", string earbudsMode = "inline") {
            if (!initialized || !animate) {
                bool hadEmptyStartup = !initialized && (items == null || items.Count == 0);
                ResetImmediate(items, style, showIcons, layoutMode, earbudsMode);
                if (!hadEmptyStartup && animate && initialized && !String.IsNullOrEmpty(firstAdaptedId)) {
                    TriggerEvent(MicroAnimEventType.FirstAdapt, firstAdaptedId, nowMs);
                }
                return;
            }
            var incomingById = new Dictionary<string, TaskbarOverlayRenderer.Item>(StringComparer.Ordinal);
            if (items != null) {
                for (int i = 0; i < items.Count; i++) {
                    var it = items[i];
                    if (it == null) continue;
                    string id = it.Id ?? ("dev-" + i);
                    incomingById[id] = it;
                }
            }

            // Mark disconnected slots present=false (they smoothly shrink to weight=0 without popping)
            for (int i = 0; i < slots.Count; i++) {
                var s = slots[i];
                if (s == null) continue;
                TaskbarOverlayRenderer.Item next;
                if (!incomingById.TryGetValue(s.Id, out next)) {
                    s.Present = false;
                } else {
                    bool wasFresh = s.Fresh;
                    bool wasCharging = s.Fresh && s.Charging;
                    int? prevPct = s.Percent;
                    bool nowCharging = next.Fresh && next.Charging;
                    if (!s.Present || (!wasFresh && prevPct.HasValue && next.Fresh)) s.Pulse = 1f;
                    s.Present = true;
                    s.Name = next.Name ?? s.Name;
                    s.ShortName = MicroAnimationEngine.ShortenName(s.Name);
                    s.Kind = next.Kind ?? s.Kind;
                    s.Percent = next.Percent;
                    s.Fresh = next.Fresh;
                    s.Charging = next.Charging;
                    s.WiredCharging = next.WiredCharging;
                    s.Low = next.Low;
                    s.WarningThreshold = next.WarningThreshold;
                    s.CriticalThreshold = next.CriticalThreshold;
                    s.Buds = next.Buds;
                    s.IsMonitor = next.IsMonitor;
                    s.ValueText = next.ValueText;

                    if (nowCharging && !wasCharging) {
                        TriggerEvent(MicroAnimEventType.Charge, s.Id, nowMs);
                    } else if (nowCharging && next.Percent == 100 && (!prevPct.HasValue || prevPct.Value < 100)) {
                        TriggerEvent(MicroAnimEventType.FullCharge, s.Id, nowMs);
                    }
                }
            }

            // Append newly arrived devices starting from tiny weight for critically damped expand
            if (items != null) {
                for (int i = 0; i < items.Count; i++) {
                    var it = items[i];
                    if (it == null) continue;
                    string id = it.Id ?? ("dev-" + i);
                    bool exists = false;
                    for (int j = 0; j < slots.Count; j++) {
                        if (slots[j] != null && slots[j].Id == id) { exists = true; break; }
                    }
                    if (!exists) {
                        slots.Add(new MicroAnimSlot {
                            Id = id,
                            Name = it.Name ?? "外设",
                            ShortName = MicroAnimationEngine.ShortenName(it.Name),
                            Kind = it.Kind ?? "device",
                            Percent = it.Percent,
                            Fresh = it.Fresh,
                            Charging = it.Charging,
                            WiredCharging = it.WiredCharging,
                            Low = it.Low,
                            WarningThreshold = it.WarningThreshold,
                            CriticalThreshold = it.CriticalThreshold,
                            Buds = it.Buds,
                            IsMonitor = it.IsMonitor,
                            ValueText = it.ValueText,
                            Present = true,
                            Weight = 0.001f,
                            WeightVel = 0f,
                            Alpha = 0f,
                            Pulse = 1f
                        });
                        if (String.Equals(id, firstAdaptedId, StringComparison.Ordinal)) {
                            TriggerEvent(MicroAnimEventType.FirstAdapt, id, nowMs);
                        }
                    }
                }
            }
            targetPillWidth = MicroAnimationEngine.ComputeContinuousPillWidth(slots, style, showIcons, layoutMode, earbudsMode);
        }

        internal void TriggerEvent(MicroAnimEventType type, string targetId, double nowMs) {
            if (type == MicroAnimEventType.None || String.IsNullOrEmpty(targetId)) return;
            activeEvent = type;
            activeTargetId = targetId;
            activeStartMs = MicroAnimationEngine.IsFinite(nowMs) ? nowMs : 0.0;
            activeDurationMs = type == MicroAnimEventType.Charge ? 2800.0 : 2500.0;
        }

        internal void Step(float dtSeconds, double nowMs, string style, bool showIcons, out float spotProgress, out float eventT, string layoutMode = "standard", string earbudsMode = "inline") {
            float dt = MicroAnimationEngine.IsFinite(dtSeconds) ? Math.Max(0.001f, Math.Min(0.032f, dtSeconds)) : 0.016f;
            float smoothTime = MicroAnimationEngine.SmoothTimeForStyle(style);
            spotProgress = 0f;
            eventT = 0f;

            if (activeEvent != MicroAnimEventType.None) {
                double elapsed = nowMs - activeStartMs;
                if (!MicroAnimationEngine.IsFinite(nowMs) || !MicroAnimationEngine.IsFinite(elapsed) || elapsed < 0.0 || elapsed >= activeDurationMs) {
                    activeEvent = MicroAnimEventType.None;
                    activeTargetId = null;
                } else {
                    eventT = MicroAnimationEngine.Clamp01((float)(elapsed / Math.Max(1.0, activeDurationMs)));
                    if (eventT < 0.17f) spotProgress = MicroAnimationEngine.EaseInOutSine(eventT / 0.17f);
                    else if (eventT < 0.79f) spotProgress = 1f;
                    else spotProgress = MicroAnimationEngine.EaseInOutSine(1f - (eventT - 0.79f) / 0.21f);
                }
            }

            float alphaDecay = (float)(1.0 - Math.Exp(-dt * 7.5));
            for (int i = slots.Count - 1; i >= 0; i--) {
                var s = slots[i];
                if (s == null) {
                    slots.RemoveAt(i);
                    continue;
                }
                float targetW = s.Present ? 1f : 0f;
                s.Weight = MicroAnimationEngine.Clamp01(MicroAnimationEngine.SmoothDamp(s.Weight, targetW, ref s.WeightVel, smoothTime, dt));
                float curAlpha = MicroAnimationEngine.IsFinite(s.Alpha) ? s.Alpha : targetW;
                s.Alpha = MicroAnimationEngine.Clamp01(curAlpha + (targetW - curAlpha) * alphaDecay);
                float curPulse = MicroAnimationEngine.IsFinite(s.Pulse) ? s.Pulse : 0f;
                s.Pulse = Math.Max(0f, curPulse - dt * 0.72f);
                if (!s.Present && s.Weight <= 0.002f && s.Alpha <= 0.01f) {
                    if (String.Equals(s.Id, activeTargetId, StringComparison.Ordinal)) {
                        activeEvent = MicroAnimEventType.None;
                        activeTargetId = null;
                        spotProgress = 0f;
                        eventT = 0f;
                    }
                    slots.RemoveAt(i);
                }
            }

            float normalW = MicroAnimationEngine.ComputeContinuousPillWidth(slots, style, showIcons, layoutMode, earbudsMode);
            targetPillWidth = normalW;
            float spotW = activeEvent == MicroAnimEventType.FirstAdapt ? 236f : (activeEvent == MicroAnimEventType.FullCharge ? 210f : 216f);
            float targetW2 = activeEvent != MicroAnimEventType.None ? normalW + (spotW - normalW) * spotProgress : normalW;
            if (!MicroAnimationEngine.IsFinite(pillWidthCur) || pillWidthCur <= 0f) pillWidthCur = targetW2;
            pillWidthCur = MicroAnimationEngine.SmoothDamp(pillWidthCur, targetW2, ref pillWidthVel, smoothTime, dt);
            if (activeEvent == MicroAnimEventType.None && Math.Abs(pillWidthCur - normalW) < 0.4f && Math.Abs(pillWidthVel) < 1.0f) {
                pillWidthCur = normalW;
                pillWidthVel = 0f;
            }
        }

        static void DrawStackedTwsBudRow(Graphics g, string text, bool charging, RectangleF rowRect, Color textColor, Color boltColor) {
            if (!charging) {
                CompactRenderer.DrawLabel(g, text, rowRect, 9.2f, true, textColor, StringAlignment.Center, StringTrimming.None);
                return;
            }
            const float boltSize = 8.5f;
            const float gap = 1.5f;
            float measuredTextW = CompactRenderer.MeasureSingleLineWidth(g, text, 9.2f, true);
            float maxTextW = Math.Max(14f, rowRect.Width - boltSize - gap);
            float textW = Math.Min(maxTextW, measuredTextW + 2f);
            float totalW = textW + gap + boltSize;
            float startX = rowRect.X + Math.Max(0f, (rowRect.Width - totalW) / 2f);
            CompactRenderer.DrawLabel(g, text, new RectangleF(startX, rowRect.Y, textW, rowRect.Height), 9.2f, true, textColor, StringAlignment.Near, StringTrimming.None);
            float boltX = startX + textW + gap;
            float boltY = rowRect.Y + (rowRect.Height - boltSize) / 2f;
            VectorIconRegistry.Draw(g, "bolt", new RectangleF(boltX, boltY, boltSize, boltSize), boltColor, IconRenderMode.Outline);
        }

        internal void PaintHorizontalTaskbarPill(
            Graphics g,
            RectangleF bounds,
            string style,
            string semanticMode,
            bool showIcons,
            BackdropSample backdrop,
            string surfaceMode,
            int opacityPercent,
            double nowMs,
            float spotP,
            float eventT,
            string customBgHex = null,
            string customTextHex = null,
            string layoutMode = "standard",
            string earbudsMode = "inline",
            string offlineDisplayMode = "sleep_label",
            bool? useStudioShell = null) {
            if (g == null || !MicroAnimationEngine.IsFinite(bounds.X) || !MicroAnimationEngine.IsFinite(bounds.Y)
                || !MicroAnimationEngine.IsFinite(bounds.Width) || !MicroAnimationEngine.IsFinite(bounds.Height)
                || bounds.Width <= 0f || bounds.Height <= 0f) return;
            spotP = MicroAnimationEngine.Clamp01(spotP);
            eventT = MicroAnimationEngine.Clamp01(eventT);
            if (!MicroAnimationEngine.IsFinite(nowMs)) nowMs = 0.0;
            string s = MicroAnimationEngine.NormalizeStyle(style);
            string semMode = MicroAnimationEngine.NormalizeSemanticMode(semanticMode);
            var curPref = AtkBattery.DeviceSettings.Current;
            var curBadge = curPref != null ? AtkBattery.SupporterBadgeVerifier.ResolveActive(curPref) : null;
            string effVisualMode = VisualTactilePolicy.ResolveEffectiveMode(curPref, curBadge, true);
            bool allowVividParticles = effVisualMode == VisualTactilePolicy.ModeVivid && VisualTactilePolicy.CanUseChargingParticles(curBadge, true);
            bool allowSupporterPulse = effVisualMode != VisualTactilePolicy.ModeMinimal && VisualTactilePolicy.CanUseChargingPulse(curBadge, true);
            bool allowFounderFireworks = effVisualMode == VisualTactilePolicy.ModeVivid && VisualTactilePolicy.CanUseFounderFullChargeFireworks(curBadge, true);
            SurfaceBlendColors blend = BackdropColorSampler.ComputeBlendedPlate(backdrop, surfaceMode, opacityPercent, VisualDesign.HighContrast, customBgHex);
            bool effStudioShell = useStudioShell.HasValue ? useStudioShell.Value : (curPref == null || curPref.TaskbarOverlay == null || curPref.TaskbarOverlay.UseStudioShell);
            bool shell = UiV2Assets.Shared.TryDrawShell(g, bounds, s == "ring" ? "rings" : "bar",
                false, curBadge, surfaceMode, opacityPercent, customBgHex, customTextHex, effStudioShell);
            bool darkInk = !shell && blend.DarkInk;
            var pal = MicroAnimPalette.For(!darkInk);
            Color chInk = MicroAnimationEngine.ChargeInk(pal, semMode, !darkInk);
            Color customFg = Color.Empty;
            bool hasCustomFg = !VisualDesign.HighContrast && BackdropColorSampler.TryParseHexColor(customTextHex, out customFg);

            bool settled = !IsAnimating && spotP <= 0.001f;
            float rad = MicroAnimationEngine.PillRadiusForStyle(s);
            Color targetBorder = activeEvent == MicroAnimEventType.FirstAdapt
                ? pal.NewBorder
                : (semMode == "mono" ? pal.MonoBorder : pal.ChargeBorder);
            Color baseBorder = blend.PlateBorder;
            Color pillBorder = activeEvent != MicroAnimEventType.None && baseBorder.A > 0
                ? MicroAnimationEngine.LerpColor(baseBorder, targetBorder, spotP)
                : baseBorder;

            if (!shell && blend.PlateFill.A == 0)
                MicroAnimationEngine.PaintTransparentHitBacking(g, bounds, rad);
            if (!shell)
                MicroAnimationEngine.DrawPrecisionSurface(g, bounds.X, bounds.Y, bounds.Width, bounds.Height, rad, blend.PlateFill, pillBorder, blend.TopRim, settled);
            else if (activeEvent != MicroAnimEventType.None && spotP > 0f)
                CompactRenderer.Outline(g, bounds, MicroAnimationEngine.WithAlpha(targetBorder, spotP), 1f);

            if (slots.Count == 0) {
                Color emptyFg = hasCustomFg ? MicroAnimationEngine.WithAlpha(customFg, 0.72f) : pal.Muted;
                CompactRenderer.DrawLabel(g, "外设 —", new RectangleF(bounds.X + 4f, bounds.Y, Math.Max(8f, bounds.Width - 8f), bounds.Height), 11.5f, false, emptyFg, StringAlignment.Center);
                return;
            }

            var stClip = g.Save();
            try {
                using (var clipPath = VisualDesign.RoundRect(bounds.X + 1f, bounds.Y + 1f, Math.Max(2f, bounds.Width - 2f), Math.Max(2f, bounds.Height - 2f), Math.Max(1f, rad - 1f))) {
                    g.SetClip(clipPath, CombineMode.Intersect);
                }

                float normalLayerAlpha = MicroAnimationEngine.EaseInOutSine(MicroAnimationEngine.Clamp01(1f - spotP * 1.55f));
                float spotLayerAlpha = MicroAnimationEngine.EaseInOutSine(MicroAnimationEngine.Clamp01((spotP - 0.26f) / 0.56f));
                float normalSlideY = (1f - normalLayerAlpha) * 2.5f;
                float spotSlideY = (1f - spotLayerAlpha) * -2.5f;

                bool isStacked = String.Equals(layoutMode, "stacked", StringComparison.OrdinalIgnoreCase);
                bool isRingCompact = String.Equals(layoutMode, "ring_compact", StringComparison.OrdinalIgnoreCase);
                float itemBaseW = isRingCompact ? 28f
                    : (isStacked ? 34f
                    : (showIcons
                        ? (s == "ring" ? 66f : (s == "matrix" ? 72f : 68f))
                        : (s == "matrix" ? 50f : 48f)));
                float hGap = isRingCompact ? 3f : (isStacked ? 4f : 6f);
                float padX = isRingCompact ? 5f : (isStacked ? 6f : (s == "ring" ? 11f : 9f));

                // LAYER A: Normal multi-device strip (zero font-scale jitter, continuous gap weighting)
                if (normalLayerAlpha > 0.005f) {
                    var activeSlots = new List<MicroAnimSlot>();
                    for (int i = 0; i < slots.Count; i++) {
                        if (slots[i] != null && MicroAnimationEngine.IsFinite(slots[i].Weight) && slots[i].Weight > 0.002f) activeSlots.Add(slots[i]);
                    }
                    float cursorX = bounds.X + padX;
                    float cy = bounds.Y + bounds.Height / 2f + normalSlideY;
                    float topY = bounds.Y + normalSlideY;

                    string ebMode = AtkBattery.TaskbarOverlaySettings.NormalizeEarbudsDisplayMode(earbudsMode);
                    for (int i = 0; i < activeSlots.Count; i++) {
                        var d = activeSlots[i];
                        bool isTwsDual = !isRingCompact && !isStacked && d.Fresh && d.Kind == "earbuds" && d.Buds != null && d.Buds.HasAnyReading && ebMode != "lowest";
                        float curItemBaseW = (isTwsDual && ebMode == "inline") ? Math.Max(itemBaseW, showIcons ? 84f : 66f) : itemBaseW;
                        if (d.IsMonitor || TaskbarOverlayRenderer.IsNetworkMonitor(d.Id)) {
                            curItemBaseW = TaskbarOverlayRenderer.MonitorItemWidth(d.Id, itemBaseW, showIcons, isStacked, isRingCompact);
                        }
                        float slotW = d.Weight * curItemBaseW;
                        float slotAlpha = MicroAnimationEngine.Clamp01(d.Alpha * normalLayerAlpha * Math.Min(1f, d.Weight * 1.45f));
                        var sem = MicroAnimationEngine.ResolveSemantics(d.Percent, d.Fresh, d.Charging, semMode, pal, !darkInk, d.WarningThreshold, d.CriticalThreshold);
                        bool isCharging = d.Fresh && d.Charging;
                        bool isSleeping = !d.Fresh;
                        bool showDimmedPercent = isSleeping
                            && String.Equals(AtkBattery.TaskbarOverlaySettings.NormalizeOfflineDisplayMode(offlineDisplayMode), "dimmed_percent", StringComparison.Ordinal)
                            && d.Percent.HasValue;
                        if (hasCustomFg) {
                            sem.Text = isSleeping ? MicroAnimationEngine.WithAlpha(customFg, showDimmedPercent ? 0.46f : 0.58f) : customFg;
                            sem.Icon = isSleeping ? MicroAnimationEngine.WithAlpha(customFg, showDimmedPercent ? 0.46f : 0.58f) : customFg;
                        } else if (showDimmedPercent && !VisualDesign.HighContrast) {
                            sem.Text = MicroAnimationEngine.WithAlpha(pal.Muted, darkInk ? 0.72f : 0.76f);
                            sem.Icon = MicroAnimationEngine.WithAlpha(pal.Muted, darkInk ? 0.68f : 0.72f);
                        }
                        if (showDimmedPercent && !VisualDesign.HighContrast) {
                            sem.Gauge = MicroAnimationEngine.WithAlpha(pal.Muted, darkInk ? 0.42f : 0.48f);
                        }
                        string pctStr = isSleeping ? (showDimmedPercent ? (d.Percent.Value + "%") : "休眠") : (d.Percent.HasValue ? (d.Percent.Value + "%") : "--");
                        float labelFontSize = (isSleeping && !showDimmedPercent) ? 10.5f : 11.5f;
                        int gaugePct = isSleeping ? (showDimmedPercent ? d.Percent.Value : 0) : (d.Percent ?? 0);

                        if (d.Pulse > 0.02f) {
                            float pulseEnv = (float)Math.Sin(MicroAnimationEngine.Clamp01(d.Pulse) * Math.PI);
                            RectangleF pulseRect = new RectangleF(cursorX, topY + 3f, Math.Max(4f, slotW), Math.Max(4f, bounds.Height - 6f));
                            float pulseRad = Math.Max(2f, rad - 2f);
                            Color pCol = MicroAnimationEngine.WithAlpha(Color.FromArgb(darkInk ? 36 : 44, sem.Gauge), pulseEnv * normalLayerAlpha);
                            CompactRenderer.Fill(g, pulseRect, pCol, pulseRad);
                            Color pBorder = MicroAnimationEngine.WithAlpha(Color.FromArgb(darkInk ? 115 : 130, sem.Gauge), pulseEnv * normalLayerAlpha);
                            if (pBorder.A > 0) {
                                using (var path = VisualDesign.RoundRect(pulseRect.X, pulseRect.Y, pulseRect.Width, pulseRect.Height, pulseRad))
                                using (var pen = new Pen(pBorder, 1f)) {
                                    g.DrawPath(pen, path);
                                }
                            }
                        }

                        if (d.IsMonitor) {
                            Color mValFg = hasCustomFg ? customFg : pal.Foreground;
                            Color mLblFg = hasCustomFg ? MicroAnimationEngine.WithAlpha(customFg, 0.72f) : pal.Muted;
                            if (isRingCompact) {
                                string shortV = TaskbarOverlayRenderer.MonitorValueCompact(d.ValueText);
                                float shortFont = shortV.Length >= 9 ? 6.2f : (shortV.Length >= 6 ? 6.8f : (shortV.Length >= 5 ? 7.2f : 8.4f));
                                CompactRenderer.DrawLabel(g, shortV, new RectangleF(cursorX, topY, curItemBaseW, bounds.Height), shortFont, true, MicroAnimationEngine.WithAlpha(mValFg, slotAlpha), StringAlignment.Center, StringTrimming.None);
                            } else if (isStacked) {
                                CompactRenderer.DrawLabel(g, d.Name ?? "", new RectangleF(cursorX, topY + 1.5f, curItemBaseW, 11.5f), 7.2f, false, MicroAnimationEngine.WithAlpha(mLblFg, slotAlpha), StringAlignment.Center, StringTrimming.None);
                                string stackedVal = TaskbarOverlayRenderer.MonitorValueCompact(d.ValueText);
                                float stackedFont = stackedVal.Length >= 9 ? 6.6f : (stackedVal.Length >= 6 ? 7.4f : 8.4f);
                                CompactRenderer.DrawLabel(g, stackedVal, new RectangleF(cursorX, topY + 13.5f, curItemBaseW, 13f), stackedFont, true, MicroAnimationEngine.WithAlpha(mValFg, slotAlpha), StringAlignment.Center, StringTrimming.None);
                            } else {
                                TaskbarOverlayRenderer.PaintMonitorStandard(
                                    g, d.Name, d.ValueText,
                                    new RectangleF(cursorX, topY, curItemBaseW, bounds.Height),
                                    MicroAnimationEngine.WithAlpha(mLblFg, slotAlpha),
                                    MicroAnimationEngine.WithAlpha(mValFg, slotAlpha),
                                    MicroAnimationEngine.WithAlpha(blend.ScrimColor, slotAlpha),
                                    blend.NeedsTextScrim);
                            }
                        } else if (isTwsDual) {
                            // Contract B: TWS dual earbud readout (inline L80 R75 or stacked two-row L / R, dimming in-case/offline buds).
                            float tx = cursorX;
                            float tw = curItemBaseW;
                            if (showIcons) {
                                CompactRenderer.DrawDeviceIcon(g, d.Id, "earbuds", new RectangleF(cursorX + 1.5f, topY + 7f, 14f, 14f), MicroAnimationEngine.WithAlpha(sem.Icon, slotAlpha), isSleeping, true);
                                tx = cursorX + 18f;
                                tw = Math.Max(34f, curItemBaseW - 19f);
                            }
                            var buds = d.Buds;
                            bool leftActive = buds.Left.HasValue && !buds.LeftInCase;
                            bool rightActive = buds.Right.HasValue && !buds.RightInCase;
                            Color leftCol = !leftActive ? pal.Muted : (buds.LeftCharging ? chInk : (hasCustomFg ? customFg : MicroAnimationEngine.ResolveSemantics(buds.Left, true, false, semMode, pal, !darkInk, d.WarningThreshold, d.CriticalThreshold).Text));
                            Color rightCol = !rightActive ? pal.Muted : (buds.RightCharging ? chInk : (hasCustomFg ? customFg : MicroAnimationEngine.ResolveSemantics(buds.Right, true, false, semMode, pal, !darkInk, d.WarningThreshold, d.CriticalThreshold).Text));
                            string lTxt = "L" + (buds.Left.HasValue ? buds.Left.Value.ToString() : "—");
                            string rTxt = "R" + (buds.Right.HasValue ? buds.Right.Value.ToString() : "—");
                            if (ebMode == "stacked") {
                                DrawStackedTwsBudRow(g, lTxt, buds.LeftCharging, new RectangleF(tx, topY + 1.5f, tw, 12.5f), MicroAnimationEngine.WithAlpha(leftCol, slotAlpha), MicroAnimationEngine.WithAlpha(chInk, slotAlpha));
                                DrawStackedTwsBudRow(g, rTxt, buds.RightCharging, new RectangleF(tx, topY + 13.5f, tw, 12.5f), MicroAnimationEngine.WithAlpha(rightCol, slotAlpha), MicroAnimationEngine.WithAlpha(chInk, slotAlpha));
                            } else {
                                float halfW = tw / 2f;
                                if (buds.LeftCharging) {
                                    MicroAnimationEngine.DrawFlatBolt(g, tx + 3.5f, topY + 11f, 6.8f, chInk, slotAlpha);
                                    CompactRenderer.DrawLabel(g, lTxt, new RectangleF(tx + 7f, topY + 2f, Math.Max(14f, halfW - 7f), 18f), 9.6f, true, MicroAnimationEngine.WithAlpha(leftCol, slotAlpha), StringAlignment.Center);
                                } else {
                                    CompactRenderer.DrawLabel(g, lTxt, new RectangleF(tx, topY + 2f, halfW, 18f), 10.2f, true, MicroAnimationEngine.WithAlpha(leftCol, slotAlpha), StringAlignment.Center);
                                }
                                if (buds.RightCharging) {
                                    MicroAnimationEngine.DrawFlatBolt(g, tx + halfW + 3.5f, topY + 11f, 6.8f, chInk, slotAlpha);
                                    CompactRenderer.DrawLabel(g, rTxt, new RectangleF(tx + halfW + 7f, topY + 2f, Math.Max(14f, halfW - 7f), 18f), 9.6f, true, MicroAnimationEngine.WithAlpha(rightCol, slotAlpha), StringAlignment.Center);
                                } else {
                                    CompactRenderer.DrawLabel(g, rTxt, new RectangleF(tx + halfW, topY + 2f, halfW, 18f), 10.2f, true, MicroAnimationEngine.WithAlpha(rightCol, slotAlpha), StringAlignment.Center);
                                }
                                MicroAnimationEngine.DrawFlatBarWithMotes(g, tx + 2f, topY + 22f, Math.Max(16f, tw - 4f), 2.0f, gaugePct, sem.Gauge, pal.Track, false, nowMs, 1f, slotAlpha);
                            }
                        } else if (isRingCompact) {
                            float rCx = cursorX + itemBaseW / 2f;
                            MicroAnimationEngine.DrawPrecisionRing(g, rCx, cy, 10.0f, gaugePct, sem.Gauge, pal.Track, false, nowMs, 1f, slotAlpha);
                            string shortPct = isSleeping ? (showDimmedPercent ? d.Percent.Value.ToString() : "—") : (d.Percent.HasValue ? d.Percent.Value.ToString() : "--");
                            if (isCharging) {
                                MicroAnimationEngine.DrawFlatBolt(g, rCx, cy, 8.2f, chInk, slotAlpha);
                            } else {
                                float compactFont = shortPct.Length >= 3 ? 7.2f : 8.8f;
                                var compactRect = new RectangleF(cursorX, topY, itemBaseW, bounds.Height);
                                if (blend.NeedsTextScrim) {
                                    CompactRenderer.DrawLabel(g, shortPct, new RectangleF(compactRect.X, compactRect.Y + 0.8f, compactRect.Width, compactRect.Height), compactFont, true, MicroAnimationEngine.WithAlpha(blend.ScrimColor, slotAlpha), StringAlignment.Center, StringTrimming.None);
                                }
                                CompactRenderer.DrawLabel(g, shortPct, compactRect, compactFont, true, MicroAnimationEngine.WithAlpha(sem.Text, slotAlpha), StringAlignment.Center, StringTrimming.None);
                            }
                        } else if (isStacked) {
                            // Vertical narrow layout: respect geometric style (native bar / matrix ticks / micro-ring).
                            if (s == "ring") {
                                float rCx = cursorX + itemBaseW / 2f;
                                if (showIcons) {
                                    float rCy = topY + 8.5f;
                                    MicroAnimationEngine.DrawPrecisionRing(g, rCx, rCy, 6.6f, gaugePct, sem.Gauge, pal.Track, false, nowMs, 1f, slotAlpha);
                                    if (isCharging) {
                                        MicroAnimationEngine.DrawFlatBolt(g, rCx, rCy, 6.4f, chInk, slotAlpha);
                                    } else {
                                        CompactRenderer.DrawDeviceIcon(g, d.Id, ControlCenterTokens.SymbolForKind(d.Kind), new RectangleF(rCx - 4.25f, rCy - 4.25f, 8.5f, 8.5f), MicroAnimationEngine.WithAlpha(sem.Icon, slotAlpha), isSleeping, true, true);
                                    }
                                    float stackedFont = (isSleeping && !showDimmedPercent) ? 8.4f : (pctStr.Length >= 4 ? 8.0f : 9.2f);
                                    var txtRect = new RectangleF(cursorX, topY + 16.5f, itemBaseW, 12.5f);
                                    if (blend.NeedsTextScrim) {
                                        CompactRenderer.DrawLabel(g, pctStr, new RectangleF(txtRect.X, txtRect.Y + 0.8f, txtRect.Width, txtRect.Height), stackedFont, true, MicroAnimationEngine.WithAlpha(blend.ScrimColor, slotAlpha), StringAlignment.Center, StringTrimming.None);
                                    }
                                    CompactRenderer.DrawLabel(g, pctStr, txtRect, stackedFont, true, MicroAnimationEngine.WithAlpha(sem.Text, slotAlpha), StringAlignment.Center, StringTrimming.None);
                                } else {
                                    MicroAnimationEngine.DrawPrecisionRing(g, rCx, cy, 9.5f, gaugePct, sem.Gauge, pal.Track, false, nowMs, 1f, slotAlpha);
                                    if (isCharging) {
                                        MicroAnimationEngine.DrawFlatBolt(g, rCx, cy, 8.0f, chInk, slotAlpha);
                                    } else {
                                        string shortPct = isSleeping ? (showDimmedPercent ? d.Percent.Value.ToString() : "—") : (d.Percent.HasValue ? d.Percent.Value.ToString() : "--");
                                        float compactFont = shortPct.Length >= 3 ? 6.8f : 8.2f;
                                        var compactRect = new RectangleF(cursorX, topY, itemBaseW, bounds.Height);
                                        if (blend.NeedsTextScrim) {
                                            CompactRenderer.DrawLabel(g, shortPct, new RectangleF(compactRect.X, compactRect.Y + 0.8f, compactRect.Width, compactRect.Height), compactFont, true, MicroAnimationEngine.WithAlpha(blend.ScrimColor, slotAlpha), StringAlignment.Center, StringTrimming.None);
                                        }
                                        CompactRenderer.DrawLabel(g, shortPct, compactRect, compactFont, true, MicroAnimationEngine.WithAlpha(sem.Text, slotAlpha), StringAlignment.Center, StringTrimming.None);
                                    }
                                }
                            } else {
                                float iconSize = 11.5f;
                                float iconX = cursorX + (itemBaseW - iconSize) / 2f;
                                if (showIcons) {
                                    CompactRenderer.DrawDeviceIcon(g, d.Id, ControlCenterTokens.SymbolForKind(d.Kind), new RectangleF(iconX, topY + 2f, iconSize, iconSize), MicroAnimationEngine.WithAlpha(sem.Icon, slotAlpha), isSleeping, true);
                                    if (isCharging) {
                                        MicroAnimationEngine.DrawFlatBolt(g, Math.Min(cursorX + itemBaseW - 4f, iconX + iconSize + 1.5f), topY + 6f, 6.5f, chInk, slotAlpha);
                                    }
                                } else if (isCharging) {
                                    MicroAnimationEngine.DrawFlatBolt(g, cursorX + itemBaseW / 2f, topY + 6.5f, 7.2f, chInk, slotAlpha);
                                }
                                float lblTop = showIcons ? (topY + 13f) : (topY + 8f);
                                float lblH = showIcons ? 13f : 15f;
                                float stackedFont = (isSleeping && !showDimmedPercent) ? 8.8f : (pctStr.Length >= 4 ? 8.4f : 9.6f);
                                var txtRect = new RectangleF(cursorX, lblTop, itemBaseW, lblH);
                                if (blend.NeedsTextScrim) {
                                    CompactRenderer.DrawLabel(g, pctStr, new RectangleF(txtRect.X, txtRect.Y + 0.8f, txtRect.Width, txtRect.Height), stackedFont, true, MicroAnimationEngine.WithAlpha(blend.ScrimColor, slotAlpha), StringAlignment.Center, StringTrimming.None);
                                }
                                CompactRenderer.DrawLabel(g, pctStr, txtRect, stackedFont, true, MicroAnimationEngine.WithAlpha(sem.Text, slotAlpha), StringAlignment.Center, StringTrimming.None);
                                if (s == "matrix") {
                                    MicroAnimationEngine.DrawPrecisionTicks(g, cursorX + 3f, topY + bounds.Height - 3.8f, Math.Max(12f, itemBaseW - 6f), 2.4f, gaugePct, 5, sem.Gauge, pal.Track, false, nowMs, 1f, slotAlpha);
                                } else {
                                    MicroAnimationEngine.DrawFlatBarWithMotes(g, cursorX + 3f, topY + bounds.Height - 3.2f, Math.Max(10f, itemBaseW - 6f), 1.8f, gaugePct, sem.Gauge, pal.Track, false, nowMs, 1f, slotAlpha);
                                }
                            }
                        } else if (s == "ring") {
                            if (showIcons) {
                                float rCx = cursorX + 11.5f;
                                MicroAnimationEngine.DrawPrecisionRing(g, rCx, cy, 8.8f, gaugePct, sem.Gauge, pal.Track, false, nowMs, 1f, slotAlpha);
                                if (isCharging) MicroAnimationEngine.DrawFlatBolt(g, rCx, cy, 7.6f, chInk, slotAlpha);
                                else CompactRenderer.DrawDeviceIcon(g, d.Id, ControlCenterTokens.SymbolForKind(d.Kind), new RectangleF(rCx - 5f, cy - 5f, 10f, 10f), MicroAnimationEngine.WithAlpha(sem.Icon, slotAlpha), isSleeping, true, true);
                                float ringFont = (!isSleeping || showDimmedPercent) && pctStr.Length >= 4 ? 11.0f : labelFontSize;
                                var ringTxtRect = new RectangleF(cursorX + 24f, topY, Math.Max(18f, itemBaseW - 24f), bounds.Height);
                                if (blend.NeedsTextScrim) {
                                    CompactRenderer.DrawLabel(g, pctStr, new RectangleF(ringTxtRect.X, ringTxtRect.Y + 1f, ringTxtRect.Width, ringTxtRect.Height), ringFont, true, MicroAnimationEngine.WithAlpha(blend.ScrimColor, slotAlpha), StringAlignment.Near, StringTrimming.None);
                                }
                                CompactRenderer.DrawLabel(g, pctStr, ringTxtRect, ringFont, true, MicroAnimationEngine.WithAlpha(sem.Text, slotAlpha), StringAlignment.Near, StringTrimming.None);
                            } else {
                                if (isCharging) MicroAnimationEngine.DrawFlatBolt(g, cursorX + 5f, cy, 7.6f, chInk, slotAlpha);
                                float ringFont = (!isSleeping || showDimmedPercent) && isCharging && pctStr.Length >= 4 ? 10.8f : labelFontSize;
                                var ringTxtRect = new RectangleF(cursorX + (isCharging ? 10f : 0f), topY, Math.Max(18f, itemBaseW - (isCharging ? 10f : 0f)), bounds.Height);
                                if (blend.NeedsTextScrim) {
                                    CompactRenderer.DrawLabel(g, pctStr, new RectangleF(ringTxtRect.X, ringTxtRect.Y + 1f, ringTxtRect.Width, ringTxtRect.Height), ringFont, true, MicroAnimationEngine.WithAlpha(blend.ScrimColor, slotAlpha), StringAlignment.Center, StringTrimming.None);
                                }
                                CompactRenderer.DrawLabel(g, pctStr, ringTxtRect, ringFont, true, MicroAnimationEngine.WithAlpha(sem.Text, slotAlpha), StringAlignment.Center, StringTrimming.None);
                            }
                        } else if (s == "matrix") {
                            float tx = cursorX;
                            float tw = itemBaseW;
                            if (showIcons) {
                                CompactRenderer.DrawDeviceIcon(g, d.Id, ControlCenterTokens.SymbolForKind(d.Kind), new RectangleF(cursorX + 2f, topY + 7.5f, 13.5f, 13.5f), MicroAnimationEngine.WithAlpha(sem.Icon, slotAlpha), isSleeping, true);
                                tx = cursorX + 19f;
                                tw = Math.Max(26f, itemBaseW - 21f);
                            }
                            if (isCharging) MicroAnimationEngine.DrawFlatBolt(g, tx + 4f, topY + 10.5f, 7.6f, chInk, slotAlpha);
                            var txtRect = new RectangleF(isCharging ? (tx + 9f) : tx, topY + 2f, Math.Max(18f, isCharging ? (tw - 9f) : tw), 17f);
                            if (blend.NeedsTextScrim) {
                                if (isSleeping && !showDimmedPercent) CompactRenderer.DrawLabel(g, pctStr, new RectangleF(txtRect.X, txtRect.Y + 1f, txtRect.Width, txtRect.Height), labelFontSize, true, MicroAnimationEngine.WithAlpha(blend.ScrimColor, slotAlpha), StringAlignment.Center, StringTrimming.None);
                                else MicroAnimationEngine.DrawMonospaceLabel(g, pctStr, new RectangleF(txtRect.X, txtRect.Y + 1f, txtRect.Width, txtRect.Height), labelFontSize, true, MicroAnimationEngine.WithAlpha(blend.ScrimColor, slotAlpha), isCharging ? StringAlignment.Near : StringAlignment.Center, StringTrimming.None);
                            }
                            if (isSleeping && !showDimmedPercent) CompactRenderer.DrawLabel(g, pctStr, txtRect, labelFontSize, true, MicroAnimationEngine.WithAlpha(sem.Text, slotAlpha), StringAlignment.Center, StringTrimming.None);
                            else MicroAnimationEngine.DrawMonospaceLabel(g, pctStr, txtRect, labelFontSize, true, MicroAnimationEngine.WithAlpha(sem.Text, slotAlpha), isCharging ? StringAlignment.Near : StringAlignment.Center, StringTrimming.None);
                            MicroAnimationEngine.DrawPrecisionTicks(g, tx, topY + 21f, tw, 3.5f, gaugePct, 7, sem.Gauge, pal.Track, false, nowMs, 1f, slotAlpha);
                        } else {
                            float tx = cursorX;
                            float tw = itemBaseW;
                            if (showIcons) {
                                CompactRenderer.DrawDeviceIcon(g, d.Id, ControlCenterTokens.SymbolForKind(d.Kind), new RectangleF(cursorX + 2f, topY + 7.5f, 14f, 14f), MicroAnimationEngine.WithAlpha(sem.Icon, slotAlpha), isSleeping, true);
                                tx = cursorX + 20f;
                                tw = Math.Max(24f, itemBaseW - 22f);
                            }
                            if (isCharging) MicroAnimationEngine.DrawFlatBolt(g, tx + 4f, topY + 10.5f, 7.8f, chInk, slotAlpha);
                            float nativeFont = !isSleeping && isCharging && pctStr.Length >= 4 ? 10.8f : labelFontSize;
                            var txtRect = new RectangleF(isCharging ? (tx + 9f) : tx, topY + 2f, Math.Max(18f, isCharging ? (tw - 9f) : tw), 17f);
                            if (blend.NeedsTextScrim) {
                                CompactRenderer.DrawLabel(g, pctStr, new RectangleF(txtRect.X, txtRect.Y + 1f, txtRect.Width, txtRect.Height), nativeFont, true, MicroAnimationEngine.WithAlpha(blend.ScrimColor, slotAlpha), isCharging ? StringAlignment.Near : StringAlignment.Center, StringTrimming.None);
                            }
                            CompactRenderer.DrawLabel(g, pctStr, txtRect, nativeFont, true, MicroAnimationEngine.WithAlpha(sem.Text, slotAlpha), isCharging ? StringAlignment.Near : StringAlignment.Center, StringTrimming.None);
                            MicroAnimationEngine.DrawFlatBarWithMotes(g, tx + 1f, topY + 22f, Math.Max(12f, tw - 2f), 2.2f, gaugePct, sem.Gauge, pal.Track, false, nowMs, 1f, slotAlpha);
                        }

                        // Continuous weighted gap separator
                        var nextDev = i + 1 < activeSlots.Count ? activeSlots[i + 1] : null;
                        float pairWeight = nextDev != null ? Math.Min(d.Weight, nextDev.Weight) : 0f;
                        float sepGap = pairWeight * hGap;
                        if (nextDev != null && pairWeight > 0.05f) {
                            float sx = cursorX + slotW + sepGap / 2f;
                            Color divCol = MicroAnimationEngine.WithAlpha(pal.Divider, normalLayerAlpha * pairWeight);
                            if (divCol.A > 0) {
                                if (s == "ring" || isRingCompact) {
                                    using (var br = new SolidBrush(divCol)) g.FillEllipse(br, sx - 1.15f, cy - 1.15f, 2.3f, 2.3f);
                                } else {
                                    float lineX = settled ? (float)Math.Round(sx) + 0.5f : sx;
                                    using (var pen = new Pen(divCol, 1f)) g.DrawLine(pen, lineX, topY + 7f, lineX, topY + bounds.Height - 7f);
                                }
                            }
                        }
                        cursorX += slotW + sepGap;
                    }
                }

                // LAYER B: Precision Flat Spotlight (fixed target geometry -> zero tick-width wobble)
                MicroAnimSlot targetDev = null;
                if (!String.IsNullOrEmpty(activeTargetId)) {
                    for (int i = 0; i < slots.Count; i++) {
                        if (slots[i] != null && slots[i].Id == activeTargetId) { targetDev = slots[i]; break; }
                    }
                }
                if (targetDev != null && activeEvent != MicroAnimEventType.None && spotLayerAlpha > 0.005f) {
                    float spotPillW = activeEvent == MicroAnimEventType.FirstAdapt ? 236f : (activeEvent == MicroAnimEventType.FullCharge ? 210f : 216f);
                    float spotOriginX = bounds.X + (bounds.Width - spotPillW) / 2f;
                    float inset = s == "ring" ? 13f : 10f;
                    float leftX = spotOriginX + inset;
                    float rightX = spotOriginX + spotPillW - inset;
                    float topY = bounds.Y + spotSlideY;
                    float cy = topY + bounds.Height / 2f;

                    float dispPctFloat = targetDev.Percent ?? 0;
                    bool fullReached = false;
                    if (activeEvent == MicroAnimEventType.FullCharge) {
                        dispPctFloat = 94f + 6f * MicroAnimationEngine.EaseInOutSine(MicroAnimationEngine.Clamp01(eventT / 0.30f));
                        fullReached = eventT >= 0.30f;
                    }
                    int dispPctInt = (int)Math.Round(dispPctFloat);
                    bool isFullDone = activeEvent == MicroAnimEventType.FullCharge && fullReached;
                    float checkT = MicroAnimationEngine.EaseOutCubic(MicroAnimationEngine.Clamp01((eventT - 0.30f) / 0.22f));
                    float boltBreath = 0.78f + 0.22f * MicroAnimationEngine.SmoothWave01(nowMs * 0.0055);
                    Color fgCol = MicroAnimationEngine.WithAlpha(hasCustomFg ? customFg : pal.Foreground, spotLayerAlpha);

                    if (activeEvent == MicroAnimEventType.Charge || activeEvent == MicroAnimEventType.FullCharge) {
                        float bx = leftX + 24f;
                        float bw = Math.Max(40f, rightX - bx);
                        bool showMotes = !isFullDone && allowVividParticles;
                        if (allowSupporterPulse && !isFullDone) {
                            MicroAnimationEngine.DrawSupporterChargePulse(g, new RectangleF(leftX + 1f, cy - 8f, 16f, 16f), nowMs, chInk, spotLayerAlpha);
                        }
                        if (isFullDone && allowFounderFireworks) {
                            MicroAnimationEngine.DrawFounderGoldFireworks(g, leftX + 9f, cy, 11f, checkT, spotLayerAlpha);
                        }
                        if (s == "ring") {
                            if (isFullDone) MicroAnimationEngine.DrawFlatCheck(g, leftX + 9f, cy, 7.0f, chInk, pal.CheckStroke, checkT, spotLayerAlpha);
                            else {
                                MicroAnimationEngine.DrawPrecisionRing(g, leftX + 9f, cy, 9.2f, dispPctFloat, chInk, pal.Track, showMotes, nowMs, spotLayerAlpha, spotLayerAlpha);
                                MicroAnimationEngine.DrawFlatBolt(g, leftX + 9f, cy, 7.8f, chInk, spotLayerAlpha * boltBreath);
                            }
                            string label = isFullDone ? (targetDev.ShortName + " 已充满") : (targetDev.ShortName + " 充电中");
                            CompactRenderer.DrawLabel(g, label, new RectangleF(bx + 2f, topY + 2f, Math.Max(40f, bw - 36f), 16f), 11.5f, true, fgCol, StringAlignment.Near);
                            CompactRenderer.DrawLabel(g, dispPctInt + "%", new RectangleF(rightX - 38f, topY + 2f, 38f, 16f), 11.5f, true, MicroAnimationEngine.WithAlpha(chInk, spotLayerAlpha), StringAlignment.Far);
                            MicroAnimationEngine.DrawFlatBarWithMotes(g, bx + 2f, topY + 21.5f, Math.Max(20f, bw - 2f), 2.0f, dispPctFloat, chInk, pal.Track, showMotes, nowMs, spotLayerAlpha, spotLayerAlpha);
                        } else if (s == "matrix") {
                            if (isFullDone) MicroAnimationEngine.DrawFlatCheck(g, leftX + 8f, cy, 6.8f, chInk, pal.CheckStroke, checkT, spotLayerAlpha);
                            else MicroAnimationEngine.DrawFlatBolt(g, leftX + 8f, cy, 10.2f, chInk, spotLayerAlpha * boltBreath);
                            string label = isFullDone ? ("FULL " + targetDev.ShortName) : ("CHG " + targetDev.ShortName);
                            MicroAnimationEngine.DrawMonospaceLabel(g, label, new RectangleF(bx - 2f, topY + 2f, Math.Max(40f, bw - 34f), 16f), 11.5f, true, fgCol, StringAlignment.Near);
                            MicroAnimationEngine.DrawMonospaceLabel(g, dispPctInt + "%", new RectangleF(rightX - 38f, topY + 2f, 38f, 16f), 11.5f, true, MicroAnimationEngine.WithAlpha(chInk, spotLayerAlpha), StringAlignment.Far);
                            MicroAnimationEngine.DrawPrecisionTicks(g, bx - 2f, topY + 20f, bw + 2f, 3.8f, dispPctFloat, 14, chInk, pal.Track, showMotes, nowMs, spotLayerAlpha, spotLayerAlpha);
                        } else {
                            if (isFullDone) MicroAnimationEngine.DrawFlatCheck(g, leftX + 8f, cy, 6.8f, chInk, pal.CheckStroke, checkT, spotLayerAlpha);
                            else MicroAnimationEngine.DrawFlatBolt(g, leftX + 8f, cy, 10.5f, chInk, spotLayerAlpha * boltBreath);
                            string label = isFullDone ? (targetDev.ShortName + " 已充满") : (targetDev.ShortName + " 充电中");
                            CompactRenderer.DrawLabel(g, label, new RectangleF(bx - 2f, topY + 2f, Math.Max(40f, bw - 36f), 16f), 11.5f, true, fgCol, StringAlignment.Near);
                            CompactRenderer.DrawLabel(g, dispPctInt + "%", new RectangleF(rightX - 38f, topY + 2f, 38f, 16f), 11.5f, true, MicroAnimationEngine.WithAlpha(chInk, spotLayerAlpha), StringAlignment.Far);
                            MicroAnimationEngine.DrawFlatBarWithMotes(g, bx - 2f, topY + 21.5f, bw + 2f, 2.2f, dispPctFloat, chInk, pal.Track, showMotes, nowMs, spotLayerAlpha, spotLayerAlpha);
                        }
                    } else if (activeEvent == MicroAnimEventType.FirstAdapt) {
                        var devSem = MicroAnimationEngine.ResolveSemantics(targetDev.Percent, true, false, semMode, pal, !darkInk, targetDev.WarningThreshold, targetDev.CriticalThreshold);
                        CompactRenderer.DrawDeviceIcon(g, targetDev.Id, ControlCenterTokens.SymbolForKind(targetDev.Kind), new RectangleF(leftX + 1f, topY + 8f, 14f, 14f), fgCol, false, true);
                        float bx = leftX + 21f;
                        float bw = Math.Max(40f, rightX - bx);
                        float tw = MicroAnimationEngine.DrawTagPill(g, bx, topY + 10.5f, s == "matrix" ? "NEW" : "已适配", pal.NewTagBg, pal.NewTagFg, spotLayerAlpha);
                        if (s == "matrix") {
                            MicroAnimationEngine.DrawMonospaceLabel(g, targetDev.ShortName, new RectangleF(bx + tw + 4f, topY + 2f, Math.Max(30f, bw - tw - 40f), 16f), 11.5f, true, fgCol, StringAlignment.Near);
                            MicroAnimationEngine.DrawMonospaceLabel(g, (targetDev.Percent ?? 0) + "%", new RectangleF(rightX - 36f, topY + 2f, 36f, 16f), 11.5f, true, MicroAnimationEngine.WithAlpha(devSem.Text, spotLayerAlpha), StringAlignment.Far);
                        } else {
                            CompactRenderer.DrawLabel(g, targetDev.ShortName, new RectangleF(bx + tw + 4f, topY + 2f, Math.Max(30f, bw - tw - 40f), 16f), 11.5f, true, fgCol, StringAlignment.Near);
                            CompactRenderer.DrawLabel(g, (targetDev.Percent ?? 0) + "%", new RectangleF(rightX - 36f, topY + 2f, 36f, 16f), 11.5f, true, MicroAnimationEngine.WithAlpha(devSem.Text, spotLayerAlpha), StringAlignment.Far);
                        }
                        float animPct = (targetDev.Percent ?? 0) * MicroAnimationEngine.EaseOutCubic(MicroAnimationEngine.Clamp01(eventT * 2.1f));
                        if (s == "matrix") MicroAnimationEngine.DrawPrecisionTicks(g, bx, topY + 20f, bw, 3.8f, animPct, 14, devSem.Gauge, pal.Track, false, nowMs, spotLayerAlpha, spotLayerAlpha);
                        else MicroAnimationEngine.DrawFlatBarWithMotes(g, bx, topY + 21.5f, bw, 2.2f, animPct, devSem.Gauge, pal.Track, false, nowMs, spotLayerAlpha, spotLayerAlpha);
                    }
                }
            } finally {
                g.Restore(stClip);
            }
        }
    }
}
