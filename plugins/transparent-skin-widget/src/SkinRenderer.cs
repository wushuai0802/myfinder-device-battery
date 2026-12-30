using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;

namespace MyFinderSkinWidget {
    internal enum SkinMicroEventKind {
        None = 0,
        ChargingStarted = 1,
        BatteryFull = 2,
        DeviceConnected = 3,
        DeviceDisconnected = 4,
        FirstAdapted = 5
    }

    internal struct SkinActiveAnimSnapshot {
        internal string DeviceId;
        internal SkinMicroEventKind Kind;
        internal float Progress;
    }

    internal sealed class SkinAnimationFrame {
        internal readonly List<SkinActiveAnimSnapshot> Animations;

        internal SkinAnimationFrame(List<SkinActiveAnimSnapshot> animations) {
            Animations = animations ?? new List<SkinActiveAnimSnapshot>();
        }

        internal bool TryGetActive(string deviceId, SkinMicroEventKind kind, out float progress) {
            for (int i = 0; i < Animations.Count; i++) {
                var a = Animations[i];
                if (a.Kind == kind && String.Equals(a.DeviceId, deviceId, StringComparison.Ordinal)) {
                    progress = a.Progress;
                    return true;
                }
            }
            progress = 0f;
            return false;
        }

        internal float GetSlotOpacityScale(string deviceId) {
            float p;
            if (TryGetActive(deviceId, SkinMicroEventKind.DeviceConnected, out p)) {
                return 0.18f + 0.82f * SkinAnimationMath.EaseInOutSine(p);
            }
            if (TryGetActive(deviceId, SkinMicroEventKind.DeviceDisconnected, out p)) {
                return 1.0f - 0.42f * SkinAnimationMath.EaseInOutSine(p);
            }
            return 1.0f;
        }
    }

    internal static class SkinAnimationMath {
        internal static bool IsFinite(float v) {
            return !Single.IsNaN(v) && !Single.IsInfinity(v);
        }

        internal static float Clamp01(float v) {
            if (Single.IsNaN(v) || v <= 0f) return 0f;
            if (Single.IsInfinity(v) || v >= 1f) return 1f;
            return v;
        }

        internal static float EaseInOutSine(float t) {
            float c = Clamp01(t);
            return -(float)(Math.Cos(Math.PI * c) - 1.0) * 0.5f;
        }

        internal static float EaseOutCubic(float t) {
            float u = 1f - Clamp01(t);
            return 1f - u * u * u;
        }

        internal static float BellPulse(float progress, float attackFraction) {
            float p = Clamp01(progress);
            float rawAtk = IsFinite(attackFraction) ? attackFraction : 0.25f;
            float atk = Math.Max(0.05f, Math.Min(0.8f, rawAtk));
            if (p < atk) return EaseInOutSine(p / atk);
            return EaseInOutSine(1f - (p - atk) / (1f - atk));
        }

        internal static float HoldEnvelope(float progress, float riseEnd, float fallStart) {
            float p = Clamp01(progress);
            float rise = IsFinite(riseEnd) ? Math.Max(0.01f, Math.Min(0.95f, riseEnd)) : 0.16f;
            float fall = IsFinite(fallStart) ? Math.Max(rise, Math.Min(0.99f, fallStart)) : 0.72f;
            if (p < rise) return EaseInOutSine(p / rise);
            if (p <= fall) return 1f;
            return EaseInOutSine(1f - (p - fall) / Math.Max(0.01f, 1f - fall));
        }

        internal static Color LerpColor(Color a, Color b, float t) {
            float k = Clamp01(t);
            return Color.FromArgb(
                Math.Max(0, Math.Min(255, (int)Math.Round(a.A + (b.A - a.A) * k))),
                Math.Max(0, Math.Min(255, (int)Math.Round(a.R + (b.R - a.R) * k))),
                Math.Max(0, Math.Min(255, (int)Math.Round(a.G + (b.G - a.G) * k))),
                Math.Max(0, Math.Min(255, (int)Math.Round(a.B + (b.B - a.B) * k))));
        }

        internal static Color WithAlpha(Color c, float scale) {
            int a = Math.Max(0, Math.Min(255, (int)Math.Round(c.A * Clamp01(scale))));
            return Color.FromArgb(a, c.R, c.G, c.B);
        }
    }

    internal sealed class SkinAnimationController {
        sealed class ActiveAnimEntry {
            internal string DeviceId;
            internal SkinMicroEventKind Kind;
            internal DateTime StartUtc;
            internal double DurationMs;
            internal float Progress;
        }

        struct DeviceBaseline {
            internal bool Online;
            internal bool Charging;
            internal int? Percent;
        }

        readonly List<ActiveAnimEntry> active = new List<ActiveAnimEntry>();
        readonly Dictionary<string, DeviceBaseline> baseline = new Dictionary<string, DeviceBaseline>(StringComparer.Ordinal);
        readonly Dictionary<string, DateTime> recentMicroEvents = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        bool hasBaseline;

        internal bool HasActiveAnimations { get { return active.Count > 0; } }

        internal static double DurationMsFor(SkinMicroEventKind kind) {
            switch (kind) {
                case SkinMicroEventKind.ChargingStarted: return 1800.0;
                case SkinMicroEventKind.BatteryFull: return 2000.0;
                case SkinMicroEventKind.DeviceConnected: return 1200.0;
                case SkinMicroEventKind.DeviceDisconnected: return 900.0;
                case SkinMicroEventKind.FirstAdapted: return 2200.0;
                default: return 0.0;
            }
        }

        internal static SkinMicroEventKind ParseEventKind(string rawType) {
            if (String.IsNullOrWhiteSpace(rawType)) return SkinMicroEventKind.None;
            string t = rawType.Trim().ToLowerInvariant();
            if (t == "charging_started") return SkinMicroEventKind.ChargingStarted;
            if (t == "battery_full") return SkinMicroEventKind.BatteryFull;
            if (t == "device_connected") return SkinMicroEventKind.DeviceConnected;
            if (t == "device_disconnected") return SkinMicroEventKind.DeviceDisconnected;
            if (t == "first_adapted") return SkinMicroEventKind.FirstAdapted;
            return SkinMicroEventKind.None;
        }

        internal void Clear() {
            active.Clear();
        }

        internal bool TriggerFromEvent(ApiMicroEvent ev, DateTime nowUtc) {
            if (ev == null) return false;
            SkinMicroEventKind kind = ParseEventKind(ev.Type);
            if (kind == SkinMicroEventKind.None) return false;
            string devId = String.IsNullOrWhiteSpace(ev.DeviceId) ? "*" : ev.DeviceId.Trim();
            if (recentMicroEvents.Count >= 128) {
                var staleKeys = new List<string>();
                foreach (var kv in recentMicroEvents) {
                    if (Math.Abs((nowUtc - kv.Value).TotalMilliseconds) >= 10000.0) staleKeys.Add(kv.Key);
                }
                for (int i = 0; i < staleKeys.Count; i++) recentMicroEvents.Remove(staleKeys[i]);
                if (recentMicroEvents.Count >= 128) recentMicroEvents.Clear();
            }
            recentMicroEvents[EventKey(devId, kind)] = nowUtc;

            if (hasBaseline && devId != "*") {
                DeviceBaseline prev;
                if (baseline.TryGetValue(devId, out prev)) {
                    if (kind == SkinMicroEventKind.ChargingStarted) prev.Charging = true;
                    else if (kind == SkinMicroEventKind.BatteryFull) prev.Percent = 100;
                    else if (kind == SkinMicroEventKind.DeviceConnected) prev.Online = true;
                    else if (kind == SkinMicroEventKind.DeviceDisconnected) prev.Online = false;
                    baseline[devId] = prev;
                }
            }
            TriggerInternal(kind, devId, nowUtc);
            return true;
        }

        internal bool SyncSnapshot(ApiSnapshot snap, DateTime nowUtc, bool microAnimationsEnabled) {
            if (!microAnimationsEnabled) {
                Clear();
                UpdateBaselineOnly(snap);
                return false;
            }
            if (snap == null || snap.Devices == null) return HasActiveAnimations;

            var nextStates = new Dictionary<string, DeviceBaseline>(StringComparer.Ordinal);
            for (int i = 0; i < snap.Devices.Count; i++) {
                var d = snap.Devices[i];
                if (d == null || String.IsNullOrEmpty(d.Id)) continue;
                if (String.Equals(d.Capability, "none", StringComparison.OrdinalIgnoreCase)) continue;
                var curr = new DeviceBaseline {
                    Online = d.Online,
                    Charging = d.Online && d.Charging,
                    Percent = d.Percent
                };
                nextStates[d.Id] = curr;

                if (hasBaseline) {
                    DeviceBaseline prev;
                    bool hadPrev = baseline.TryGetValue(d.Id, out prev);
                    if (curr.Online && hadPrev && !prev.Online) {
                        if (!WasRecentlyTriggered(d.Id, SkinMicroEventKind.DeviceConnected, nowUtc)) {
                            TriggerInternal(SkinMicroEventKind.DeviceConnected, d.Id, nowUtc);
                        }
                    }
                    if (curr.Online && curr.Charging && (!hadPrev || !prev.Charging)) {
                        if (!WasRecentlyTriggered(d.Id, SkinMicroEventKind.ChargingStarted, nowUtc)) {
                            TriggerInternal(SkinMicroEventKind.ChargingStarted, d.Id, nowUtc);
                        }
                    }
                    if (curr.Online && curr.Percent.HasValue && curr.Percent.Value >= 100 && (!hadPrev || !prev.Percent.HasValue || prev.Percent.Value < 100)) {
                        if (!WasRecentlyTriggered(d.Id, SkinMicroEventKind.BatteryFull, nowUtc)) {
                            TriggerInternal(SkinMicroEventKind.BatteryFull, d.Id, nowUtc);
                        }
                    }
                }
            }

            baseline.Clear();
            foreach (var kv in nextStates) baseline[kv.Key] = kv.Value;
            hasBaseline = true;
            return HasActiveAnimations;
        }

        internal bool Step(DateTime nowUtc) {
            if (active.Count == 0) return false;
            for (int i = active.Count - 1; i >= 0; i--) {
                var entry = active[i];
                if (nowUtc < entry.StartUtc) {
                    entry.StartUtc = nowUtc;
                }
                double elapsedMs = Math.Max(0.0, (nowUtc - entry.StartUtc).TotalMilliseconds);
                if (elapsedMs >= entry.DurationMs) {
                    active.RemoveAt(i);
                } else {
                    entry.Progress = (float)(elapsedMs / Math.Max(1.0, entry.DurationMs));
                }
            }
            return active.Count > 0;
        }

        internal SkinAnimationFrame CaptureFrame() {
            if (active.Count == 0) return null;
            var list = new List<SkinActiveAnimSnapshot>(active.Count);
            for (int i = 0; i < active.Count; i++) {
                var a = active[i];
                list.Add(new SkinActiveAnimSnapshot {
                    DeviceId = a.DeviceId,
                    Kind = a.Kind,
                    Progress = a.Progress
                });
            }
            return new SkinAnimationFrame(list);
        }

        void UpdateBaselineOnly(ApiSnapshot snap) {
            if (snap == null || snap.Devices == null) return;
            var nextStates = new Dictionary<string, DeviceBaseline>(StringComparer.Ordinal);
            for (int i = 0; i < snap.Devices.Count; i++) {
                var d = snap.Devices[i];
                if (d == null || String.IsNullOrEmpty(d.Id)) continue;
                if (String.Equals(d.Capability, "none", StringComparison.OrdinalIgnoreCase)) continue;
                nextStates[d.Id] = new DeviceBaseline {
                    Online = d.Online,
                    Charging = d.Online && d.Charging,
                    Percent = d.Percent
                };
            }
            baseline.Clear();
            foreach (var kv in nextStates) baseline[kv.Key] = kv.Value;
            hasBaseline = true;
        }

        bool WasRecentlyTriggered(string devId, SkinMicroEventKind kind, DateTime nowUtc) {
            DateTime last;
            if (!recentMicroEvents.TryGetValue(EventKey(devId, kind), out last)) return false;
            return Math.Abs((nowUtc - last).TotalMilliseconds) < 2000.0;
        }

        static string EventKey(string devId, SkinMicroEventKind kind) {
            return devId + "|" + ((int)kind).ToString(CultureInfo.InvariantCulture);
        }

        void TriggerInternal(SkinMicroEventKind kind, string devId, DateTime nowUtc) {
            double dur = DurationMsFor(kind);
            if (dur <= 0.0) return;

            if (kind == SkinMicroEventKind.DeviceConnected || kind == SkinMicroEventKind.DeviceDisconnected) {
                SkinMicroEventKind opposite = kind == SkinMicroEventKind.DeviceConnected
                    ? SkinMicroEventKind.DeviceDisconnected
                    : SkinMicroEventKind.DeviceConnected;
                for (int i = active.Count - 1; i >= 0; i--) {
                    if (active[i].Kind == opposite && String.Equals(active[i].DeviceId, devId, StringComparison.Ordinal)) {
                        active.RemoveAt(i);
                    }
                }
            }

            for (int i = 0; i < active.Count; i++) {
                var existing = active[i];
                if (existing.Kind == kind && String.Equals(existing.DeviceId, devId, StringComparison.Ordinal)) {
                    double elapsed = Math.Abs((nowUtc - existing.StartUtc).TotalMilliseconds);
                    if (elapsed < 300.0) return;
                    existing.StartUtc = nowUtc;
                    existing.DurationMs = dur;
                    existing.Progress = 0f;
                    return;
                }
            }

            active.Add(new ActiveAnimEntry {
                DeviceId = devId,
                Kind = kind,
                StartUtc = nowUtc,
                DurationMs = dur,
                Progress = 0f
            });
        }
    }

    // Static pre-composited tile texture cache (zero per-frame bitmap allocation, 0% idle CPU).
    internal static class SkinTextureCache {
        sealed class CachedTile : IDisposable {
            internal Bitmap TileBitmap;
            internal TextureBrush Brush;
            public void Dispose() {
                if (Brush != null) { Brush.Dispose(); Brush = null; }
                if (TileBitmap != null) { TileBitmap.Dispose(); TileBitmap = null; }
            }
        }

        const int MaxCachedTextures = 24;
        // The low bits of a linear congruential generator repeat every few steps, which drew vertical stripes
        // on small tiles; the random textures use the high bits only.
        internal const int TextureTile = 128;
        static readonly object Gate = new object();
        static readonly Dictionary<string, CachedTile> Cache = new Dictionary<string, CachedTile>(StringComparer.Ordinal);
        static readonly LinkedList<string> Lru = new LinkedList<string>();

        static SkinTextureCache() {
            AppDomain.CurrentDomain.ProcessExit += delegate { Clear(); };
        }

        internal static int CachedCount {
            get { lock (Gate) return Cache.Count; }
        }

        internal static void Clear() {
            lock (Gate) {
                foreach (var kv in Cache) {
                    if (kv.Value != null) kv.Value.Dispose();
                }
                Cache.Clear();
                Lru.Clear();
            }
        }

        internal static TextureBrush GetOrCreate(string kind, float opacity, bool lightSurface) {
            if (String.IsNullOrWhiteSpace(kind)) return null;
            string norm = kind.Trim().ToLowerInvariant();
            if (norm == "none") return null;
            float clampedOpacity = SkinAnimationMath.Clamp01(opacity);
            if (clampedOpacity <= 0.005f) return null;
            int alphaBucket = Math.Max(4, Math.Min(165, (int)Math.Round(clampedOpacity * 255f / 4f) * 4));
            string key = norm + "|" + alphaBucket.ToString(CultureInfo.InvariantCulture) + "|" + (lightSurface ? "L" : "D");

            lock (Gate) {
                CachedTile existing;
                if (Cache.TryGetValue(key, out existing) && existing != null && existing.Brush != null) {
                    return existing.Brush;
                }
                Bitmap bmp = BuildTileBitmap(norm, alphaBucket, lightSurface);
                if (bmp == null) return null;
                var brush = new TextureBrush(bmp, WrapMode.Tile);
                var entry = new CachedTile { TileBitmap = bmp, Brush = brush };
                Cache[key] = entry;
                Lru.AddLast(key);
                while (Lru.Count > MaxCachedTextures) {
                    string evict = Lru.First.Value;
                    Lru.RemoveFirst();
                    CachedTile old;
                    if (Cache.TryGetValue(evict, out old)) {
                        Cache.Remove(evict);
                        if (old != null) old.Dispose();
                    }
                }
                return brush;
            }
        }

        internal static Bitmap BuildTileBitmap(string norm, int alpha, bool lightSurface) {
            if (norm == "carbon") {
                var bmp = new Bitmap(16, 16, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp)) {
                    g.Clear(Color.Transparent);
                    Color hi = Color.FromArgb(Math.Min(180, alpha), 255, 255, 255);
                    Color lo = Color.FromArgb(Math.Min(180, (int)(alpha * 0.75f)), 0, 0, 0);
                    using (var bHi = new SolidBrush(hi))
                    using (var bLo = new SolidBrush(lo)) {
                        for (int y = 0; y < 16; y += 4) {
                            for (int x = 0; x < 16; x += 8) {
                                int ox = ((y / 4) % 2) * 4;
                                g.FillRectangle(bHi, (x + ox) % 16, y, 4, 2);
                                g.FillRectangle(bLo, (x + ox + 4) % 16, y + 2, 4, 2);
                            }
                        }
                    }
                }
                return bmp;
            }
            if (norm == "brushedmetal") {
                var bmp = new Bitmap(64, TextureTile, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp)) {
                    g.Clear(Color.Transparent);
                    uint seed = 0x51A7E29Du;
                    for (int y = 0; y < TextureTile; y++) {
                        seed = seed * 1664525u + 1013904223u;
                        int a = Math.Max(4, (int)((seed >> 24) / 255.0 * alpha));
                        Color c = ((seed >> 20) & 1) != 0
                            ? Color.FromArgb(a, 255, 255, 255)
                            : Color.FromArgb(Math.Max(3, a / 2), 15, 23, 42);
                        using (var p = new Pen(c, 1f)) g.DrawLine(p, 0, y, 64, y);
                    }
                }
                return bmp;
            }
            if (norm == "acousticmesh") {
                var bmp = new Bitmap(12, 12, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp)) {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    Color dot = lightSurface ? Color.FromArgb(alpha, 55, 48, 38) : Color.FromArgb(alpha, 245, 214, 148);
                    using (var br = new SolidBrush(dot)) {
                        g.FillEllipse(br, 2f, 2f, 2.2f, 2.2f);
                        g.FillEllipse(br, 8f, 8f, 2.2f, 2.2f);
                    }
                }
                return bmp;
            }
            if (norm == "splitflap") {
                var bmp = new Bitmap(32, 16, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp)) {
                    g.Clear(Color.Transparent);
                    using (var pDark = new Pen(Color.FromArgb(Math.Min(150, alpha), 0, 0, 0), 1f))
                    using (var pLite = new Pen(Color.FromArgb(Math.Min(100, alpha / 2), 255, 255, 255), 1f)) {
                        g.DrawLine(pDark, 0, 7, 32, 7);
                        g.DrawLine(pLite, 0, 8, 32, 8);
                    }
                }
                return bmp;
            }
            if (norm == "ceramic") {
                var bmp = new Bitmap(TextureTile, TextureTile, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                uint seed = 0x2F4C8A11u;
                for (int y = 0; y < TextureTile; y++) {
                    for (int x = 0; x < TextureTile; x++) {
                        seed = seed * 1664525u + 1013904223u;
                        if ((seed >> 29) != 0) continue;
                        int a = Math.Max(2, (int)(((seed >> 20) & 0x3F) / 63.0 * alpha * 0.55));
                        bool warm = ((seed >> 27) & 1) != 0;
                        bmp.SetPixel(x, y, warm ? Color.FromArgb(a, 180, 165, 145) : Color.FromArgb(a, 255, 255, 255));
                    }
                }
                return bmp;
            }
            // Default: subtle frosted "noise" grain tile
            var noiseBmp = new Bitmap(TextureTile, TextureTile, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            uint nSeed = 0x9E3779B9u;
            for (int y = 0; y < TextureTile; y++) {
                for (int x = 0; x < TextureTile; x++) {
                    nSeed = nSeed * 1664525u + 1013904223u;
                    if ((nSeed >> 30) != 0) continue;
                    int a = Math.Max(2, (int)(((nSeed >> 20) & 0x7F) / 127.0 * alpha * 0.72));
                    bool bright = ((nSeed >> 29) & 1) != 0;
                    int v = bright ? 255 : (lightSurface ? 40 : 12);
                    noiseBmp.SetPixel(x, y, Color.FromArgb(a, v, v, v));
                }
            }
            return noiseBmp;
        }
    }

    // Blurred recess shadows, rendered once per size and drawn as one bitmap afterwards.
    internal static class SkinInsetCache {
        const int MaxEntries = 96;
        static readonly object Gate = new object();
        static readonly Dictionary<string, Bitmap> Cache = new Dictionary<string, Bitmap>(StringComparer.Ordinal);

        static SkinInsetCache() {
            AppDomain.CurrentDomain.ProcessExit += delegate { Clear(); };
        }

        internal static int CachedCount { get { lock (Gate) return Cache.Count; } }

        internal static void Clear() {
            lock (Gate) {
                foreach (var bitmap in Cache.Values) bitmap.Dispose();
                Cache.Clear();
            }
        }

        internal static void Draw(Graphics g, RectangleF rect, float radius, float dx, float dy, float blur, Color shade) {
            if (shade.A == 0 || rect.Width < 1f || rect.Height < 1f) return;
            float scale, ox, oy;
            using (Matrix m = g.Transform) {
                scale = m.Elements[0];
                ox = m.Elements[4];
                oy = m.Elements[5];
            }
            float left = rect.X * scale + ox, top = rect.Y * scale + oy;
            int x0 = (int)Math.Floor(left), y0 = (int)Math.Floor(top);
            // Eighths of a pixel are close enough and let equal tiles share one bitmap.
            float fx = (float)Math.Round((left - x0) * 8f) / 8f, fy = (float)Math.Round((top - y0) * 8f) / 8f;
            string key = String.Format(CultureInfo.InvariantCulture, "{0:0.##}x{1:0.##}|{2:0.##}|{3:0.##},{4:0.##},{5:0.##}|{6:X8}|{7:0.###}|{8},{9}",
                rect.Width, rect.Height, radius, dx, dy, blur, shade.ToArgb(), scale, fx, fy);
            lock (Gate) {
                Bitmap art;
                if (!Cache.TryGetValue(key, out art)) {
                    int w = (int)Math.Ceiling(rect.Width * scale + fx) + 1, h = (int)Math.Ceiling(rect.Height * scale + fy) + 1;
                    if ((long)w * h > 16000000L) return;
                    art = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    using (var ag = Graphics.FromImage(art))
                    using (var path = SkinRenderer.RoundRect(0f, 0f, rect.Width, rect.Height, radius)) {
                        ag.TranslateTransform(fx, fy);
                        ag.ScaleTransform(scale, scale);
                        CompanionMaterial.InnerShadow(ag, path, dx, dy, blur, shade);
                    }
                    if (Cache.Count >= MaxEntries) {
                        foreach (var old in Cache.Values) old.Dispose();
                        Cache.Clear();
                    }
                    Cache[key] = art;
                }
                var saved = g.Save();
                try {
                    g.ResetTransform();
                    g.DrawImage(art, new Rectangle(x0, y0, art.Width, art.Height), 0, 0, art.Width, art.Height, GraphicsUnit.Pixel);
                } finally {
                    g.Restore(saved);
                }
            }
        }
    }

    internal static class SkinRenderer {
        internal static float AlignHalfPixel(float coord) {
            if (!SkinAnimationMath.IsFinite(coord)) return 0.5f;
            return (float)Math.Floor(coord) + 0.5f;
        }
        internal struct SkinThemeContext {
            internal bool IsLightSurface;
            internal Color PrimaryForeground;
            internal Color NeutralGauge;
            internal Color ChargeEmerald;
            internal Color HealthyEmerald;
            internal Color WarnAmber;
            internal Color LowRed;
            internal Color MutedColor;
            internal Color FirstAdaptSky;
            internal SkinTokens Tokens;
            internal bool HighContrast;
            internal bool IsV13;
            internal RectangleF CardRect;
            internal float CardRadius;
        }

        internal static string ResolveSemanticMode(ApiSnapshot snap) {
            if (snap == null || snap.VisualPreferences == null) return "neutral";
            return SkinColorParser.NormalizeSemanticColorMode(snap.VisualPreferences.SemanticColorMode);
        }

        internal static SkinThemeContext ResolveSkinThemeContext(SkinDocument doc) { return ResolveSkinThemeContext(doc, PluginAppearance.Night); }

        internal static SkinThemeContext ResolveSkinThemeContext(SkinDocument doc, PluginAppearance look) {
            bool v13 = doc != null && doc.IsV13;
            SkinTokens tokens = doc != null ? doc.EffectiveTokens(look.Dark) : null;
            if (v13 && look.HighContrast) {
                tokens.TextSecondary = tokens.TextPrimary;
                tokens.TextMuted = tokens.TextPrimary;
            }
            Color primaryFg = Color.FromArgb(255, 248, 250, 252);
            bool foundPrimary = false;
            if (doc != null && doc.DeviceTemplate != null) {
                for (int i = 0; i < doc.DeviceTemplate.Count; i++) {
                    var el = doc.DeviceTemplate[i];
                    if (el == null || !String.Equals(el.Type, "text", StringComparison.OrdinalIgnoreCase)) continue;
                    string txt = el.Text ?? "";
                    if (txt.IndexOf("{percent", StringComparison.OrdinalIgnoreCase) >= 0 || txt.IndexOf("{name", StringComparison.OrdinalIgnoreCase) >= 0) {
                        Color c;
                        if (!String.IsNullOrWhiteSpace(el.Color) && !SkinColorParser.IsSemanticToken(el.Color) && SkinColorParser.TryParseColorOrToken(el.Color, tokens, out c) && c.A >= 120) {
                            primaryFg = Color.FromArgb(255, c.R, c.G, c.B);
                            foundPrimary = true;
                            break;
                        }
                    }
                }
            }

            bool isLightSurface = false;
            if (doc != null && doc.IsAdaptive) {
                isLightSurface = !look.Dark;
            } else if (doc != null && doc.Canvas != null) {
                Color bg;
                if (SkinColorParser.TryParseColorOrToken(doc.Canvas.Background, tokens, out bg) && bg.A >= 120) {
                    int luma = (bg.R * 299 + bg.G * 587 + bg.B * 114) / 1000;
                    isLightSurface = luma > 165;
                } else if (foundPrimary) {
                    int fgLuma = (primaryFg.R * 299 + primaryFg.G * 587 + primaryFg.B * 114) / 1000;
                    isLightSurface = fgLuma < 100;
                }
            }

            if (!foundPrimary) {
                primaryFg = isLightSurface ? Color.FromArgb(255, 15, 23, 42) : Color.FromArgb(255, 248, 250, 252);
            }

            var theme = new SkinThemeContext {
                Tokens = tokens,
                HighContrast = look.HighContrast,
                IsV13 = v13,
                IsLightSurface = isLightSurface,
                PrimaryForeground = primaryFg,
                NeutralGauge = isLightSurface ? Color.FromArgb(255, 51, 65, 85) : Color.FromArgb(255, 203, 213, 225),
                ChargeEmerald = isLightSurface ? Color.FromArgb(255, 21, 128, 61) : Color.FromArgb(255, 52, 211, 153),
                HealthyEmerald = isLightSurface ? Color.FromArgb(255, 22, 163, 74) : Color.FromArgb(255, 52, 211, 153),
                WarnAmber = isLightSurface ? Color.FromArgb(255, 217, 119, 6) : Color.FromArgb(255, 245, 158, 11),
                LowRed = isLightSurface ? Color.FromArgb(255, 220, 38, 38) : Color.FromArgb(255, 239, 68, 68),
                MutedColor = isLightSurface ? Color.FromArgb(200, 100, 116, 139) : Color.FromArgb(200, 148, 163, 184),
                FirstAdaptSky = Color.FromArgb(255, 125, 211, 252)
            };
            if (v13) {
                theme.ChargeEmerald = TokenOr(tokens.Charging, theme.ChargeEmerald);
                theme.HealthyEmerald = TokenOr(tokens.Success, theme.HealthyEmerald);
                theme.WarnAmber = TokenOr(tokens.Warning, theme.WarnAmber);
                theme.LowRed = TokenOr(tokens.Danger, theme.LowRed);
            }
            return theme;
        }

        static Color TokenOr(string raw, Color fallback) {
            Color c;
            return SkinColorParser.TryParseHex(raw, out c) ? c : fallback;
        }
        internal static List<ApiDeviceSnapshot> SelectDevices(SkinDocument doc, ApiSnapshot snap) {
            var result = new List<ApiDeviceSnapshot>();
            if (doc == null || snap == null || snap.Devices == null) return result;
            var layout = doc.Layout ?? new SkinLayout();
            int max = Math.Max(1, Math.Min(SkinSecurity.MaxDevices, layout.MaxDevices > 0 ? layout.MaxDevices : 4));
            var filter = layout.FilterKinds;
            for (int i = 0; i < snap.Devices.Count && result.Count < max; i++) {
                var dev = snap.Devices[i];
                if (dev == null) continue;
                if (String.Equals(dev.Capability, "none", StringComparison.OrdinalIgnoreCase)) continue;
                if (filter != null && filter.Count > 0) {
                    bool match = false;
                    for (int f = 0; f < filter.Count; f++) {
                        if (String.Equals(filter[f], dev.Kind, StringComparison.OrdinalIgnoreCase)) { match = true; break; }
                    }
                    if (!match) continue;
                }
                result.Add(dev);
            }
            return result;
        }

        internal static Size ComputeLogicalSize(SkinDocument doc, ApiSnapshot snap, ApiConnectionState state, string reloadError = "") {
            if (doc == null) return new Size(240, 48);
            if (state == ApiConnectionState.WaitingForApi || state == ApiConnectionState.Unauthorized) {
                return new Size(300, 56);
            }
            bool hasStatusFooter = state == ApiConnectionState.Offline || !String.IsNullOrEmpty(reloadError);
            int statusExtra = hasStatusFooter ? 22 : 0;
            var canvas = doc.Canvas ?? new SkinCanvas();
            var layout = doc.Layout ?? new SkinLayout();
            int headerH = Math.Max(0, Math.Min(SkinSecurity.MaxHeaderHeight, layout.HeaderHeight));
            int footerH = Math.Max(0, Math.Min(SkinSecurity.MaxFooterHeight, layout.FooterHeight));
            string mode = (layout.Mode ?? "horizontal").ToLowerInvariant();
            if (mode == "absolute") {
                long absW = Math.Max(32L, (long)canvas.Width);
                long absH = Math.Max(20L, (long)canvas.Height) + statusExtra;
                return new Size(
                    (int)Math.Min(SkinSecurity.MaxCanvasDimension, absW),
                    (int)Math.Min(SkinSecurity.MaxCanvasDimension, absH));
            }

            var devices = SelectDevices(doc, snap);
            long pad = Math.Max(0, canvas.Padding);
            long gap = Math.Max(0, layout.Gap);
            long itemW = Math.Max(24, layout.ItemWidth);
            long itemH = Math.Max(18, layout.ItemHeight);

            long contentW, contentH;
            if (devices.Count == 0) {
                contentW = Math.Max(160L, itemW);
                contentH = Math.Max(32L, itemH);
            } else if (mode == "vertical") {
                contentW = itemW;
                contentH = (long)devices.Count * itemH + (long)(devices.Count - 1) * gap;
            } else if (mode == "grid") {
                long cols = Math.Max(1, Math.Min(layout.Columns > 0 ? layout.Columns : 2, devices.Count));
                long rows = ((long)devices.Count + cols - 1L) / cols;
                contentW = cols * itemW + (cols - 1L) * gap;
                contentH = rows * itemH + (rows - 1L) * gap;
            } else {
                contentW = (long)devices.Count * itemW + (long)(devices.Count - 1) * gap;
                contentH = itemH;
            }

            long w = Math.Max((long)canvas.Width, contentW + pad * 2L);
            long h = Math.Max((long)canvas.Height, (long)headerH + contentH + (long)footerH + pad * 2L) + statusExtra;
            return new Size(
                (int)Math.Min(SkinSecurity.MaxCanvasDimension, Math.Max(48L, w)),
                (int)Math.Min(SkinSecurity.MaxCanvasDimension, Math.Max(24L, h)));
        }

        static float SanitizeFontSize(float fontSize, float fallback = 12f) {
            if (!SkinAnimationMath.IsFinite(fontSize)) return fallback;
            return Math.Max(7f, Math.Min(256f, fontSize));
        }

        internal static void Paint(Graphics g, SizeF size, LoadedSkin skin, ApiSnapshot snap, ApiConnectionState state, string statusHint, bool clickThrough, bool tempUnlocked, string reloadError, SkinAnimationFrame animationFrame = null, IDictionary<string, Bitmap> devicePhotos = null, DateTime? nowUtcOverride = null, PluginAppearance? look = null, ChassisCache chassis = null) {
            if (g == null) return;
            float safeW = SkinAnimationMath.IsFinite(size.Width) ? Math.Max(4f, Math.Min(SkinSecurity.MaxCanvasDimension, size.Width)) : 240f;
            float safeH = SkinAnimationMath.IsFinite(size.Height) ? Math.Max(4f, Math.Min(SkinSecurity.MaxCanvasDimension, size.Height)) : 48f;
            size = new SizeF(safeW, safeH);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            if (state == ApiConnectionState.WaitingForApi || state == ApiConnectionState.Unauthorized) {
                PaintOnboardingCard(g, size, state, statusHint, clickThrough, tempUnlocked, look ?? PluginAppearance.Night);
                return;
            }

            var doc = skin != null ? skin.Document : null;
            if (doc == null) {
                PaintOnboardingCard(g, size, ApiConnectionState.WaitingForApi, PluginText.T("未加载皮肤文件"), clickThrough, tempUnlocked, look ?? PluginAppearance.Night);
                return;
            }

            DateTime nowUtc = nowUtcOverride ?? DateTime.UtcNow;
            SkinEntitlementDecision entitlement = SkinEntitlementGate.Evaluate(skin, snap, state, nowUtc);
            bool collectorActive = entitlement.CollectorFeaturesActive;
            bool downgradedCollector = entitlement.DowngradedToStaticGlass;
            bool isTrial = String.Equals(entitlement.EffectiveTier, "trial", StringComparison.OrdinalIgnoreCase);
            bool isLegacyClassic = SkinEntitlementGate.IsLegacySupporterClassic(skin);
            int allowedNodeRank = isTrial ? 3 : entitlement.EffectiveRank;

            var canvas = doc.Canvas ?? new SkinCanvas();
            var layout = doc.Layout ?? new SkinLayout();
            float rx = AlignHalfPixel(1f);
            float ry = AlignHalfPixel(1f);
            float rw = Math.Max(2f, (float)Math.Floor(size.Width) - 2f);
            float rh = Math.Max(2f, (float)Math.Floor(size.Height) - 2f);
            var rect = new RectangleF(rx, ry, rw, rh);
            float rawCorner = SkinAnimationMath.IsFinite(canvas.CornerRadius) ? Math.Max(0f, canvas.CornerRadius) : 0f;
            float radius = Math.Min(rawCorner, Math.Min(rect.Width, rect.Height) / 2f);
            string semanticMode = ResolveSemanticMode(snap);
            SkinThemeContext theme = ResolveSkinThemeContext(doc, look ?? PluginAppearance.Night);
            SkinTokens tokens = theme.Tokens;

            Color bg = Color.Transparent;
            SkinColorParser.TryParseColorOrToken(canvas.Background, tokens, out bg);
            Color bgEnd = Color.Transparent;
            bool hasBgGrad = !String.IsNullOrWhiteSpace(canvas.BackgroundEnd) && SkinColorParser.TryParseColorOrToken(canvas.BackgroundEnd, tokens, out bgEnd);
            Color border = Color.Transparent;
            SkinColorParser.TryParseColorOrToken(canvas.BorderColor, tokens, out border);
            Color innerHighlight = Color.Transparent;
            bool hasInnerHighlight = !String.IsNullOrWhiteSpace(canvas.InnerHighlightColor) && SkinColorParser.TryParseColorOrToken(canvas.InnerHighlightColor, tokens, out innerHighlight) && innerHighlight.A > 0;
            Color innerRim = Color.Transparent;
            bool hasInnerRim = !String.IsNullOrWhiteSpace(canvas.InnerRimColor) && SkinColorParser.TryParseColorOrToken(canvas.InnerRimColor, tokens, out innerRim) && innerRim.A > 0;

            // Anti-rename downgrade: unticketed collector skin falls back to neutral static glass surface.
            if (downgradedCollector) {
                bg = theme.IsLightSurface ? Color.FromArgb(228, 244, 247, 252) : Color.FromArgb(222, 20, 25, 35);
                hasBgGrad = false;
                border = theme.IsLightSurface ? Color.FromArgb(68, 15, 23, 42) : Color.FromArgb(52, 255, 255, 255);
                innerHighlight = theme.IsLightSurface ? Color.FromArgb(140, 255, 255, 255) : Color.FromArgb(44, 255, 255, 255);
                hasInnerHighlight = true;
                hasInnerRim = false;
            }

            var devices = SelectDevices(doc, snap);
            bool staleOffline = state == ApiConnectionState.Offline;
            int primitivesDrawn = 0;
            int headerH = Math.Max(0, Math.Min(SkinSecurity.MaxHeaderHeight, layout.HeaderHeight));
            var renderedDeviceIds = new HashSet<string>(StringComparer.Ordinal);
            ApiDeviceSnapshot firstDev = devices.Count > 0 ? devices[0] : null;
            var rootPlan = ResolveRootElementLayout(g, doc.Elements, size, Math.Max(0, canvas.Padding), firstDev, snap);
            theme.CardRect = rect;
            theme.CardRadius = radius;

            // Only the leading run of static elements joins the cached background, so nothing changes its place in the z-order.
            int staticRun = 0;
            string planKey = "";
            while (doc.Elements != null && staticRun < doc.Elements.Count && staticRun < SkinSecurity.MaxExpandedPrimitives && IsStaticElement(doc.Elements[staticRun])) {
                planKey += rootPlan[staticRun].Skip ? "-" : rootPlan[staticRun].Rect.ToString();
                staticRun++;
            }
            string cacheKey = skin.Serial + "|" + (downgradedCollector ? "g" : "") + (staleOffline ? "s" : "") + (clickThrough ? "t" : "") + (theme.IsLightSurface ? "L" : "D") + "|" + planKey;
            ChassisCache.Draw(g, size, chassis, "skin", allowedNodeRank, look ?? PluginAppearance.Night, cacheKey, delegate(Graphics cg, SizeF csz) {
                cg.SmoothingMode = SmoothingMode.AntiAlias;
                cg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                cg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                cg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                // A shadow deep enough for a dark card leaves a dirty rim around a bright one.
                int clampedShadowOpacity = Math.Max(0, Math.Min(100, canvas.ShadowOpacity));
                if (doc.IsAdaptive && theme.IsLightSurface) clampedShadowOpacity = Math.Min(clampedShadowOpacity, 28);
                if (clampedShadowOpacity > 0 && (bg.A > 16 || (hasBgGrad && bgEnd.A > 16))) {
                    int sa = Math.Min(80, clampedShadowOpacity * 70 / 100);
                    using (var sp = RoundRect(rect.X, rect.Y + 2f, rect.Width, rect.Height, radius))
                    using (var sb = new SolidBrush(Color.FromArgb(sa, 0, 0, 0))) {
                        cg.FillPath(sb, sp);
                    }
                }

                if (bg.A > 0 || (hasBgGrad && bgEnd.A > 0)) {
                    using (var p = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius)) {
                        FillPathSolidOrGradient(cg, p, rect, bg, hasBgGrad ? (Color?)bgEnd : null, canvas.GradientAngle);

                        // Static pre-composited texture overlay (cached tile brush; strictly tier-gated by RequiredRankForTexture).
                        string effectiveTexture = canvas.Texture ?? "none";
                        if (SkinEntitlementGate.RequiredRankForTexture(effectiveTexture) > allowedNodeRank) {
                            effectiveTexture = "none";
                        }
                        if (!downgradedCollector && !String.Equals(effectiveTexture, "none", StringComparison.OrdinalIgnoreCase)) {
                            var texBrush = SkinTextureCache.GetOrCreate(effectiveTexture, canvas.TextureOpacity, theme.IsLightSurface);
                            if (texBrush != null) {
                                FillTexture(cg, texBrush, p, effectiveTexture);
                            }
                        }

                        // Declarative collector accent effect (strictly tier-gated by RequiredRankForEffect)
                        if (!downgradedCollector && SkinEntitlementGate.IsCollectorEffect(canvas.Effect)
                            && SkinEntitlementGate.RequiredRankForEffect(canvas.Effect) <= allowedNodeRank) {
                            DrawCollectorCanvasEffect(cg, p, rect, radius, canvas.Effect, theme);
                        }
                    }
                } else if (!clickThrough) {
                    using (var p = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                    using (var b = new SolidBrush(Color.FromArgb(1, 0, 0, 0))) {
                        cg.FillPath(b, p);
                    }
                }

                // Dual-layer glass inner highlight & inner rim (0.5f half-pixel aligned)
                if ((hasInnerHighlight || hasInnerRim) && rect.Width > 8f && rect.Height > 8f) {
                    var innerRect = new RectangleF(rect.X + 1f, rect.Y + 1f, rect.Width - 2f, rect.Height - 2f);
                    float innerRad = Math.Max(0f, radius - 1f);
                    var savedState = cg.Save();
                    try {
                        using (var clipPath = RoundRect(innerRect.X, innerRect.Y, innerRect.Width, innerRect.Height, innerRad)) {
                            if (hasInnerRim) {
                                using (var rimPen = new Pen(innerRim, 1f)) {
                                    cg.DrawPath(rimPen, clipPath);
                                }
                            }
                            if (hasInnerHighlight) {
                                cg.SetClip(clipPath);
                                float topY = AlignHalfPixel(innerRect.Top);
                                using (var hp = new Pen(innerHighlight, 1f)) {
                                    cg.DrawLine(hp, innerRect.Left + innerRad * 0.35f, topY, innerRect.Right - innerRad * 0.35f, topY);
                                }
                            }
                        }
                    } finally {
                        cg.Restore(savedState);
                    }
                }

                if (!downgradedCollector && canvas.PrismBorder && allowedNodeRank >= 3 && rect.Width > 8f && rect.Height > 8f) {
                    DrawCollectorPrismBorder(cg, rect, radius, Math.Max(1.2f, Math.Min(3f, canvas.BorderWidth > 0f ? canvas.BorderWidth : 1.4f)));
                } else if (border.A > 0 && SkinAnimationMath.IsFinite(canvas.BorderWidth) && canvas.BorderWidth > 0f) {
                    using (var p = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                    using (var pen = new Pen(border, Math.Min(32f, canvas.BorderWidth))) {
                        cg.DrawPath(pen, p);
                    }
                }
                if (!downgradedCollector && canvas.BorderGradient != null) DrawBorderGradient(cg, rect, radius, canvas.BorderGradient, tokens);
                if (doc.IsV13 && theme.HighContrast && (bg.A > 0 || bgEnd.A > 0)) {
                    using (var p = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius)) CompanionMaterial.ContrastOutline(cg, p, !theme.IsLightSurface);
                }

                for (int i = 0; i < staticRun; i++) {
                    if (rootPlan[i].Skip) continue;
                    DrawElementSafe(cg, doc.Elements[i], 0f, 0f, size, true, null, snap, 0, skin, staleOffline, semanticMode, theme, null, 1.0f, rootPlan[i].Rect);
                }
            });
            primitivesDrawn += staticRun;

            // Static root elements (header / footer / full-canvas decorations such as HUD brackets & Nothing dots)
            if (doc.Elements != null) {
                for (int i = staticRun; i < doc.Elements.Count && primitivesDrawn < SkinSecurity.MaxExpandedPrimitives; i++) {
                    if (rootPlan[i].Skip) continue;
                    DrawElementSafe(g, doc.Elements[i], 0f, 0f, size, true, firstDev, snap, 0, skin, staleOffline, semanticMode, theme, animationFrame, 1.0f, rootPlan[i].Rect, devicePhotos);
                    primitivesDrawn++;
                }
            }

            // Repeated deviceTemplate elements (shifted down by layout.headerHeight)
            string mode = (layout.Mode ?? "horizontal").ToLowerInvariant();
            if (mode != "absolute" && doc.DeviceTemplate != null && doc.DeviceTemplate.Count > 0) {
                int pad = Math.Max(0, canvas.Padding);
                int gap = Math.Max(0, layout.Gap);
                int itemW = Math.Max(24, layout.ItemWidth);
                int itemH = Math.Max(18, layout.ItemHeight);
                float startY = pad + headerH;

                if (devices.Count == 0) {
                    string msg = staleOffline ? PluginText.T("MyFinder 主程序离线") : PluginText.T(layout.EmptyText ?? "暂无在线外设");
                    Color emptyFg = bg.A > 140 && (bg.R * 299 + bg.G * 587 + bg.B * 114) / 1000 > 165
                        ? Color.FromArgb(220, 30, 41, 59)
                        : Color.FromArgb(235, 241, 245, 249);
                    Color emptyHalo = emptyFg.R < 100 ? Color.Transparent : Color.FromArgb(190, 10, 14, 22);
                    if (doc.IsAdaptive) {
                        emptyFg = theme.PrimaryForeground;
                        emptyHalo = bg.A > 140 ? Color.Transparent : TokenOr(tokens.Halo, emptyHalo);
                    }
                    DrawContrastText(g, msg, new RectangleF(pad, startY, Math.Max(20f, size.Width - pad * 2), Math.Max(18f, size.Height - startY - pad)),
                        "Segoe UI", 12.5f, false, emptyFg, StringAlignment.Center, emptyHalo, emptyHalo.A > 0 ? 1.4f : 0f);
                } else {
                    int cols = mode == "grid" ? Math.Max(1, Math.Min(layout.Columns > 0 ? layout.Columns : 2, devices.Count)) : devices.Count;
                    var tileSize = new SizeF(itemW, itemH);
                    float tileRad = ResolveTileCornerRadius(doc, tileSize);
                    for (int d = 0; d < devices.Count; d++) {
                        float ox, oy;
                        if (mode == "vertical") {
                            ox = pad;
                            oy = startY + d * (itemH + gap);
                        } else if (mode == "grid") {
                            int c = d % cols;
                            int r = d / cols;
                            ox = pad + c * (itemW + gap);
                            oy = startY + r * (itemH + gap);
                        } else {
                            ox = pad + d * (itemW + gap);
                            oy = startY;
                        }
                        string devId = devices[d] != null ? (devices[d].Id ?? "") : "";
                        if (!String.IsNullOrEmpty(devId)) renderedDeviceIds.Add(devId);
                        float slotOpacity = animationFrame != null && !String.IsNullOrEmpty(devId)
                            ? animationFrame.GetSlotOpacityScale(devId)
                            : 1.0f;

                        for (int e = 0; e < doc.DeviceTemplate.Count && primitivesDrawn < SkinSecurity.MaxExpandedPrimitives; e++) {
                            DrawElementSafe(g, doc.DeviceTemplate[e], ox, oy, tileSize, false, devices[d], snap, d, skin, staleOffline, semanticMode, theme, animationFrame, slotOpacity, null, devicePhotos);
                            primitivesDrawn++;
                        }

                        if (animationFrame != null && !String.IsNullOrEmpty(devId)) {
                            DrawDeviceAnimationOverlay(g, new RectangleF(ox, oy, itemW, itemH), tileRad, devId, semanticMode, theme, animationFrame);
                        }
                    }
                }
            }

            if (animationFrame != null) {
                DrawUnmatchedCanvasAnimations(g, rect, radius, renderedDeviceIds, semanticMode, theme, animationFrame);
            }

            if (entitlement.RequiresCollectorEntitlement && entitlement.EffectiveTier == "trial" && !String.IsNullOrEmpty(entitlement.TrialBadgeText)) {
                DrawTrialBadgeOverlay(g, rect, entitlement.TrialBadgeText);
            }

            if (staleOffline) {
                DrawStatusFooter(g, size, PluginText.T("主程序离线 · 显示上次快照"), Color.FromArgb(210, 220, 38, 38));
            } else if (!String.IsNullOrEmpty(reloadError)) {
                DrawStatusFooter(g, size, PluginText.T("皮肤 JSON 有误 · 已保留旧版"), Color.FromArgb(215, 217, 119, 6));
            }

            if (tempUnlocked) {
                using (var p = RoundRect(rect.X + 0.5f, rect.Y + 0.5f, Math.Max(2f, rect.Width - 1f), Math.Max(2f, rect.Height - 1f), radius))
                using (var pen = new Pen(Color.FromArgb(225, 56, 189, 248), 1.6f) { DashStyle = DashStyle.Dash }) {
                    g.DrawPath(pen, p);
                }
            }
        }

        static void PaintOnboardingCard(Graphics g, SizeF size, ApiConnectionState state, string hint, bool clickThrough, bool tempUnlocked, PluginAppearance look) {
            bool day = !look.Dark;
            var rect = new RectangleF(1f, 1f, Math.Max(4f, size.Width - 2f), Math.Max(4f, size.Height - 2f));
            using (var path = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 12f)) {
                using (var bg = new SolidBrush(day ? Color.FromArgb(232, 247, 249, 252) : Color.FromArgb(205, 18, 24, 34))) g.FillPath(bg, path);
                using (var pen = new Pen(day ? Color.FromArgb(170, 2, 132, 199) : Color.FromArgb(140, 56, 189, 248), 1.2f)) g.DrawPath(pen, path);
            }
            string title = state == ApiConnectionState.Unauthorized ? PluginText.T("MyFinder 接口令牌已失效") : PluginText.T("等待 MyFinder 本机开放接口");
            string sub = !String.IsNullOrEmpty(hint) ? hint : PluginText.T("请在「控制中心 → 设置」开启本机只读开放接口");
            DrawContrastText(g, title, new RectangleF(14f, 8f, Math.Max(20f, size.Width - 28f), 20f), "Segoe UI", 12.5f, true, day ? Color.FromArgb(15, 23, 42) : Color.FromArgb(248, 250, 252), StringAlignment.Near, day ? Color.Transparent : Color.FromArgb(160, 0, 0, 0), 1f);
            DrawContrastText(g, sub, new RectangleF(14f, 29f, Math.Max(20f, size.Width - 28f), 18f), "Segoe UI", 10.5f, false, day ? Color.FromArgb(235, 71, 85, 105) : Color.FromArgb(210, 148, 163, 184), StringAlignment.Near, Color.Transparent, 0f);
            if (tempUnlocked) {
                using (var p = RoundRect(rect.X + 0.5f, rect.Y + 0.5f, Math.Max(2f, rect.Width - 1f), Math.Max(2f, rect.Height - 1f), 12f))
                using (var pen = new Pen(Color.FromArgb(225, 56, 189, 248), 1.6f) { DashStyle = DashStyle.Dash }) {
                    g.DrawPath(pen, p);
                }
            }
        }

        static void DrawTrialBadgeOverlay(Graphics g, RectangleF canvasRect, string badgeText) {
            if (g == null || String.IsNullOrEmpty(badgeText) || canvasRect.Width < 110f || canvasRect.Height < 28f) return;
            float pillW = Math.Min(canvasRect.Width - 16f, Math.Max(96f, MeasureTextWidth(g, badgeText, "Segoe UI", 9.5f, true) + 16f));
            float pillH = 17f;
            float x = canvasRect.Right - pillW - 8f;
            float y = canvasRect.Bottom - pillH - 6f;
            var r = new RectangleF(x, y, pillW, pillH);
            using (var p = RoundRect(r.X, r.Y, r.Width, r.Height, pillH / 2f)) {
                using (var bg = new LinearGradientBrush(r, Color.FromArgb(228, 28, 22, 14), Color.FromArgb(228, 42, 31, 16), 0f)) {
                    g.FillPath(bg, p);
                }
                using (var pen = new Pen(Color.FromArgb(200, 245, 208, 122), 1f)) {
                    g.DrawPath(pen, p);
                }
            }
            DrawContrastText(g, badgeText, r, "Segoe UI", 9.5f, true, Color.FromArgb(255, 254, 243, 199), StringAlignment.Center, Color.Transparent, 0f, true);
        }

        static void DrawCollectorPrismBorder(Graphics g, RectangleF rect, float radius, float width) {
            using (var p = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
            using (var lgb = new LinearGradientBrush(rect, Color.FromArgb(215, 56, 189, 248), Color.FromArgb(215, 244, 114, 182), 35f)) {
                var cb = new ColorBlend(4) {
                    Colors = new[] {
                        Color.FromArgb(215, 56, 189, 248),
                        Color.FromArgb(220, 167, 139, 250),
                        Color.FromArgb(215, 244, 114, 182),
                        Color.FromArgb(220, 250, 204, 21)
                    },
                    Positions = new[] { 0f, 0.36f, 0.72f, 1f }
                };
                lgb.InterpolationColors = cb;
                using (var pen = new Pen(lgb, width)) {
                    g.DrawPath(pen, p);
                }
            }
        }

        static void DrawCollectorCanvasEffect(Graphics g, GraphicsPath clipPath, RectangleF rect, float radius, string effect, SkinThemeContext theme) {
            string eff = (effect ?? "none").Trim().ToLowerInvariant();
            var saved = g.Save();
            try {
                g.SetClip(clipPath);
                if (theme.IsV13 && DrawAdaptiveCanvasEffect(g, clipPath, rect, eff, theme.IsLightSurface)) return;
                if (eff == "prismsweep" || eff == "holoprism") {
                    var band = new RectangleF(rect.X - rect.Width * 0.1f, rect.Y, rect.Width * 1.2f, rect.Height * 0.46f);
                    using (var lgb = new LinearGradientBrush(band, Color.FromArgb(eff == "holoprism" ? 42 : 28, 56, 189, 248), Color.FromArgb(0, 167, 139, 250), 25f)) {
                        var cb = new ColorBlend(3) {
                            Colors = new[] {
                                Color.FromArgb(0, 56, 189, 248),
                                Color.FromArgb(eff == "holoprism" ? 46 : 30, 167, 139, 250),
                                Color.FromArgb(0, 244, 114, 182)
                            },
                            Positions = new[] { 0f, 0.5f, 1f }
                        };
                        lgb.InterpolationColors = cb;
                        g.FillRectangle(lgb, band);
                    }
                } else if (eff == "champagnegold") {
                    // 18K champagne gold top micro-scale ruler ticks along top inner edge
                    using (var pen = new Pen(Color.FromArgb(95, 245, 208, 138), 1f)) {
                        float y0 = AlignHalfPixel(rect.Top + 3f);
                        for (float x = rect.Left + 18f; x < rect.Right - 18f; x += 8f) {
                            float h = (((int)x) % 24 == 0) ? 4f : 2f;
                            g.DrawLine(pen, AlignHalfPixel(x), y0, AlignHalfPixel(x), y0 + h);
                        }
                    }
                } else if (eff == "starpetals") {
                    using (var petalBr = new SolidBrush(Color.FromArgb(52, 251, 207, 232)))
                    using (var starBr = new SolidBrush(Color.FromArgb(92, 254, 240, 138))) {
                        float[,] pts = { { 0.86f, 0.18f, 5f }, { 0.92f, 0.34f, 3.5f }, { 0.78f, 0.12f, 3f }, { 0.14f, 0.84f, 4f } };
                        for (int i = 0; i < 4; i++) {
                            float cx = rect.Left + rect.Width * pts[i, 0];
                            float cy = rect.Top + rect.Height * pts[i, 1];
                            float s = pts[i, 2];
                            g.FillEllipse(i % 2 == 0 ? petalBr : starBr, cx - s, cy - s * 0.6f, s * 2f, s * 1.2f);
                            g.FillEllipse(i % 2 == 0 ? petalBr : starBr, cx - s * 0.6f, cy - s, s * 1.2f, s * 2f);
                        }
                    }
                } else if (eff == "hudreticle") {
                    using (var pen = new Pen(Color.FromArgb(72, 34, 211, 238), 1f)) {
                        float cx = AlignHalfPixel(rect.Right - 22f);
                        float cy = AlignHalfPixel(rect.Bottom - 18f);
                        g.DrawEllipse(pen, cx - 7f, cy - 7f, 14f, 14f);
                        g.DrawLine(pen, cx - 11f, cy, cx - 4f, cy);
                        g.DrawLine(pen, cx + 4f, cy, cx + 11f, cy);
                        g.DrawLine(pen, cx, cy - 11f, cx, cy - 4f);
                        g.DrawLine(pen, cx, cy + 4f, cx, cy + 11f);
                    }
                } else if (eff == "acousticwave") {
                    using (var pen = new Pen(Color.FromArgb(65, 245, 208, 138), 1.2f)) {
                        float baseY = rect.Bottom - 9f;
                        for (int i = 0; i < 14; i++) {
                            float x = AlignHalfPixel(rect.Left + 18f + i * 6f);
                            float amp = 2f + (float)Math.Abs(Math.Sin(i * 0.65)) * 5.5f;
                            g.DrawLine(pen, x, baseY - amp, x, baseY);
                        }
                    }
                } else if (eff == "splitflaprail") {
                    float midY = AlignHalfPixel(rect.Top + rect.Height * 0.5f);
                    using (var pen = new Pen(Color.FromArgb(70, 0, 0, 0), 1f)) {
                        g.DrawLine(pen, rect.Left + 6f, midY, rect.Right - 6f, midY);
                    }
                } else if (eff == "neobrutalframe") {
                    using (var br = new SolidBrush(Color.FromArgb(220, 250, 204, 21))) {
                        g.FillRectangle(br, rect.Left, rect.Top, rect.Width, 4f);
                    }
                }
            } finally {
                g.Restore(saved);
            }
        }

        // The v1.3 versions stay in the card's margins, so they never sit behind a reading, and are inked for both tones.
        // Returns false for effects that already work on any surface.
        static bool DrawAdaptiveCanvasEffect(Graphics g, GraphicsPath card, RectangleF rect, string eff, bool day) {
            if (eff == "prismsweep" || eff == "holoprism") {
                float k = eff == "holoprism" ? 1.5f : 1f;
                CompanionMaterial.FillStops(g, card, 24f, CompanionMaterial.P(0f, 0.18f, 0.34f, 0.5f, 1f), new[] {
                    Color.FromArgb(0, 56, 189, 248), Color.FromArgb((int)(20 * k), 56, 189, 248),
                    Color.FromArgb((int)(28 * k), 167, 139, 250), Color.FromArgb((int)(16 * k), 244, 114, 182), Color.FromArgb(0, 244, 114, 182)
                });
                return true;
            }
            if (eff == "starpetals") {
                using (var petal = new SolidBrush(day ? Color.FromArgb(120, 219, 39, 119) : Color.FromArgb(140, 251, 207, 232)))
                using (var star = new SolidBrush(day ? Color.FromArgb(150, 202, 138, 4) : Color.FromArgb(170, 254, 240, 138))) {
                    float[,] spots = { { rect.Right - 137f, rect.Top + 16f, 3f }, { rect.Right - 143f, rect.Top + 25f, 1.8f }, { rect.Right - 6f, rect.Top + 40f, 1.8f }, { rect.Left + 6f, rect.Bottom - 30f, 2f } };
                    for (int i = 0; i < 4; i++) {
                        float s = spots[i, 2];
                        var brush = i % 2 == 0 ? petal : star;
                        g.FillEllipse(brush, spots[i, 0] - s, spots[i, 1] - s * 0.42f, s * 2f, s * 0.84f);
                        g.FillEllipse(brush, spots[i, 0] - s * 0.42f, spots[i, 1] - s, s * 0.84f, s * 2f);
                    }
                }
                return true;
            }
            if (eff == "hudreticle") {
                using (var pen = new Pen(day ? Color.FromArgb(120, 15, 23, 42) : Color.FromArgb(130, 226, 232, 240), 1f)) {
                    float[] xs = { AlignHalfPixel(rect.Left + 7f), AlignHalfPixel(rect.Right - 8f) }, ys = { AlignHalfPixel(rect.Top + 46f), AlignHalfPixel(rect.Bottom - 26f) };
                    foreach (float x in xs) foreach (float y in ys) {
                        g.DrawLine(pen, x - 2.5f, y, x + 2.5f, y);
                        g.DrawLine(pen, x, y - 2.5f, x, y + 2.5f);
                    }
                }
                return true;
            }
            if (eff == "champagnegold" || eff == "acousticwave") {
                if (!day) return false;
                using (var pen = new Pen(Color.FromArgb(120, 122, 78, 12), 1f)) {
                    if (eff == "champagnegold") {
                        float top = AlignHalfPixel(rect.Top + 3f);
                        for (float x = rect.Left + 18f; x < rect.Right - 18f; x += 8f) g.DrawLine(pen, AlignHalfPixel(x), top, AlignHalfPixel(x), top + (((int)x) % 24 == 0 ? 4f : 2f));
                    } else {
                        for (int i = 0; i < 14; i++) {
                            float x = AlignHalfPixel(rect.Left + 18f + i * 6f);
                            g.DrawLine(pen, x, rect.Bottom - 11f - (float)Math.Abs(Math.Sin(i * 0.65)) * 5.5f, x, rect.Bottom - 9f);
                        }
                    }
                }
                return true;
            }
            if (eff == "splitflaprail") {
                using (var pen = new Pen(day ? Color.FromArgb(56, 20, 24, 30) : Color.FromArgb(120, 0, 0, 0), 1.4f)) {
                    g.DrawLine(pen, rect.Left + 6f, rect.Top + 40f, rect.Left + 6f, rect.Bottom - 14f);
                    g.DrawLine(pen, rect.Right - 6f, rect.Top + 40f, rect.Right - 6f, rect.Bottom - 14f);
                }
                return true;
            }
            return false;
        }

        static void DrawStatusFooter(Graphics g, SizeF size, string label, Color bg) {
            float barH = 18f;
            float w = Math.Max(80f, size.Width - 16f);
            var r = new RectangleF((size.Width - w) / 2f, Math.Max(4f, size.Height - barH - 4f), w, barH);
            using (var path = RoundRect(r.X, r.Y, r.Width, r.Height, 9f))
            using (var br = new SolidBrush(bg)) {
                g.FillPath(br, path);
            }
            DrawContrastText(g, label, r, "Segoe UI", 10f, true, Color.White, StringAlignment.Center, Color.Transparent, 0f);
        }

        internal struct ResolvedRootElement {
            internal bool Skip;
            internal RectangleF Rect;
        }

        internal static ResolvedRootElement[] ResolveRootElementLayout(Graphics g, List<SkinElement> elements, SizeF canvasSize, int canvasPadding, ApiDeviceSnapshot firstDev, ApiSnapshot snap) {
            int count = elements != null ? elements.Count : 0;
            var plan = new ResolvedRootElement[count];
            if (count == 0) return plan;

            bool[] isRight = new bool[count];
            bool[] isDecor = new bool[count];
            bool[] visible = new bool[count];
            float[] minLeftRightEdge = new float[count];

            for (int i = 0; i < count; i++) {
                var el = elements[i];
                if (el == null || !SkinTemplateEngine.MatchesCondition(el.VisibleWhen, firstDev, 0)) {
                    plan[i].Skip = true;
                    continue;
                }
                visible[i] = true;
                var rect = ResolveElementRect(el, 0f, 0f, canvasSize, true);
                plan[i].Rect = rect;
                string t = (el.Type ?? "").ToLowerInvariant();
                if (t == "brackets" || t == "line" || t == "haze") {
                    isDecor[i] = true;
                    continue;
                }
                string anc = (el.Anchor ?? "topleft").ToLowerInvariant();
                isRight[i] = anc == "topright" || anc == "bottomright";
                if (!isRight[i]) {
                    if (t == "text") {
                        float measuredW = MeasureTextWidth(g, SkinTemplateEngine.Expand(el.Text, firstDev, snap, 0), el.FontFamily, el.FontSize, el.Bold);
                        float configuredW = rect.Width > 0f ? rect.Width : 120f;
                        float visualW = Math.Max(16f, Math.Min(configuredW, measuredW + 4f));
                        float minReadable = Math.Min(visualW, 56f);
                        minLeftRightEdge[i] = rect.X + minReadable;
                    } else {
                        minLeftRightEdge[i] = rect.Right;
                    }
                }
            }

            // Pass 1: Skip right-anchored root elements that would collide with any left-anchored element in the same vertical band
            for (int i = 0; i < count; i++) {
                if (!visible[i] || isDecor[i] || !isRight[i]) continue;
                var rRect = plan[i].Rect;
                for (int j = 0; j < count; j++) {
                    if (!visible[j] || isDecor[j] || isRight[j]) continue;
                    var lRect = plan[j].Rect;
                    float overlapY = Math.Min(rRect.Bottom, lRect.Bottom) - Math.Max(rRect.Top, lRect.Top);
                    if (overlapY <= 2f) continue;
                    float padGap = String.Equals(elements[j].Type, "text", StringComparison.OrdinalIgnoreCase) ? 6f : 4f;
                    if (rRect.Left < minLeftRightEdge[j] + padGap) {
                        plan[i].Skip = true;
                        break;
                    }
                }
            }

            // Keep overlapping right-anchored pill + text pairs atomic (never leave orphaned text without its pill)
            bool propagated = true;
            while (propagated) {
                propagated = false;
                for (int i = 0; i < count; i++) {
                    if (!visible[i] || isDecor[i] || !isRight[i] || plan[i].Skip) continue;
                    for (int j = 0; j < count; j++) {
                        if (!visible[j] || isDecor[j] || !isRight[j] || !plan[j].Skip) continue;
                        if (plan[i].Rect.IntersectsWith(plan[j].Rect)) {
                            plan[i].Skip = true;
                            propagated = true;
                            break;
                        }
                    }
                }
            }

            // Pass 2: Clamp left-anchored root text width so it never collides with surviving right-anchored elements or bleeds past canvas right edge
            float edgePad = Math.Max(6f, canvasPadding);
            for (int i = 0; i < count; i++) {
                if (!visible[i] || isDecor[i] || isRight[i] || plan[i].Skip) continue;
                if (!String.Equals(elements[i].Type, "text", StringComparison.OrdinalIgnoreCase)) continue;
                var lRect = plan[i].Rect;
                float maxRight = canvasSize.Width - edgePad;
                for (int j = 0; j < count; j++) {
                    if (!visible[j] || isDecor[j] || !isRight[j] || plan[j].Skip) continue;
                    var rRect = plan[j].Rect;
                    float overlapY = Math.Min(rRect.Bottom, lRect.Bottom) - Math.Max(rRect.Top, lRect.Top);
                    if (overlapY <= 2f) continue;
                    if (rRect.Left > lRect.X) maxRight = Math.Min(maxRight, rRect.Left - 6f);
                }
                float configuredW = lRect.Width > 0f ? lRect.Width : 120f;
                float clampedW = Math.Max(16f, Math.Min(configuredW, maxRight - lRect.X));
                plan[i].Rect = new RectangleF(lRect.X, lRect.Y, clampedW, lRect.Height);
            }

            return plan;
        }

        internal static Font CreateFontSafe(string fontFamily, float px, bool bold) {
            string fam = String.IsNullOrWhiteSpace(fontFamily) ? "Segoe UI" : fontFamily;
            FontStyle style = bold ? FontStyle.Bold : FontStyle.Regular;
            try {
                return new Font(fam, px, style, GraphicsUnit.Pixel);
            } catch (ArgumentException) {
                if (style != FontStyle.Regular) {
                    try { return new Font(fam, px, FontStyle.Regular, GraphicsUnit.Pixel); }
                    catch (ArgumentException ex) { Debug.WriteLine("CreateFontSafe regular fallback: " + ex.Message); }
                }
                try { return new Font("Segoe UI", px, style, GraphicsUnit.Pixel); }
                catch (ArgumentException) { return new Font("Segoe UI", px, FontStyle.Regular, GraphicsUnit.Pixel); }
            }
        }

        static float MeasureTextWidth(Graphics g, string text, string fontFamily, float fontSize, bool bold) {
            if (String.IsNullOrEmpty(text)) return 0f;
            float px = SanitizeFontSize(fontSize);
            if (g == null) return text.Length * px * 0.72f;
            using (var font = CreateFontSafe(fontFamily, px, bold))
            using (var sf = StringFormat.GenericTypographic) {
                return g.MeasureString(text, font, 1000, sf).Width;
            }
        }

        static void DrawElementSafe(Graphics g, SkinElement el, float ox, float oy, SizeF containerSize, bool isRoot, ApiDeviceSnapshot dev, ApiSnapshot snap, int deviceIndex, LoadedSkin skin, bool staleOffline, string semanticMode, SkinThemeContext theme, SkinAnimationFrame animationFrame, float slotOpacity, RectangleF? rectOverride = null, IDictionary<string, Bitmap> devicePhotos = null) {
            if (el == null) return;
            try {
                DrawElement(g, el, ox, oy, containerSize, isRoot, dev, snap, deviceIndex, skin, staleOffline, semanticMode, theme, animationFrame, slotOpacity, rectOverride, devicePhotos);
            } catch (Exception ex) {
                Debug.WriteLine("SkinRenderer.DrawElement skipped (" + (el.Type ?? "?") + "): " + ex.GetType().Name);
            }
        }

        static RectangleF ResolveElementRect(SkinElement el, float ox, float oy, SizeF containerSize, bool isRoot) {
            float w = el.Width;
            float h = el.Height;
            if (el.Type == "brackets") {
                if (w <= 0f) w = Math.Max(8f, containerSize.Width - el.X * 2f);
                if (h <= 0f) h = Math.Max(8f, containerSize.Height - el.Y * 2f);
            } else if (el.Type == "line") {
                if (w <= 0f && h <= 0f) w = Math.Max(4f, containerSize.Width - el.X * 2f);
            } else if (el.Type == "dots") {
                if (w <= 0f) w = el.Cols * el.DotSize + Math.Max(0, el.Cols - 1) * el.DotGap;
                if (h <= 0f) h = el.Rows * el.DotSize + Math.Max(0, el.Rows - 1) * el.DotGap;
            }
            w = Math.Max(0f, w);
            h = Math.Max(0f, h);

            float x = ox + el.X;
            float y = oy + el.Y;
            if (isRoot) {
                string anc = (el.Anchor ?? "topleft").ToLowerInvariant();
                if (anc == "topright" || anc == "bottomright") x = containerSize.Width - el.X - w;
                if (anc == "bottomleft" || anc == "bottomright") y = containerSize.Height - el.Y - h;
            }
            return new RectangleF(x, y, w, h);
        }

        static void DrawElement(Graphics g, SkinElement el, float ox, float oy, SizeF containerSize, bool isRoot, ApiDeviceSnapshot dev, ApiSnapshot snap, int deviceIndex, LoadedSkin skin, bool staleOffline, string semanticMode, SkinThemeContext theme, SkinAnimationFrame animationFrame, float slotOpacity, RectangleF? rectOverride = null, IDictionary<string, Bitmap> devicePhotos = null) {
            if (String.Equals(el.Type, "noop", StringComparison.OrdinalIgnoreCase)) return;
            if (!SkinTemplateEngine.MatchesCondition(el.VisibleWhen, dev, deviceIndex)) return;

            var tokens = theme.Tokens;
            var rect = rectOverride.HasValue ? rectOverride.Value : ResolveElementRect(el, ox, oy, containerSize, isRoot);
            float alphaMul = Math.Max(0f, Math.Min(1f, el.Opacity)) * (staleOffline ? 0.58f : 1f) * Math.Max(0f, Math.Min(1f, slotOpacity));
            if (alphaMul <= 0.01f) return;

            float chargePulse = 0f;
            if (animationFrame != null && dev != null && !String.IsNullOrEmpty(dev.Id)) {
                float cp;
                if (animationFrame.TryGetActive(dev.Id, SkinMicroEventKind.ChargingStarted, out cp)) {
                    chargePulse = SkinAnimationMath.BellPulse(cp, 0.25f);
                }
            }

            switch (el.Type) {
                case "rect":
                case "pill": {
                    float rad = el.Type == "pill" ? Math.Min(rect.Width, rect.Height) / 2f : Math.Min(el.CornerRadius, Math.Min(rect.Width, rect.Height) / 2f);
                    Color plate = SkinColorParser.Resolve(el.Fill, dev, el.ColorStops, Color.Transparent, tokens);
                    // A solid plate stays solid while the main app is away; fading it would let its own hard shadow show through.
                    float plateMul = staleOffline && plate.A == 255 && skin != null && skin.Document.IsV13 ? alphaMul / 0.58f : alphaMul;
                    Color fill = ScaleAlpha(plate, plateMul);
                    Color? fillEnd = null;
                    if (!String.IsNullOrWhiteSpace(el.FillEnd)) {
                        fillEnd = ScaleAlpha(SkinColorParser.Resolve(el.FillEnd, dev, null, plate, tokens), plateMul);
                    }
                    Color stroke = ScaleAlpha(SkinColorParser.Resolve(el.Stroke, dev, el.ColorStops, Color.Transparent, tokens), alphaMul);
                    if (rect.Width > 0.5f && rect.Height > 0.5f) {
                        var aligned = stroke.A > 0 && el.StrokeWidth <= 1.25f
                            ? new RectangleF(AlignHalfPixel(rect.X), AlignHalfPixel(rect.Y), Math.Max(1f, (float)Math.Floor(rect.Width)), Math.Max(1f, (float)Math.Floor(rect.Height)))
                            : rect;
                        using (var path = RoundRect(aligned.X, aligned.Y, aligned.Width, aligned.Height, rad)) {
                            if (fill.A > 0 || (fillEnd.HasValue && fillEnd.Value.A > 0)) {
                                FillPathSolidOrGradient(g, path, aligned, fill, fillEnd, el.GradientAngle);
                            }
                            DrawRecess(g, el, aligned, rad, dev, alphaMul, theme);
                            if (stroke.A > 0 && el.StrokeWidth > 0f) using (var pen = new Pen(stroke, el.StrokeWidth)) g.DrawPath(pen, path);
                        }
                    }
                    break;
                }
                case "haze": {
                    Color glow = ScaleAlpha(SkinColorParser.Resolve(!String.IsNullOrWhiteSpace(el.Color) ? el.Color : el.Fill, dev, el.ColorStops, Color.Transparent, tokens), alphaMul);
                    if (isRoot) FillHaze(g, theme.CardRect, theme.CardRadius, rect, glow);
                    else FillHaze(g, new RectangleF(ox, oy, containerSize.Width, containerSize.Height), ResolveTileCornerRadius(skin != null ? skin.Document : null, containerSize), rect, glow);
                    break;
                }
                case "line": {
                    Color col = ScaleAlpha(SkinColorParser.Resolve(!String.IsNullOrWhiteSpace(el.Color) ? el.Color : el.Stroke, dev, el.ColorStops, Color.FromArgb(90, 255, 255, 255), tokens), alphaMul);
                    if (col.A <= 0) break;
                    float x1 = AlignHalfPixel(rect.X);
                    float y1 = AlignHalfPixel(rect.Y);
                    float x2 = rect.Width >= rect.Height ? AlignHalfPixel(rect.Right) : x1;
                    float y2 = rect.Width >= rect.Height ? y1 : AlignHalfPixel(rect.Bottom);
                    if (Math.Abs(x2 - x1) < 0.5f && Math.Abs(y2 - y1) < 0.5f) break;
                    if (!String.IsNullOrWhiteSpace(el.FillEnd)) {
                        Color endCol = ScaleAlpha(SkinColorParser.Resolve(el.FillEnd, dev, null, col, tokens), alphaMul);
                        var gradRect = new RectangleF(Math.Min(x1, x2) - 1f, Math.Min(y1, y2) - 1f, Math.Max(2f, Math.Abs(x2 - x1) + 2f), Math.Max(2f, Math.Abs(y2 - y1) + 2f));
                        using (var lgb = new LinearGradientBrush(gradRect, col, endCol, rect.Width >= rect.Height ? 0f : 90f))
                        using (var pen = new Pen(lgb, Math.Max(0.75f, el.StrokeWidth))) {
                            g.DrawLine(pen, x1, y1, x2, y2);
                        }
                    } else {
                        using (var pen = new Pen(col, Math.Max(0.75f, el.StrokeWidth))) {
                            g.DrawLine(pen, x1, y1, x2, y2);
                        }
                    }
                    break;
                }
                case "brackets": {
                    if (rect.Width < 8f || rect.Height < 8f) break;
                    Color col = ScaleAlpha(SkinColorParser.Resolve(!String.IsNullOrWhiteSpace(el.Color) ? el.Color : el.Stroke, dev, el.ColorStops, Color.FromArgb(255, 34, 211, 238), tokens), alphaMul);
                    if (col.A <= 0) break;
                    float arm = Math.Min(el.ArmLength, Math.Min(rect.Width, rect.Height) / 3f);
                    float sw = Math.Max(1f, el.StrokeWidth);
                    using (var pen = new Pen(col, sw) { StartCap = LineCap.Square, EndCap = LineCap.Square }) {
                        // Top-left
                        g.DrawLine(pen, rect.Left, rect.Top + arm, rect.Left, rect.Top);
                        g.DrawLine(pen, rect.Left, rect.Top, rect.Left + arm, rect.Top);
                        // Top-right
                        g.DrawLine(pen, rect.Right - arm, rect.Top, rect.Right, rect.Top);
                        g.DrawLine(pen, rect.Right, rect.Top, rect.Right, rect.Top + arm);
                        // Bottom-left
                        g.DrawLine(pen, rect.Left, rect.Bottom - arm, rect.Left, rect.Bottom);
                        g.DrawLine(pen, rect.Left, rect.Bottom, rect.Left + arm, rect.Bottom);
                        // Bottom-right
                        g.DrawLine(pen, rect.Right - arm, rect.Bottom, rect.Right, rect.Bottom);
                        g.DrawLine(pen, rect.Right, rect.Bottom, rect.Right, rect.Bottom - arm);
                    }
                    break;
                }
                case "dots": {
                    Color col = ScaleAlpha(SkinColorParser.Resolve(!String.IsNullOrWhiteSpace(el.Color) ? el.Color : el.Fill, dev, el.ColorStops, Color.FromArgb(72, 255, 255, 255), tokens), alphaMul);
                    if (col.A <= 0) break;
                    float ds = el.DotSize;
                    float step = ds + el.DotGap;
                    using (var br = new SolidBrush(col)) {
                        for (int r = 0; r < el.Rows; r++) {
                            for (int c = 0; c < el.Cols; c++) {
                                g.FillEllipse(br, rect.X + c * step, rect.Y + r * step, ds, ds);
                            }
                        }
                    }
                    break;
                }
                case "text": {
                    string text = SkinTemplateEngine.Expand(el.Text, dev, snap, deviceIndex);
                    Color fg = (!isRoot && IsBatteryTextElement(el))
                        ? ResolveBatteryTextColor(el, dev, alphaMul, semanticMode, theme, chargePulse, tokens)
                        : ScaleAlpha(SkinColorParser.Resolve(el.Color, dev, el.ColorStops, theme.PrimaryForeground, tokens), alphaMul);
                    Color halo = ScaleAlpha(SkinColorParser.Resolve(el.HaloColor, dev, null, Color.Transparent, tokens), alphaMul);
                    StringAlignment align = String.Equals(el.Align, "center", StringComparison.OrdinalIgnoreCase) ? StringAlignment.Center
                        : String.Equals(el.Align, "right", StringComparison.OrdinalIgnoreCase) ? StringAlignment.Far
                        : StringAlignment.Near;
                    if (rect.Width < 1f) rect.Width = 120f;
                    if (rect.Height < 1f) rect.Height = el.FontSize + 6f;
                    DrawContrastText(g, text, rect, el.FontFamily, el.FontSize, el.Bold, fg, align, halo, el.HaloWidth, ShouldFitWithoutEllipsis(el, text));
                    break;
                }
                case "bar": {
                    if (rect.Width < 2f || rect.Height < 2f) break;
                    Color track = ScaleAlpha(SkinColorParser.Resolve(el.TrackColor, dev, null, Color.FromArgb(95, 148, 163, 184), tokens), alphaMul);
                    ApiDeviceSnapshot metric = MetricSource(el, dev);
                    bool ownColor;
                    Color fill = ResolveBatteryMetricColor(el, metric, alphaMul, semanticMode, theme, chargePulse, tokens, out ownColor);
                    // The skin's end colour belongs to its own start colour; a state colour shades itself instead.
                    Color? fillEnd = null;
                    if (!String.IsNullOrWhiteSpace(el.FillEnd)) {
                        fillEnd = ownColor
                            ? ScaleAlpha(SkinColorParser.Resolve(el.FillEnd, metric, null, fill, tokens), alphaMul)
                            : CompanionMaterial.Mix(fill, Color.FromArgb(fill.A, Color.White), 0.28f);
                    }
                    float ratio = (metric != null && metric.Percent.HasValue) ? Math.Max(0f, Math.Min(100, metric.Percent.Value)) / 100f : 0f;
                    if (el.BarStyle == "tube") {
                        DrawTubeBar(g, el, rect, ratio, fill, fillEnd ?? CompanionMaterial.Mix(fill, Color.FromArgb(fill.A, Color.White), 0.28f), track, alphaMul, theme);
                        break;
                    }

                    if (el.Segments > 1) {
                        int segCount = Math.Min(SkinSecurity.MaxBarSegments, el.Segments);
                        float rawGap = SkinAnimationMath.IsFinite(el.SegmentGap) ? Math.Max(0f, el.SegmentGap) : 0f;
                        float gap = Math.Min(rawGap, rect.Width / Math.Max(2, segCount * 2));
                        float segW = (rect.Width - gap * (segCount - 1)) / segCount;
                        if (segW < 1.5f) break;
                        int lit = ratio <= 0f ? 0 : Math.Max(1, (int)Math.Round(ratio * segCount));
                        float segRad = Math.Min(el.CornerRadius, Math.Min(segW, rect.Height) / 2f);
                        for (int s = 0; s < segCount; s++) {
                            var sr = new RectangleF(rect.X + s * (segW + gap), rect.Y, segW, rect.Height);
                            if (el.BarStyle == "segments") {
                                DrawSegmentCell(g, sr, segRad, s < lit, fill, fillEnd ?? CompanionMaterial.Mix(fill, Color.FromArgb(fill.A, Color.White), 0.28f), String.IsNullOrWhiteSpace(el.TrackColor) ? (Color?)null : track, alphaMul, theme);
                                continue;
                            }
                            using (var sp = RoundRect(sr.X, sr.Y, sr.Width, sr.Height, segRad)) {
                                if (s < lit) FillPathSolidOrGradient(g, sp, sr, fill, fillEnd, el.GradientAngle);
                                else using (var tb = new SolidBrush(track)) g.FillPath(tb, sp);
                            }
                        }
                        break;
                    }

                    float rad = Math.Min(el.CornerRadius > 0f ? el.CornerRadius : Math.Min(rect.Width, rect.Height) / 2f, Math.Min(rect.Width, rect.Height) / 2f);
                    using (var trackPath = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, rad))
                    using (var tb = new SolidBrush(track)) {
                        g.FillPath(tb, trackPath);
                    }
                    DrawRecess(g, el, rect, rad, dev, alphaMul, theme);
                    if (ratio > 0.005f) {
                        RectangleF fillRect;
                        string dir = (el.Direction ?? "ltr").ToLowerInvariant();
                        if (dir == "btt") {
                            float fh = Math.Max(2f, rect.Height * ratio);
                            fillRect = new RectangleF(rect.X, rect.Bottom - fh, rect.Width, fh);
                        } else if (dir == "rtl") {
                            float fw = Math.Max(2f, rect.Width * ratio);
                            fillRect = new RectangleF(rect.Right - fw, rect.Y, fw, rect.Height);
                        } else {
                            float fw = Math.Max(2f, rect.Width * ratio);
                            fillRect = new RectangleF(rect.X, rect.Y, fw, rect.Height);
                        }
                        float fr = Math.Min(rad, Math.Min(fillRect.Width, fillRect.Height) / 2f);
                        using (var fp = RoundRect(fillRect.X, fillRect.Y, fillRect.Width, fillRect.Height, fr)) {
                            FillPathSolidOrGradient(g, fp, fillRect, fill, fillEnd, el.GradientAngle);
                        }
                    }
                    break;
                }
                case "ring": {
                    float diameter = Math.Min(rect.Width, rect.Height);
                    if (diameter < 6f) break;
                    float stroke = Math.Max(1.5f, Math.Min(diameter / 3f, el.StrokeWidth > 0f ? el.StrokeWidth : 3.5f));
                    var arcRect = new RectangleF(rect.X + (rect.Width - diameter) / 2f + stroke / 2f, rect.Y + (rect.Height - diameter) / 2f + stroke / 2f, diameter - stroke, diameter - stroke);
                    Color track = ScaleAlpha(SkinColorParser.Resolve(el.TrackColor, dev, null, Color.FromArgb(95, 148, 163, 184), tokens), alphaMul);
                    ApiDeviceSnapshot metric = MetricSource(el, dev);
                    bool ownColor;
                    Color fill = ResolveBatteryMetricColor(el, metric, alphaMul, semanticMode, theme, chargePulse, tokens, out ownColor);
                    using (var tPen = new Pen(track, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        g.DrawArc(tPen, arcRect, el.StartAngle, el.SweepAngle);
                    }
                    if (metric != null && metric.Percent.HasValue) {
                        float ratio = Math.Max(0f, Math.Min(100, metric.Percent.Value)) / 100f;
                        float sweep = el.SweepAngle * ratio;
                        if (Math.Abs(sweep) >= 1f) {
                            using (var fPen = new Pen(fill, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                                g.DrawArc(fPen, arcRect, el.StartAngle, sweep);
                            }
                        }
                    }
                    if (el.Ticks > 1) {
                        int tickCount = Math.Min(SkinSecurity.MaxRingTicks, el.Ticks);
                        float cx = arcRect.X + arcRect.Width / 2f;
                        float cy = arcRect.Y + arcRect.Height / 2f;
                        float outerR = arcRect.Width / 2f + stroke * 0.65f;
                        float innerR = Math.Max(2f, outerR - 3f);
                        Color tickCol = ScaleAlpha(SkinColorParser.Resolve(!String.IsNullOrWhiteSpace(el.Stroke) ? el.Stroke : el.TrackColor, dev, null, Color.FromArgb(130, 120, 113, 108), tokens), alphaMul);
                        using (var tickPen = new Pen(tickCol, 1f)) {
                            for (int t = 0; t < tickCount; t++) {
                                double deg = el.StartAngle + el.SweepAngle * (t / (double)(tickCount - 1));
                                double radAngle = deg * Math.PI / 180.0;
                                float cos = (float)Math.Cos(radAngle);
                                float sin = (float)Math.Sin(radAngle);
                                g.DrawLine(tickPen, cx + innerR * cos, cy + innerR * sin, cx + outerR * cos, cy + outerR * sin);
                            }
                        }
                    }
                    break;
                }
                case "icon": {
                    bool showPhotos = snap != null && snap.VisualPreferences != null && snap.VisualPreferences.ShowDevicePhotos;
                    Bitmap photoBmp = null;
                    if (showPhotos && dev != null && !String.IsNullOrEmpty(dev.Id) && devicePhotos != null && devicePhotos.TryGetValue(dev.Id, out photoBmp) && photoBmp != null && rect.Width >= 8f && rect.Height >= 8f && photoBmp.Width > 0 && photoBmp.Height > 0) {
                        double sc = Math.Min((double)rect.Width / photoBmp.Width, (double)rect.Height / photoBmp.Height);
                        float dw = Math.Max(1f, (float)(photoBmp.Width * sc));
                        float dh = Math.Max(1f, (float)(photoBmp.Height * sc));
                        var dest = new RectangleF(rect.X + (rect.Width - dw) / 2f, rect.Y + (rect.Height - dh) / 2f, dw, dh);
                        if (alphaMul >= 0.99f) {
                            g.DrawImage(photoBmp, dest);
                        } else {
                            var cm = new System.Drawing.Imaging.ColorMatrix { Matrix33 = alphaMul };
                            using (var ia = new System.Drawing.Imaging.ImageAttributes()) {
                                ia.SetColorMatrix(cm);
                                g.DrawImage(photoBmp, Rectangle.Round(dest), 0, 0, photoBmp.Width, photoBmp.Height, GraphicsUnit.Pixel, ia);
                            }
                        }
                        break;
                    }
                    string iconKind = !String.IsNullOrWhiteSpace(el.Icon) && !String.Equals(el.Icon, "auto", StringComparison.OrdinalIgnoreCase)
                        ? el.Icon.Trim().ToLowerInvariant()
                        : (dev != null ? (dev.Kind ?? "device").ToLowerInvariant() : "device");
                    Color fg = ResolveIconColor(el, iconKind, dev, alphaMul, semanticMode, theme, chargePulse, tokens);
                    Color halo = ScaleAlpha(SkinColorParser.Resolve(el.HaloColor, dev, null, Color.Transparent, tokens), alphaMul);
                    if (halo.A > 0 && el.HaloWidth > 0f) {
                        DrawVectorIcon(g, iconKind, new RectangleF(rect.X, rect.Y + 1f, rect.Width, rect.Height), halo);
                    }
                    DrawVectorIcon(g, iconKind, rect, fg);
                    break;
                }
                case "image": {
                    Bitmap bmp;
                    if (skin != null && !String.IsNullOrWhiteSpace(el.Src) && skin.Images.TryGetValue(el.Src, out bmp) && bmp != null && rect.Width >= 1f && rect.Height >= 1f) {
                        if (alphaMul >= 0.99f) {
                            g.DrawImage(bmp, rect);
                        } else {
                            var cm = new System.Drawing.Imaging.ColorMatrix { Matrix33 = alphaMul };
                            using (var ia = new System.Drawing.Imaging.ImageAttributes()) {
                                ia.SetColorMatrix(cm);
                                var dest = Rectangle.Round(rect);
                                g.DrawImage(bmp, dest, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
                            }
                        }
                    }
                    break;
                }
            }
        }

        static void FillPathSolidOrGradient(Graphics g, GraphicsPath path, RectangleF bounds, Color startCol, Color? endCol, float angle) {
            if (endCol.HasValue && endCol.Value != startCol
                && SkinAnimationMath.IsFinite(bounds.X) && SkinAnimationMath.IsFinite(bounds.Y)
                && SkinAnimationMath.IsFinite(bounds.Width) && SkinAnimationMath.IsFinite(bounds.Height)
                && bounds.Width > 1.5f && bounds.Height > 1.5f) {
                float safeAngle = SkinAnimationMath.IsFinite(angle) ? angle : 0f;
                using (var lgb = new LinearGradientBrush(bounds, startCol, endCol.Value, safeAngle)) {
                    g.FillPath(lgb, path);
                }
            } else {
                using (var br = new SolidBrush(startCol)) {
                    g.FillPath(br, path);
                }
            }
        }

        // Everything that looks the same whatever the devices are doing.
        static bool IsStaticElement(SkinElement el) {
            if (el == null) return true;
            if (el.VisibleWhen != "any" || (el.ColorStops != null && el.ColorStops.Count > 0)) return false;
            foreach (string color in new[] { el.Fill, el.FillEnd, el.Stroke, el.Color, el.HaloColor, el.InnerShadow != null ? el.InnerShadow.Color : null }) {
                if (SkinColorParser.IsSemanticToken(color)) return false;
            }
            if (el.Type == "text") return (el.Text ?? "").IndexOf('{') < 0;
            return el.Type == "rect" || el.Type == "pill" || el.Type == "line" || el.Type == "brackets" || el.Type == "dots" || el.Type == "haze" || el.Type == "noop";
        }

        // Grain is filled in device pixels, because scaling it for high DPI turns it into blotches.
        static void FillTexture(Graphics g, TextureBrush brush, GraphicsPath path, string texture) {
            string kind = texture.Trim().ToLowerInvariant();
            if (kind != "noise" && kind != "ceramic") {
                g.FillPath(brush, path);
                return;
            }
            using (Matrix m = g.Transform)
            using (var device = (GraphicsPath)path.Clone()) {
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

        static void DrawBorderGradient(Graphics g, RectangleF rect, float radius, SkinBorderGradient ring, SkinTokens tokens) {
            var positions = new float[ring.Stops.Count];
            var colors = new Color[positions.Length];
            for (int i = 0; i < positions.Length; i++) {
                positions[i] = ring.Stops[i].At / 100f;
                SkinColorParser.TryParseColorOrToken(ring.Stops[i].Color, tokens, out colors[i]);
            }
            CompanionMaterial.EdgeRing(g, rect, radius, ring.Angle, ring.Width, positions, colors);
        }

        // Fills the card with a radial brush instead of clipping, which keeps the card edge smooth.
        static void FillHaze(Graphics g, RectangleF card, float cardRadius, RectangleF bounds, Color glow) {
            if (glow.A == 0 || bounds.Width < 2f || bounds.Height < 2f || card.Width < 2f || card.Height < 2f) return;
            using (var area = RoundRect(card.X, card.Y, card.Width, card.Height, cardRadius))
            using (var ellipse = new GraphicsPath()) {
                ellipse.AddEllipse(bounds);
                using (var brush = new PathGradientBrush(ellipse)) {
                    brush.InterpolationColors = new ColorBlend(4) {
                        Positions = new[] { 0f, 0.36f, 0.72f, 1f },
                        Colors = new[] { Color.FromArgb(0, glow), Color.FromArgb((int)(glow.A * 0.16f), glow), Color.FromArgb((int)(glow.A * 0.56f), glow), glow }
                    };
                    g.FillPath(brush, area);
                }
            }
        }

        static void DrawRecess(Graphics g, SkinElement el, RectangleF rect, float radius, ApiDeviceSnapshot dev, float alphaMul, SkinThemeContext theme) {
            if (el.InnerShadow != null) {
                Color shade = ScaleAlpha(SkinColorParser.Resolve(el.InnerShadow.Color, dev, null, theme.IsLightSurface ? CompanionMaterial.C(0x40303C4C) : CompanionMaterial.C(0xB3000000), theme.Tokens), alphaMul);
                SkinInsetCache.Draw(g, rect, radius, el.InnerShadow.Dx, el.InnerShadow.Dy, el.InnerShadow.Blur, shade);
            }
            if (el.Lip && alphaMul > 0.9f) CompanionMaterial.Lip(g, rect, radius, 0.8f, !theme.IsLightSurface);
        }

        static Color[] ScaleStops(float alphaMul, params uint[] argb) {
            Color[] stops = CompanionMaterial.Cs(argb);
            for (int i = 0; i < stops.Length; i++) stops[i] = ScaleAlpha(stops[i], alphaMul);
            return stops;
        }

        // A glass tube: shaded cavity, lit fluid with a gloss line, meniscus at the tip, bright lip below.
        static void DrawTubeBar(Graphics g, SkinElement el, RectangleF rect, float ratio, Color lo, Color hi, Color track, float alphaMul, SkinThemeContext theme) {
            bool day = theme.IsLightSurface;
            string dir = (el.Direction ?? "ltr").ToLowerInvariant();
            bool vertical = dir == "btt";
            float across = vertical ? 0f : 90f;
            float thickness = vertical ? rect.Width : rect.Height;
            float rad = Math.Min(el.CornerRadius > 0f ? el.CornerRadius : thickness / 2f, Math.Min(rect.Width, rect.Height) / 2f);
            using (var cavity = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, rad)) {
                CompanionMaterial.FillStops(g, cavity, across, CompanionMaterial.P(0f, 0.48f, 1f), day
                    ? ScaleStops(alphaMul, 0xFFC7D1DB, 0xFFE6ECF2, 0xFFD3DCE5)
                    : ScaleStops(alphaMul, 0xFF050607, 0xFF121417, 0xFF1E2125));
                if (!String.IsNullOrWhiteSpace(el.TrackColor)) CompanionMaterial.Fill(g, cavity, track);
            }
            SkinInsetCache.Draw(g, rect, rad, vertical ? 1.5f : 0f, vertical ? 0f : 1.5f, Math.Min(3f, thickness * 0.35f), ScaleAlpha(day ? CompanionMaterial.C(0x59304058) : CompanionMaterial.C(0xD9000000), alphaMul));

            float inset = Math.Min(1.2f, thickness * 0.16f);
            var bore = RectangleF.Inflate(rect, -inset, -inset);
            float boreThickness = vertical ? bore.Width : bore.Height;
            float length = vertical ? bore.Height : bore.Width;
            if (ratio > 0.005f && length > 1f && boreThickness > 0.5f) {
                float filled = Math.Min(length, Math.Max(boreThickness, length * ratio));
                RectangleF fluid = vertical ? new RectangleF(bore.X, bore.Bottom - filled, bore.Width, filled)
                    : dir == "rtl" ? new RectangleF(bore.Right - filled, bore.Y, filled, bore.Height)
                    : new RectangleF(bore.X, bore.Y, filled, bore.Height);
                using (var path = RoundRect(fluid.X, fluid.Y, fluid.Width, fluid.Height, Math.Min(Math.Max(0f, rad - inset), Math.Min(fluid.Width, fluid.Height) / 2f))) {
                    CompanionMaterial.FillStops(g, path, vertical ? 270f : dir == "rtl" ? 180f : 0f, CompanionMaterial.P(0f, 1f), new[] { lo, hi });
                    float a = lo.A / 255f;
                    CompanionMaterial.FillStops(g, path, across, CompanionMaterial.P(0f, 0.42f, 0.5f, 1f), ScaleStops(a, 0x8CFFFFFF, 0x1FFFFFFF, 0x00FFFFFF, 0x33000000));
                }
                // Below 15 % the fluid is too short for a readable meniscus.
                if (ratio >= 0.15f && filled < length - 1f && boreThickness >= 4f) {
                    float r = boreThickness * 0.32f;
                    float back = boreThickness * 0.5f;
                    float cx = vertical ? fluid.X + fluid.Width / 2f : dir == "rtl" ? fluid.X + back : fluid.Right - back;
                    float cy = vertical ? fluid.Y + back : fluid.Y + fluid.Height / 2f;
                    float start = vertical ? 200f : dir == "rtl" ? 110f : -70f;
                    using (var pen = new Pen(ScaleAlpha(CompanionMaterial.C(0xBEEBFFF5), alphaMul), 1.1f)) g.DrawArc(pen, cx - r, cy - r, r * 2f, r * 2f, start, 140f);
                }
            }
            CompanionMaterial.EdgeRing(g, rect, rad, 90f, 0.8f, CompanionMaterial.P(0f, 0.5f, 1f), day
                ? ScaleStops(alphaMul, 0x1F304058, 0x33FFFFFF, 0xFFFFFFFF)
                : ScaleStops(alphaMul, 0x00FFFFFF, 0x0FFFFFFF, 0x40FFFFFF));
        }

        static void DrawSegmentCell(Graphics g, RectangleF cell, float radius, bool lit, Color lo, Color hi, Color? track, float alphaMul, SkinThemeContext theme) {
            bool day = theme.IsLightSurface;
            using (var path = RoundRect(cell.X, cell.Y, cell.Width, cell.Height, radius)) {
                if (lit) {
                    CompanionMaterial.FillStops(g, path, 90f, CompanionMaterial.P(0f, 0.45f, 1f), new[] { CompanionMaterial.Mix(hi, Color.FromArgb(hi.A, Color.White), 0.35f), hi, lo });
                    return;
                }
                CompanionMaterial.Fill(g, path, track ?? ScaleAlpha(day ? CompanionMaterial.C(0xFFD3D9DF) : CompanionMaterial.C(0xFF08090B), alphaMul));
            }
            SkinInsetCache.Draw(g, cell, radius, 0f, 1f, 1.5f, ScaleAlpha(day ? CompanionMaterial.C(0x4D303C4C) : CompanionMaterial.C(0xB3000000), alphaMul));
        }

        static bool IsBatteryTextElement(SkinElement el) {
            if (el == null || String.IsNullOrEmpty(el.Text)) return false;
            return el.Text.IndexOf("{percent", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static Color ApplyChargePulse(Color baseCol, float chargePulse, string semanticMode, SkinThemeContext theme) {
            if (chargePulse <= 0.01f || semanticMode == "mono") return baseCol;
            Color peak = theme.IsLightSurface ? Color.FromArgb(255, 16, 185, 129) : Color.FromArgb(255, 110, 231, 183);
            return SkinAnimationMath.LerpColor(baseCol, peak, chargePulse * 0.45f);
        }

        // A gauge reads the device by default; valueSource points it at one earbud or the charging case.
        static ApiDeviceSnapshot MetricSource(SkinElement el, ApiDeviceSnapshot dev) {
            string source = el.ValueSource ?? "percent";
            if (dev == null || source == "percent") return dev;
            var buds = dev.Buds ?? new ApiBudsSnapshot();
            int? value = source == "budsleft" ? buds.Left : source == "budsright" ? buds.Right : buds.Case;
            return new ApiDeviceSnapshot {
                Id = dev.Id,
                Online = dev.Online,
                Percent = value,
                Charging = source == "budsleft" ? buds.LeftCharging : source == "budsright" ? buds.RightCharging : buds.CaseCharging
            };
        }

        // ownColor is true when the skin's own fill is used rather than a battery-state colour.
        static Color ResolveBatteryMetricColor(SkinElement el, ApiDeviceSnapshot dev, float alphaMul, string semanticMode, SkinThemeContext theme, float chargePulse, SkinTokens tokens, out bool ownColor) {
            ownColor = false;
            if (dev == null || !dev.Online || !dev.Percent.HasValue) {
                return ScaleAlpha(semanticMode == "mono" ? theme.PrimaryForeground : theme.MutedColor, alphaMul * (semanticMode == "mono" ? 0.55f : 1f));
            }
            if (semanticMode == "mono") {
                return ScaleAlpha(theme.PrimaryForeground, alphaMul);
            }

            bool isLow = dev.Low || dev.Percent.Value <= 15;
            if (dev.Charging) {
                Color cc;
                if (String.IsNullOrWhiteSpace(el.ChargingColor) || !SkinColorParser.TryParseColorOrToken(el.ChargingColor, tokens, out cc)) cc = theme.ChargeEmerald;
                return ScaleAlpha(ApplyChargePulse(cc, chargePulse, semanticMode, theme), alphaMul);
            }
            if (isLow) {
                Color lc;
                if (!String.IsNullOrWhiteSpace(el.LowColor) && SkinColorParser.TryParseColorOrToken(el.LowColor, tokens, out lc)) {
                    return ScaleAlpha(lc, alphaMul);
                }
                return ScaleAlpha(theme.LowRed, alphaMul);
            }

            if (semanticMode == "tricolor") {
                Color tc = dev.Percent.Value <= 35 ? theme.WarnAmber : theme.HealthyEmerald;
                return ScaleAlpha(tc, alphaMul);
            }

            // neutral: preserve explicit non-semantic skin fill color if set, otherwise neutral foreground gauge
            Color fc;
            if (!String.IsNullOrWhiteSpace(el.Fill) && !SkinColorParser.IsSemanticToken(el.Fill) && SkinColorParser.TryParseColorOrToken(el.Fill, tokens, out fc)) {
                ownColor = true;
                return ScaleAlpha(fc, alphaMul);
            }
            if (!String.IsNullOrWhiteSpace(el.Color) && !SkinColorParser.IsSemanticToken(el.Color) && SkinColorParser.TryParseColorOrToken(el.Color, tokens, out fc)) {
                return ScaleAlpha(fc, alphaMul);
            }
            return ScaleAlpha(theme.NeutralGauge, alphaMul);
        }

        static Color ResolveBatteryTextColor(SkinElement el, ApiDeviceSnapshot dev, float alphaMul, string semanticMode, SkinThemeContext theme, float chargePulse, SkinTokens tokens = null) {
            if (dev == null || !dev.Online || !dev.Percent.HasValue) {
                return ScaleAlpha(semanticMode == "mono" ? theme.PrimaryForeground : theme.MutedColor, alphaMul * (semanticMode == "mono" ? 0.55f : 1f));
            }
            if (semanticMode == "mono") {
                return ScaleAlpha(theme.PrimaryForeground, alphaMul);
            }

            bool isLow = dev.Low || dev.Percent.Value <= 15;
            if (dev.Charging) {
                Color c = ApplyChargePulse(theme.ChargeEmerald, chargePulse, semanticMode, theme);
                return ScaleAlpha(c, alphaMul);
            }
            if (isLow) {
                return ScaleAlpha(theme.LowRed, alphaMul);
            }
            if (semanticMode == "tricolor") {
                Color tc = dev.Percent.Value <= 35 ? theme.WarnAmber : theme.HealthyEmerald;
                return ScaleAlpha(tc, alphaMul);
            }

            // neutral: preserve skin's own text foreground color
            Color baseCol = SkinColorParser.Resolve(el.Color, dev, null, theme.PrimaryForeground, tokens);
            return ScaleAlpha(baseCol, alphaMul);
        }

        static Color ResolveIconColor(SkinElement el, string iconKind, ApiDeviceSnapshot dev, float alphaMul, string semanticMode, SkinThemeContext theme, float chargePulse, SkinTokens tokens = null) {
            if (iconKind == "bolt") {
                if (semanticMode == "mono") return ScaleAlpha(theme.PrimaryForeground, alphaMul);
                Color bc = ApplyChargePulse(theme.ChargeEmerald, chargePulse, semanticMode, theme);
                return ScaleAlpha(bc, alphaMul);
            }
            if (SkinColorParser.IsSemanticToken(el.Color)) {
                if (dev == null || !dev.Online || !dev.Percent.HasValue) {
                    return ScaleAlpha(semanticMode == "mono" ? theme.PrimaryForeground : theme.MutedColor, alphaMul * (semanticMode == "mono" ? 0.55f : 1f));
                }
                if (semanticMode == "mono") return ScaleAlpha(theme.PrimaryForeground, alphaMul);
                if (dev.Charging) return ScaleAlpha(ApplyChargePulse(theme.ChargeEmerald, chargePulse, semanticMode, theme), alphaMul);
                if (dev.Low || dev.Percent.Value <= 15) return ScaleAlpha(theme.LowRed, alphaMul);
                return ScaleAlpha(theme.PrimaryForeground, alphaMul);
            }
            return ScaleAlpha(SkinColorParser.Resolve(el.Color, dev, el.ColorStops, theme.PrimaryForeground, tokens), alphaMul);
        }

        static float ResolveTileCornerRadius(SkinDocument doc, SizeF tileSize) {
            if (doc != null && doc.DeviceTemplate != null) {
                for (int i = 0; i < doc.DeviceTemplate.Count; i++) {
                    var el = doc.DeviceTemplate[i];
                    if (el == null) continue;
                    if ((el.Type == "rect" || el.Type == "pill") && el.Width >= tileSize.Width * 0.85f && el.Height >= tileSize.Height * 0.85f) {
                        return el.Type == "pill"
                            ? Math.Min(tileSize.Width, tileSize.Height) / 2f
                            : Math.Min(el.CornerRadius, Math.Min(tileSize.Width, tileSize.Height) / 2f);
                    }
                }
            }
            return Math.Min(10f, Math.Min(tileSize.Width, tileSize.Height) / 4f);
        }

        static void DrawDeviceAnimationOverlay(Graphics g, RectangleF tileRect, float tileRad, string devId, string semanticMode, SkinThemeContext theme, SkinAnimationFrame frame) {
            float p;
            if (frame.TryGetActive(devId, SkinMicroEventKind.FirstAdapted, out p)) {
                float pulse = SkinAnimationMath.HoldEnvelope(p, 0.16f, 0.72f);
                DrawFlatBorderPulse(g, tileRect, tileRad, theme.FirstAdaptSky, 1.35f, pulse * 0.92f, 0f);
                if (tileRect.Width >= 56f && tileRect.Height >= 22f) {
                    DrawFlatBadgePill(g, tileRect.Right - 34f, tileRect.Top + 5f, 29f, 13f, "NEW", theme.FirstAdaptSky, theme.IsLightSurface ? Color.FromArgb(255, 15, 23, 42) : Color.FromArgb(255, 12, 18, 30), pulse * 0.92f);
                }
            }

            if (frame.TryGetActive(devId, SkinMicroEventKind.BatteryFull, out p)) {
                float pulse = SkinAnimationMath.BellPulse(p, 0.22f);
                Color fullCol = semanticMode == "mono" ? theme.PrimaryForeground : theme.ChargeEmerald;
                DrawFlatBorderPulse(g, tileRect, tileRad, fullCol, 1.5f, pulse * 0.90f, pulse * 0.12f);
                if (tileRect.Width >= 42f && tileRect.Height >= 24f) {
                    float checkProgress = SkinAnimationMath.EaseOutCubic(SkinAnimationMath.Clamp01(p / 0.35f));
                    DrawFlatCheckBadge(g, tileRect.Right - 10f, tileRect.Top + 10f, 6.2f, fullCol, theme.IsLightSurface ? Color.White : Color.FromArgb(255, 13, 18, 28), checkProgress, pulse * 0.95f);
                }
            } else if (frame.TryGetActive(devId, SkinMicroEventKind.ChargingStarted, out p)) {
                float pulse = SkinAnimationMath.BellPulse(p, 0.25f);
                Color chgCol = semanticMode == "mono" ? theme.PrimaryForeground : theme.ChargeEmerald;
                DrawFlatBorderPulse(g, tileRect, tileRad, chgCol, 1.5f, pulse * 0.88f, pulse * 0.10f);
                if (tileRect.Width >= 42f && tileRect.Height >= 24f) {
                    DrawVectorIcon(g, "bolt", new RectangleF(tileRect.Right - 15f, tileRect.Top + 4f, 11f, 11f), SkinAnimationMath.WithAlpha(chgCol, pulse * 0.92f));
                }
            }

            if (frame.TryGetActive(devId, SkinMicroEventKind.DeviceConnected, out p)) {
                float fade = (1f - SkinAnimationMath.EaseOutCubic(p)) * 0.45f;
                DrawFlatBorderPulse(g, tileRect, tileRad, theme.PrimaryForeground, 1.1f, fade, 0f);
            } else if (frame.TryGetActive(devId, SkinMicroEventKind.DeviceDisconnected, out p)) {
                float fade = (1f - SkinAnimationMath.EaseOutCubic(p)) * 0.45f;
                DrawFlatBorderPulse(g, tileRect, tileRad, theme.MutedColor, 1.1f, fade, 0f);
            }
        }

        static void DrawUnmatchedCanvasAnimations(Graphics g, RectangleF canvasRect, float canvasRad, HashSet<string> renderedDeviceIds, string semanticMode, SkinThemeContext theme, SkinAnimationFrame frame) {
            for (int i = 0; i < frame.Animations.Count; i++) {
                var a = frame.Animations[i];
                if (!String.IsNullOrEmpty(a.DeviceId) && renderedDeviceIds.Contains(a.DeviceId)) continue;
                float p = a.Progress;
                if (a.Kind == SkinMicroEventKind.FirstAdapted) {
                    float pulse = SkinAnimationMath.HoldEnvelope(p, 0.16f, 0.72f);
                    DrawFlatBorderPulse(g, canvasRect, canvasRad, theme.FirstAdaptSky, 1.35f, pulse * 0.92f, 0f);
                } else if (a.Kind == SkinMicroEventKind.BatteryFull) {
                    float pulse = SkinAnimationMath.BellPulse(p, 0.22f);
                    Color col = semanticMode == "mono" ? theme.PrimaryForeground : theme.ChargeEmerald;
                    DrawFlatBorderPulse(g, canvasRect, canvasRad, col, 1.5f, pulse * 0.85f, 0f);
                } else if (a.Kind == SkinMicroEventKind.ChargingStarted) {
                    float pulse = SkinAnimationMath.BellPulse(p, 0.25f);
                    Color col = semanticMode == "mono" ? theme.PrimaryForeground : theme.ChargeEmerald;
                    DrawFlatBorderPulse(g, canvasRect, canvasRad, col, 1.5f, pulse * 0.85f, 0f);
                } else if (a.Kind == SkinMicroEventKind.DeviceConnected || a.Kind == SkinMicroEventKind.DeviceDisconnected) {
                    float fade = (1f - SkinAnimationMath.EaseOutCubic(p)) * 0.45f;
                    Color col = a.Kind == SkinMicroEventKind.DeviceConnected ? theme.PrimaryForeground : theme.MutedColor;
                    DrawFlatBorderPulse(g, canvasRect, canvasRad, col, 1.1f, fade, 0f);
                }
            }
        }

        static void DrawFlatBorderPulse(Graphics g, RectangleF rect, float radius, Color baseColor, float strokeWidth, float borderAlpha, float fillAlpha) {
            if (rect.Width < 4f || rect.Height < 4f) return;
            var r = new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1f, rect.Height - 1f);
            float rad = Math.Max(1f, Math.Min(radius, Math.Min(r.Width, r.Height) / 2f));
            Color fc = SkinAnimationMath.WithAlpha(baseColor, fillAlpha);
            Color bc = SkinAnimationMath.WithAlpha(baseColor, borderAlpha);
            using (var path = RoundRect(r.X, r.Y, r.Width, r.Height, rad)) {
                if (fc.A > 0) {
                    using (var br = new SolidBrush(fc)) g.FillPath(br, path);
                }
                if (bc.A > 0) {
                    using (var pen = new Pen(bc, strokeWidth)) g.DrawPath(pen, path);
                }
            }
        }

        static void DrawFlatCheckBadge(Graphics g, float cx, float cy, float radius, Color fillCol, Color strokeCol, float checkProgress, float alphaScale) {
            Color fc = SkinAnimationMath.WithAlpha(fillCol, alphaScale);
            Color sc = SkinAnimationMath.WithAlpha(strokeCol, alphaScale);
            if (fc.A == 0 || radius <= 1f) return;
            using (var br = new SolidBrush(fc)) g.FillEllipse(br, cx - radius, cy - radius, radius * 2f, radius * 2f);
            float p = SkinAnimationMath.Clamp01(checkProgress);
            if (p <= 0.02f) return;
            using (var pen = new Pen(sc, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) {
                float x0 = cx - radius * 0.38f;
                float y0 = cy + radius * 0.04f;
                float p1 = SkinAnimationMath.Clamp01(p / 0.4f);
                float x1 = x0 + radius * 0.28f * p1;
                float y1 = y0 + radius * 0.28f * p1;
                g.DrawLine(pen, x0, y0, x1, y1);
                if (p > 0.4f) {
                    float p2 = SkinAnimationMath.Clamp01((p - 0.4f) / 0.6f);
                    float x2 = (cx - radius * 0.10f) + radius * 0.52f * p2;
                    float y2 = (cy + radius * 0.32f) - radius * 0.64f * p2;
                    g.DrawLine(pen, cx - radius * 0.10f, cy + radius * 0.32f, x2, y2);
                }
            }
        }

        static void DrawFlatBadgePill(Graphics g, float x, float y, float w, float h, string text, Color bgCol, Color fgCol, float alphaScale) {
            Color bg = SkinAnimationMath.WithAlpha(bgCol, alphaScale);
            Color fg = SkinAnimationMath.WithAlpha(fgCol, alphaScale);
            if (bg.A == 0 || fg.A == 0) return;
            var rect = new RectangleF(x, y, w, h);
            using (var path = RoundRect(rect.X, rect.Y, rect.Width, rect.Height, h / 2f))
            using (var br = new SolidBrush(bg)) {
                g.FillPath(br, path);
            }
            DrawContrastText(g, text, rect, "Consolas", 8.5f, true, fg, StringAlignment.Center, Color.Transparent, 0f);
        }

        internal static bool ShouldFitWithoutEllipsis(SkinElement el, string expandedText) {
            if (String.IsNullOrEmpty(expandedText)) return false;
            if (el != null && IsBatteryTextElement(el)) return true;
            if (expandedText.IndexOf('%') >= 0 && expandedText.Length <= 22) return true;
            return false;
        }

        internal static float ComputeFittedFontPx(Graphics g, string text, string fontFamily, float fontSize, bool bold, float maxWidth) {
            float safeFontPx = SanitizeFontSize(fontSize);
            if (g == null || String.IsNullOrEmpty(text) || !SkinAnimationMath.IsFinite(maxWidth) || maxWidth <= 2f) return safeFontPx;
            using (var sf = (StringFormat)StringFormat.GenericTypographic.Clone()) {
                sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
                using (var font = CreateFontSafe(fontFamily, safeFontPx, bold)) {
                    float measured = g.MeasureString(text, font, 2000, sf).Width;
                    if (measured <= maxWidth - 0.5f || measured <= 0.1f) return safeFontPx;
                    float ratio = Math.Max(0.45f, (maxWidth - 1.0f) / measured);
                    float candidate = Math.Max(7f, (float)Math.Floor(safeFontPx * ratio * 10f) / 10f);
                    using (var checkFont = CreateFontSafe(fontFamily, candidate, bold)) {
                        float reMeasured = g.MeasureString(text, checkFont, 2000, sf).Width;
                        if (reMeasured > maxWidth - 0.5f && candidate > 7f) {
                            candidate = Math.Max(7f, candidate * ((maxWidth - 1.0f) / reMeasured));
                        }
                    }
                    return candidate;
                }
            }
        }

        static void DrawContrastText(Graphics g, string text, RectangleF rect, string fontFamily, float fontSize, bool bold, Color fg, StringAlignment align, Color halo, float haloWidth, bool fitWithoutEllipsis = false) {
            if (g == null || String.IsNullOrEmpty(text)) return;
            if (!SkinAnimationMath.IsFinite(rect.X) || !SkinAnimationMath.IsFinite(rect.Y)
                || !SkinAnimationMath.IsFinite(rect.Width) || !SkinAnimationMath.IsFinite(rect.Height)
                || rect.Width <= 0f || rect.Height <= 0f) return;
            float safeFontPx = fitWithoutEllipsis ? ComputeFittedFontPx(g, text, fontFamily, fontSize, bold, rect.Width) : SanitizeFontSize(fontSize);
            StringFormat sf = fitWithoutEllipsis
                ? (StringFormat)StringFormat.GenericTypographic.Clone()
                : new StringFormat { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            if (fitWithoutEllipsis) {
                sf.Alignment = align;
                sf.LineAlignment = StringAlignment.Center;
                sf.Trimming = StringTrimming.None;
                sf.FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            }
            using (sf)
            using (var font = CreateFontSafe(fontFamily, safeFontPx, bold)) {
                if (halo.A > 0 && SkinAnimationMath.IsFinite(haloWidth) && haloWidth > 0.1f) {
                    float d = Math.Min(SkinSecurity.MaxHaloWidth, Math.Max(0.8f, haloWidth));
                    float[] ox = { -d, d, 0f, 0f, 0f };
                    float[] oy = { 0f, 0f, -d, d, d * 1.25f };
                    for (int i = 0; i < ox.Length; i++) {
                        int a = i == 4 ? halo.A : Math.Max(55, (int)halo.A * 2 / 3);
                        using (var hb = new SolidBrush(Color.FromArgb(a, halo))) {
                            g.DrawString(text, font, hb, new RectangleF(rect.X + ox[i], rect.Y + oy[i], rect.Width, rect.Height), sf);
                        }
                    }
                }
                using (var br = new SolidBrush(fg)) {
                    g.DrawString(text, font, br, rect, sf);
                }
            }
        }

        static void DrawVectorIcon(Graphics g, string kind, RectangleF r, Color color) {
            if (g == null || !SkinAnimationMath.IsFinite(r.X) || !SkinAnimationMath.IsFinite(r.Y)
                || !SkinAnimationMath.IsFinite(r.Width) || !SkinAnimationMath.IsFinite(r.Height)) return;
            float side = Math.Min(r.Width, r.Height);
            if (!(side >= 6f)) return;
            var state = g.Save();
            try {
                g.TranslateTransform(r.X + (r.Width - side) / 2f, r.Y + (r.Height - side) / 2f);
                g.ScaleTransform(side / 20f, side / 20f);
                using (var pen = new Pen(color, 1.55f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                using (var br = new SolidBrush(color)) {
                    if (kind == "mouse") {
                        using (var p = RoundRect(4.8f, 2f, 10.4f, 16f, 5.2f)) g.DrawPath(pen, p);
                        g.DrawLine(pen, 10f, 5.3f, 10f, 8.7f);
                    } else if (kind == "keyboard") {
                        using (var p = RoundRect(2f, 4.5f, 16f, 11f, 2f)) g.DrawPath(pen, p);
                        float[] topX = new[] { 5.4f, 8.45f, 11.55f, 14.6f };
                        for (int i = 0; i < topX.Length; i++) g.FillEllipse(br, topX[i] - 0.75f, 7.55f - 0.75f, 1.5f, 1.5f);
                        float[] midX = new[] { 6.9f, 10f, 13.1f };
                        for (int i = 0; i < midX.Length; i++) g.FillEllipse(br, midX[i] - 0.75f, 10.05f - 0.75f, 1.5f, 1.5f);
                        g.DrawLine(pen, 5.8f, 12.65f, 14.2f, 12.65f);
                    } else if (kind == "headset") {
                        g.DrawArc(pen, 2.75f, 2.5f, 14.5f, 14.5f, 180f, 180f);
                        g.DrawLine(pen, 2.75f, 9.75f, 2.75f, 11.6f);
                        g.DrawLine(pen, 17.25f, 9.75f, 17.25f, 11.6f);
                        using (var lp = RoundRect(2.75f, 10.5f, 3.65f, 6.2f, 1.4f)) g.DrawPath(pen, lp);
                        using (var rp = RoundRect(13.6f, 10.5f, 3.65f, 6.2f, 1.4f)) g.DrawPath(pen, rp);
                    } else if (kind == "earbuds") {
                        foreach (float side2 in new[] { 0f, 1f }) {
                            float m = side2 == 0f ? 1f : -1f, cx = side2 == 0f ? 5.9f : 14.1f;
                            g.DrawEllipse(pen, cx - 3.1f, 3.3f, 6.2f, 6.2f);
                            g.DrawLine(pen, cx + 1.6f * m, 9.2f, cx + 1.6f * m, 16.4f);
                        }
                    } else if (kind == "mic" || kind == "microphone") {
                        using (var p = RoundRect(7.2f, 2f, 5.6f, 9.6f, 2.8f)) g.DrawPath(pen, p);
                        g.DrawArc(pen, 4.4f, 3.6f, 11.2f, 11.2f, 10f, 160f);
                        g.DrawLine(pen, 10f, 14.8f, 10f, 17.8f);
                        g.DrawLine(pen, 7f, 17.8f, 13f, 17.8f);
                    } else if (kind == "speaker") {
                        PointF[] cone = {
                            new PointF(2.4f, 7.3f),
                            new PointF(5.9f, 7.3f),
                            new PointF(10.5f, 3.5f),
                            new PointF(10.5f, 16.5f),
                            new PointF(5.9f, 12.7f),
                            new PointF(2.4f, 12.7f)
                        };
                        g.DrawPolygon(pen, cone);
                        g.DrawArc(pen, 10.6f, 6.9f, 3.4f, 6.2f, -62f, 124f);
                        g.DrawArc(pen, 10.9f, 4.5f, 5.9f, 11.0f, -62f, 124f);
                    } else if (kind == "gamepad") {
                        using (var p = RoundRect(2.2f, 4.7f, 15.6f, 10.6f, 5.3f)) g.DrawPath(pen, p);
                        g.DrawLine(pen, 5.0f, 10.0f, 8.4f, 10.0f);
                        g.DrawLine(pen, 6.7f, 8.3f, 6.7f, 11.7f);
                        g.FillEllipse(br, 13.0f, 7.55f, 1.9f, 1.9f);
                        g.FillEllipse(br, 11.0f, 10.15f, 1.9f, 1.9f);
                    } else if (kind == "bolt") {
                        PointF[] pts = {
                            new PointF(11.6f, 1.8f),
                            new PointF(5.5f, 10.8f),
                            new PointF(9.6f, 10.8f),
                            new PointF(8.4f, 18.2f),
                            new PointF(14.5f, 9.1f),
                            new PointF(10.4f, 9.1f)
                        };
                        g.FillPolygon(br, pts);
                    } else {
                        g.DrawArc(pen, 3.3f, 3.5f, 13.4f, 13.4f, -52f, 284f);
                        g.DrawLine(pen, 10f, 1.8f, 10f, 9.2f);
                    }
                }
            } finally {
                g.Restore(state);
            }
        }

        static Color ScaleAlpha(Color c, float factor) {
            int a = Math.Max(0, Math.Min(255, (int)Math.Round(c.A * SkinAnimationMath.Clamp01(factor))));
            return Color.FromArgb(a, c.R, c.G, c.B);
        }

        internal static GraphicsPath RoundRect(float x, float y, float w, float h, float r) {
            var path = new GraphicsPath();
            if (!SkinAnimationMath.IsFinite(x) || !SkinAnimationMath.IsFinite(y)
                || !SkinAnimationMath.IsFinite(w) || !SkinAnimationMath.IsFinite(h)
                || w <= 0f || h <= 0f) {
                return path;
            }
            try {
                float safeR = SkinAnimationMath.IsFinite(r) ? r : 0f;
                float rad = Math.Max(0f, Math.Min(safeR, Math.Min(w, h) / 2f));
                if (rad <= 0.1f) {
                    path.AddRectangle(new RectangleF(x, y, w, h));
                    return path;
                }
                float d = rad * 2f;
                path.AddArc(x, y, d, d, 180f, 90f);
                path.AddArc(x + w - d, y, d, d, 270f, 90f);
                path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
                path.AddArc(x, y + h - d, d, d, 90f, 90f);
                path.CloseFigure();
                return path;
            } catch {
                path.Dispose();
                throw;
            }
        }
    }
}
