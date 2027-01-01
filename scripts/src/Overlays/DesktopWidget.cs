using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // T50 Desktop Widget: pure WinForms WS_EX_LAYERED / WS_EX_NOACTIVATE floating battery widget.
    // Supports capsule/rings/strip collapsed modes, hover/click expand, 4-edge magnetic dock &
    // auto-hide, per-monitor relative positioning, and layered fullscreen/maximized protection.
    // Interaction design references BrimDeck (Apache-2.0) without copying WPF code.
    internal static class DesktopWidgetGeometry {
        internal static readonly string[] StyleKeys = { "capsule", "rings", "strip" };
        internal static readonly string[] StyleNames = { "胶囊", "迷你环", "指示条" };
        internal static readonly string[] EdgeKeys = { "none", "top", "bottom", "left", "right" };
        internal static readonly string[] EdgeNames = { "自由拖动", "顶部贴边", "底部贴边", "左侧贴边", "右侧贴边" };
        internal static readonly string[] HiddenStyleKeys = { "handle", "peek", "dot" };
        internal static readonly string[] HiddenStyleNames = { "琉璃丝带", "灵动耳翼", "微光露珠" };
        internal static readonly int[] BackgroundOpacitySteps = { 0, 25, 50, 75, 100 };
        internal static readonly string[] BackgroundOpacityNames = { "全透明", "25%", "50%", "75%", "不透明" };
        internal static readonly string[] TextToneKeys = { "auto", "light", "dark" };
        internal static readonly string[] TextToneNames = { "跟随主题", "浅色文字", "深色文字" };

        internal static string NormalizeStyle(string style) {
            return Array.IndexOf(StyleKeys, style) >= 0 ? style : "capsule";
        }

        internal static string NormalizeEdge(string edge) {
            return Array.IndexOf(EdgeKeys, edge) >= 0 ? edge : "none";
        }

        internal static string NormalizeHiddenStyle(string hiddenStyle) {
            return Array.IndexOf(HiddenStyleKeys, hiddenStyle) >= 0 ? hiddenStyle : "handle";
        }

        internal static string NormalizeTextTone(string tone) {
            return Array.IndexOf(TextToneKeys, tone) >= 0 ? tone : "auto";
        }

        internal static int NearestBackgroundOpacityIndex(int percent) {
            int clamped = Math.Max(0, Math.Min(100, percent));
            int bestIdx = BackgroundOpacitySteps.Length - 1;
            int bestDiff = Int32.MaxValue;
            for (int i = 0; i < BackgroundOpacitySteps.Length; i++) {
                int diff = Math.Abs(BackgroundOpacitySteps[i] - clamped);
                if (diff < bestDiff) {
                    bestDiff = diff;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        internal static Size CollapsedLogicalSize(string style, int deviceCount, bool largeFont, string dockEdge, bool hiddenEdgeTab, string hiddenStyle = "handle") {
            string edge = NormalizeEdge(dockEdge);
            if (hiddenEdgeTab && edge != "none") {
                bool vertical = edge == "left" || edge == "right";
                string hs = NormalizeHiddenStyle(hiddenStyle);
                if (hs == "peek") {
                    return vertical
                        ? new Size(largeFont ? 46 : 42, largeFont ? 90 : 84)
                        : new Size(largeFont ? 92 : 86, largeFont ? 42 : 38);
                }
                if (hs == "dot") {
                    return vertical ? new Size(24, 38) : new Size(38, 24);
                }
                // handle: Glass Ribbon floating softly 3px off the screen edge with generous soft-shadow canvas
                return vertical ? new Size(18, 72) : new Size(72, 18);
            }
            string s = NormalizeStyle(style);
            int count = Math.Max(1, Math.Min(DesktopWidgetSettings.MaxAllowedDevices, deviceCount));
            if (s == "rings") {
                int cell = largeFont ? 46 : 40;
                int pad = 8;
                return new Size(pad * 2 + count * cell + Math.Max(0, count - 1) * 4, largeFont ? 50 : 44);
            }
            if (s == "strip") {
                int itemW = largeFont ? 72 : 64;
                return new Size(14 + count * itemW + Math.Max(0, count - 1) * 6, largeFont ? 30 : 26);
            }
            // capsule (default)
            int chipW = largeFont ? 78 : 68;
            return new Size(16 + count * chipW + Math.Max(0, count - 1) * 8, largeFont ? 42 : 36);
        }

        internal static Size ExpandedLogicalSize(int deviceCount, bool largeFont) {
            int count = Math.Max(1, Math.Min(6, deviceCount));
            int width = largeFont ? 284 : 254;
            int rowH = largeFont ? 50 : 44;
            int headerH = largeFont ? 32 : 28;
            int footerH = largeFont ? 34 : 30;
            return new Size(width, headerH + count * rowH + footerH + 14);
        }

        internal static Size ExpandedLogicalSize(List<DesktopWidgetEntry> entries, DesktopWidgetAudioState audio, bool largeFont) {
            return DesktopWidgetExpandedLayout.Build(entries, audio, largeFont).LogicalSize;
        }

        internal static int SelectScreenIndex(string savedMonitorName, string[] availableMonitorNames, int primaryIndex) {
            if (availableMonitorNames == null || availableMonitorNames.Length == 0) return -1;
            int fallback = primaryIndex >= 0 && primaryIndex < availableMonitorNames.Length ? primaryIndex : 0;
            if (!String.IsNullOrEmpty(savedMonitorName)) {
                for (int i = 0; i < availableMonitorNames.Length; i++) {
                    if (String.Equals(availableMonitorNames[i], savedMonitorName, StringComparison.OrdinalIgnoreCase)) return i;
                }
                // Saved secondary monitor was disconnected: fall back cleanly to the primary monitor.
                return fallback;
            }
            return -1;
        }

        internal static string DetectSnapEdge(Rectangle physicalRect, Rectangle workArea, int threshold = 32) {
            if (workArea.Width <= 0 || workArea.Height <= 0) return "none";
            // Treat dragging slightly past a screen edge as distance 0 so pushing against an edge always snaps.
            int dTop = physicalRect.Top <= workArea.Top ? 0 : physicalRect.Top - workArea.Top;
            int dBottom = physicalRect.Bottom >= workArea.Bottom ? 0 : workArea.Bottom - physicalRect.Bottom;
            int dLeft = physicalRect.Left <= workArea.Left ? 0 : physicalRect.Left - workArea.Left;
            int dRight = physicalRect.Right >= workArea.Right ? 0 : workArea.Right - physicalRect.Right;
            int best = Math.Min(Math.Min(dTop, dBottom), Math.Min(dLeft, dRight));
            if (best > threshold) return "none";
            if (best == dLeft) return "left";
            if (best == dRight) return "right";
            if (best == dTop) return "top";
            return "bottom";
        }

        internal static void ComputeAnchorRatios(Point physicalLocation, Size physicalSize, Rectangle workArea, out double xRatio, out double yRatio) {
            int spanX = Math.Max(1, workArea.Width - physicalSize.Width);
            int spanY = Math.Max(1, workArea.Height - physicalSize.Height);
            xRatio = Math.Max(0.0, Math.Min(1.0, (physicalLocation.X - workArea.Left) / (double)spanX));
            yRatio = Math.Max(0.0, Math.Min(1.0, (physicalLocation.Y - workArea.Top) / (double)spanY));
        }

        internal static Point ComputePhysicalLocation(string dockEdge, Size physicalSize, Rectangle workArea, double xRatio, double yRatio, bool hiddenEdgeTab) {
            if (workArea.Width <= 0 || workArea.Height <= 0) return Point.Empty;
            double rx = (Double.IsNaN(xRatio) || Double.IsInfinity(xRatio)) ? 0.5 : Math.Max(0.0, Math.Min(1.0, xRatio));
            double ry = (Double.IsNaN(yRatio) || Double.IsInfinity(yRatio)) ? 0.0 : Math.Max(0.0, Math.Min(1.0, yRatio));
            int maxX = Math.Max(workArea.Left, workArea.Right - physicalSize.Width);
            int maxY = Math.Max(workArea.Top, workArea.Bottom - physicalSize.Height);
            int x = workArea.Left + (int)Math.Round((maxX - workArea.Left) * rx);
            int y = workArea.Top + (int)Math.Round((maxY - workArea.Top) * ry);

            string edge = NormalizeEdge(dockEdge);
            int margin = hiddenEdgeTab ? 0 : 6;
            if (edge == "top") y = workArea.Top + margin;
            else if (edge == "bottom") y = workArea.Bottom - physicalSize.Height - margin;
            else if (edge == "left") x = workArea.Left + margin;
            else if (edge == "right") x = workArea.Right - physicalSize.Width - margin;

            x = Math.Max(workArea.Left, Math.Min(x, maxX));
            y = Math.Max(workArea.Top, Math.Min(y, maxY));
            return new Point(x, y);
        }
    }

    // Pure spring/easing math for desktop widget edge-reveal, auto-hide, magnetic snap, and expand/collapse animations.
    internal static class DesktopWidgetSpring {
        internal static double Clamp01(double t) {
            if (Double.IsNaN(t) || t <= 0.0) return 0.0;
            return t >= 1.0 ? 1.0 : t;
        }

        // Underdamped overshoot curve: brisk launch, gentle ~7-9% spring overshoot, smooth settle.
        internal static double EaseOutBack(double t, double overshoot = 1.45) {
            double c = Clamp01(t);
            if (c <= 0.0) return 0.0;
            if (c >= 1.0) return 1.0;
            double u = c - 1.0;
            return 1.0 + (overshoot + 1.0) * u * u * u + overshoot * u * u;
        }

        internal static double EaseOutCubic(double t) {
            double c = Clamp01(t);
            double u = 1.0 - c;
            return 1.0 - u * u * u;
        }

        internal static double EaseInOutCubic(double t) {
            double c = Clamp01(t);
            return c < 0.5 ? 4.0 * c * c * c : 1.0 - Math.Pow(-2.0 * c + 2.0, 3.0) / 2.0;
        }

        internal static double Evaluate(double t, bool bouncy, double overshoot = 1.45) {
            return bouncy ? EaseOutBack(t, overshoot) : EaseInOutCubic(t);
        }

        internal static void InterpolateFrame(
            Point startPos, Point targetPos,
            Size startLogicalSize, Size targetLogicalSize,
            byte startAlpha, byte targetAlpha,
            Rectangle workArea, float dpiScale,
            double t, bool bouncy, double overshoot,
            out Point framePos, out Size frameLogicalSize, out byte frameAlpha) {

            double c = Clamp01(t);
            if (c >= 1.0) {
                framePos = targetPos;
                frameLogicalSize = targetLogicalSize;
                frameAlpha = targetAlpha;
                return;
            }
            double posFactor = Evaluate(c, bouncy, overshoot);
            double sizeFactor = bouncy ? EaseOutBack(c, Math.Min(1.10, overshoot * 0.75)) : EaseInOutCubic(c);
            double alphaFactor = EaseOutCubic(c);

            int lw = Math.Max(10, (int)Math.Round(startLogicalSize.Width + (targetLogicalSize.Width - startLogicalSize.Width) * sizeFactor));
            int lh = Math.Max(10, (int)Math.Round(startLogicalSize.Height + (targetLogicalSize.Height - startLogicalSize.Height) * sizeFactor));
            frameLogicalSize = new Size(lw, lh);

            Size phys = LayeredSurface.ComputePhysicalSize(frameLogicalSize, dpiScale);
            int px = (int)Math.Round(startPos.X + (targetPos.X - startPos.X) * posFactor);
            int py = (int)Math.Round(startPos.Y + (targetPos.Y - startPos.Y) * posFactor);

            if (workArea.Width > 0 && workArea.Height > 0) {
                int maxX = Math.Max(workArea.Left, workArea.Right - phys.Width);
                int maxY = Math.Max(workArea.Top, workArea.Bottom - phys.Height);
                px = Math.Max(workArea.Left, Math.Min(px, maxX));
                py = Math.Max(workArea.Top, Math.Min(py, maxY));
            }
            framePos = new Point(px, py);

            int a = (int)Math.Round(startAlpha + (targetAlpha - startAlpha) * alphaFactor);
            frameAlpha = (byte)Math.Max(120, Math.Min(255, a));
        }
    }

    internal sealed class DesktopWidgetEntry {
        internal string Id;
        internal string Name;
        internal string Kind;
        internal string Subtitle;
        internal int? Percent;
        internal bool Fresh;
        internal bool Charging;
        internal bool WiredCharging;
        internal bool Low;
        internal int WarningThreshold = 20;
        internal int CriticalThreshold = 15;
        internal int[] DpiStages;
        internal int ActiveDpiIndex = -1;
        internal int? PendingDpiIndex;
        internal bool CanSetDpi;
        internal bool IsNativeDpi;
        internal string DpiTargetToken;
        internal bool HasWritableDpi { get { return CanSetDpi && DpiStages != null && DpiStages.Length >= 1; } }
    }

    internal sealed class DesktopWidgetAudioState {
        internal bool SpeakerAvailable;
        internal bool HeadsetAvailable;
        internal bool MicrophoneAvailable;
        internal bool? MicrophoneMuted;
        internal string ActiveOutput;
        internal string PendingOutput;
        internal string SpeakerName;
        internal string HeadsetName;
        internal bool ShowOutputBar { get { return SpeakerAvailable || HeadsetAvailable; } }
    }

    internal enum DesktopWidgetExpandedHitKind {
        None, Header, DeviceRow, DpiStage, AudioSpeaker, AudioHeadset, MicMute, AudioMixer, Refresh, ControlCenter
    }

    internal struct DesktopWidgetExpandedHit {
        internal DesktopWidgetExpandedHitKind Kind;
        internal int RowIndex;
        internal int StageIndex;

        internal static DesktopWidgetExpandedHit Empty {
            get { return new DesktopWidgetExpandedHit { Kind = DesktopWidgetExpandedHitKind.None, RowIndex = -1, StageIndex = -1 }; }
        }

        internal bool SameAs(DesktopWidgetExpandedHit other) {
            return Kind == other.Kind && RowIndex == other.RowIndex && StageIndex == other.StageIndex;
        }
    }

    // Single source of truth for expanded widget geometry: shared by renderer, hit-testing and unit tests.
    internal sealed class DesktopWidgetExpandedLayout {
        internal Size LogicalSize;
        internal RectangleF HeaderRect;
        internal readonly List<RectangleF> RowRects = new List<RectangleF>();
        internal readonly List<RectangleF[]> RowDpiRects = new List<RectangleF[]>();
        internal bool HasAudioBar;
        internal RectangleF AudioBarRect;
        internal RectangleF AudioSpeakerRect;
        internal RectangleF AudioHeadsetRect;
        internal RectangleF MicMuteRect;
        internal RectangleF AudioMixerRect;
        internal float FooterDividerY;
        internal RectangleF RefreshRect;
        internal RectangleF ControlCenterRect;

        internal static DesktopWidgetExpandedLayout Build(List<DesktopWidgetEntry> entries, DesktopWidgetAudioState audio, bool largeFont) {
            var layout = new DesktopWidgetExpandedLayout();
            int width = largeFont ? 284 : 254;
            int headerH = largeFont ? 32 : 28;
            int baseRowH = largeFont ? 50 : 44;
            int dpiPillH = largeFont ? 24 : 21;
            int dpiRowGap = 4;
            int footerH = largeFont ? 34 : 30;
            int audioBarH = largeFont ? 36 : 32;

            layout.HeaderRect = new RectangleF(0, 0, width, headerH);
            float y = headerH + 2f;

            if (entries == null || entries.Count == 0) {
                y += baseRowH;
            } else {
                for (int i = 0; i < entries.Count; i++) {
                    var e = entries[i];
                    int dpiCount = e != null && e.HasWritableDpi ? Math.Min(8, e.DpiStages.Length) : 0;
                    int dpiRows = dpiCount == 0 ? 0 : (dpiCount <= 4 ? 1 : 2);
                    float dpiExtra = dpiRows > 0 ? (dpiRows * dpiPillH + (dpiRows - 1) * dpiRowGap + 6f) : 0f;
                    float rowTotalH = baseRowH + dpiExtra;
                    var rowRect = new RectangleF(8f, y, Math.Max(20f, width - 16f), rowTotalH - 2f);
                    layout.RowRects.Add(rowRect);

                    if (dpiCount > 0) {
                        var rects = new RectangleF[dpiCount];
                        int firstRowCols = dpiRows == 1 ? dpiCount : (dpiCount + 1) / 2;
                        float innerX = rowRect.X + 6f;
                        float innerW = Math.Max(24f, rowRect.Width - 12f);
                        float gap = 4f;
                        float pillTop = rowRect.Y + baseRowH - 2f;
                        for (int s = 0; s < dpiCount; s++) {
                            int rIdx = dpiRows == 1 ? 0 : (s < firstRowCols ? 0 : 1);
                            int cIdx = rIdx == 0 ? s : (s - firstRowCols);
                            int colsInRow = rIdx == 0 ? firstRowCols : (dpiCount - firstRowCols);
                            float pillW = Math.Max(18f, (innerW - gap * (colsInRow - 1)) / colsInRow);
                            rects[s] = new RectangleF(innerX + cIdx * (pillW + gap), pillTop + rIdx * (dpiPillH + dpiRowGap), pillW, dpiPillH);
                        }
                        layout.RowDpiRects.Add(rects);
                    } else {
                        layout.RowDpiRects.Add(null);
                    }
                    y += rowTotalH;
                }
            }

            if (audio != null && audio.ShowOutputBar) {
                layout.HasAudioBar = true;
                y += 4f;
                layout.AudioBarRect = new RectangleF(10f, y, Math.Max(40f, width - 20f), audioBarH);
                float btnH = audioBarH - 6f;
                float btnY = y + 3f;
                float gap = 5f;
                float micW = audio.MicrophoneAvailable ? (largeFont ? 36f : 32f) : 0f;
                float mixerW = largeFont ? 34f : 30f;
                float rightReserve = mixerW + gap + (micW > 0 ? micW + gap : 0f);
                float outputsW = Math.Max(40f, layout.AudioBarRect.Width - rightReserve);
                float half = (outputsW - gap) / 2f;
                layout.AudioSpeakerRect = new RectangleF(layout.AudioBarRect.X, btnY, half, btnH);
                layout.AudioHeadsetRect = new RectangleF(layout.AudioBarRect.X + half + gap, btnY, half, btnH);
                float nextX = layout.AudioHeadsetRect.Right + gap;
                if (micW > 0) {
                    layout.MicMuteRect = new RectangleF(nextX, btnY, micW, btnH);
                    nextX = layout.MicMuteRect.Right + gap;
                }
                layout.AudioMixerRect = new RectangleF(nextX, btnY, mixerW, btnH);
                y += audioBarH + 4f;
            }

            layout.FooterDividerY = y + 2f;
            float halfW = Math.Max(20f, (width - 24f) / 2f);
            layout.RefreshRect = new RectangleF(12f, layout.FooterDividerY + 2f, halfW, footerH - 2f);
            layout.ControlCenterRect = new RectangleF(12f + halfW, layout.FooterDividerY + 2f, halfW, footerH - 2f);
            int totalH = (int)Math.Ceiling(layout.FooterDividerY + footerH + 6f);
            layout.LogicalSize = new Size(width, totalH);
            return layout;
        }

        internal DesktopWidgetExpandedHit HitTest(float lx, float ly) {
            if (HeaderRect.Contains(lx, ly)) {
                return new DesktopWidgetExpandedHit { Kind = DesktopWidgetExpandedHitKind.Header, RowIndex = -1, StageIndex = -1 };
            }
            for (int i = 0; i < RowRects.Count; i++) {
                var dpiRects = i < RowDpiRects.Count ? RowDpiRects[i] : null;
                if (dpiRects != null) {
                    for (int s = 0; s < dpiRects.Length; s++) {
                        if (dpiRects[s].Contains(lx, ly)) {
                            return new DesktopWidgetExpandedHit { Kind = DesktopWidgetExpandedHitKind.DpiStage, RowIndex = i, StageIndex = s };
                        }
                    }
                }
                if (RowRects[i].Contains(lx, ly)) {
                    return new DesktopWidgetExpandedHit { Kind = DesktopWidgetExpandedHitKind.DeviceRow, RowIndex = i, StageIndex = -1 };
                }
            }
            if (HasAudioBar) {
                if (AudioSpeakerRect.Contains(lx, ly)) return new DesktopWidgetExpandedHit { Kind = DesktopWidgetExpandedHitKind.AudioSpeaker, RowIndex = -1, StageIndex = -1 };
                if (AudioHeadsetRect.Contains(lx, ly)) return new DesktopWidgetExpandedHit { Kind = DesktopWidgetExpandedHitKind.AudioHeadset, RowIndex = -1, StageIndex = -1 };
                if (!MicMuteRect.IsEmpty && MicMuteRect.Contains(lx, ly)) return new DesktopWidgetExpandedHit { Kind = DesktopWidgetExpandedHitKind.MicMute, RowIndex = -1, StageIndex = -1 };
                if (!AudioMixerRect.IsEmpty && AudioMixerRect.Contains(lx, ly)) return new DesktopWidgetExpandedHit { Kind = DesktopWidgetExpandedHitKind.AudioMixer, RowIndex = -1, StageIndex = -1 };
            }
            if (ly >= FooterDividerY) {
                if (lx < LogicalSize.Width / 2f) return new DesktopWidgetExpandedHit { Kind = DesktopWidgetExpandedHitKind.Refresh, RowIndex = -1, StageIndex = -1 };
                return new DesktopWidgetExpandedHit { Kind = DesktopWidgetExpandedHitKind.ControlCenter, RowIndex = -1, StageIndex = -1 };
            }
            return DesktopWidgetExpandedHit.Empty;
        }
    }

    internal static class DesktopWidgetClickThroughPolicy {
        internal static bool ResolveEffectiveClickThrough(bool configuredClickThrough, bool expanded, bool dragging, bool menuVisible, bool tempUnlockActive) {
            return configuredClickThrough && !expanded && !dragging && !menuVisible && !tempUnlockActive;
        }
    }

    internal enum DesktopWidgetMicroAnimKind {
        None = 0,
        ChargingStarted = 1,
        BatteryFull = 2,
        DeviceConnected = 3,
        FirstAdapted = 4
    }

    internal sealed class DesktopWidgetMicroAnimState {
        struct PrevDeviceSnapshot {
            public bool Online;
            public bool Charging;
            public int Percent;
        }

        struct ActiveMicroEvent {
            public DesktopWidgetMicroAnimKind Kind;
            public long StartMs;
            public int DurationMs;
        }

        readonly Dictionary<string, PrevDeviceSnapshot> prevByDevice = new Dictionary<string, PrevDeviceSnapshot>(StringComparer.Ordinal);
        readonly Dictionary<string, ActiveMicroEvent> activeByDevice = new Dictionary<string, ActiveMicroEvent>(StringComparer.Ordinal);
        bool hasBaseline;

        internal bool HasActive { get { return activeByDevice.Count > 0; } }

        internal bool RecordEntries(List<DesktopWidgetEntry> entries, long nowMs, bool enabled) {
            if (entries == null) return false;
            bool triggered = false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < entries.Count; i++) {
                var e = entries[i];
                if (e == null || String.IsNullOrEmpty(e.Id)) continue;
                seen.Add(e.Id);
                bool online = e.Fresh;
                bool charging = e.Fresh && e.Charging;
                int pct = e.Percent.HasValue ? e.Percent.Value : -1;

                PrevDeviceSnapshot prev;
                bool hadPrev = prevByDevice.TryGetValue(e.Id, out prev);
                if (enabled && hasBaseline) {
                    if (online && pct >= 100 && (!hadPrev || prev.Percent < 100)) {
                        Trigger(e.Id, DesktopWidgetMicroAnimKind.BatteryFull, nowMs, 2000);
                        triggered = true;
                    } else if (online && charging && (!hadPrev || !prev.Charging)) {
                        Trigger(e.Id, DesktopWidgetMicroAnimKind.ChargingStarted, nowMs, 1800);
                        triggered = true;
                    } else if (online && (!hadPrev || !prev.Online)) {
                        Trigger(e.Id, DesktopWidgetMicroAnimKind.DeviceConnected, nowMs, 1200);
                        triggered = true;
                    }
                }
                prevByDevice[e.Id] = new PrevDeviceSnapshot { Online = online, Charging = charging, Percent = pct };
            }
            if (prevByDevice.Count > seen.Count + 8) {
                var stale = new List<string>();
                foreach (var k in prevByDevice.Keys) if (!seen.Contains(k)) stale.Add(k);
                for (int i = 0; i < stale.Count; i++) prevByDevice.Remove(stale[i]);
            }
            hasBaseline = true;
            if (!enabled) {
                activeByDevice.Clear();
                return false;
            }
            Prune(nowMs);
            return triggered || activeByDevice.Count > 0;
        }

        internal bool TriggerFirstAdapted(string deviceId, long nowMs, bool enabled) {
            if (!enabled || String.IsNullOrEmpty(deviceId)) return false;
            Trigger(deviceId, DesktopWidgetMicroAnimKind.FirstAdapted, nowMs, 2200);
            return true;
        }

        void Trigger(string deviceId, DesktopWidgetMicroAnimKind kind, long nowMs, int durationMs) {
            activeByDevice[deviceId] = new ActiveMicroEvent {
                Kind = kind,
                StartMs = nowMs,
                DurationMs = Math.Max(120, durationMs)
            };
        }

        internal bool Prune(long nowMs) {
            if (activeByDevice.Count == 0) return false;
            List<string> expired = null;
            foreach (var kv in activeByDevice) {
                if (nowMs - kv.Value.StartMs >= kv.Value.DurationMs) {
                    if (expired == null) expired = new List<string>();
                    expired.Add(kv.Key);
                }
            }
            if (expired != null) {
                for (int i = 0; i < expired.Count; i++) activeByDevice.Remove(expired[i]);
            }
            return activeByDevice.Count > 0;
        }

        internal bool TryGet(string deviceId, long nowMs, out DesktopWidgetMicroAnimKind kind, out float progress) {
            kind = DesktopWidgetMicroAnimKind.None;
            progress = 0f;
            if (String.IsNullOrEmpty(deviceId) || activeByDevice.Count == 0) return false;
            ActiveMicroEvent ev;
            if (!activeByDevice.TryGetValue(deviceId, out ev)) return false;
            long elapsed = nowMs - ev.StartMs;
            if (elapsed < 0 || elapsed >= ev.DurationMs) return false;
            kind = ev.Kind;
            progress = Math.Max(0f, Math.Min(1f, (float)elapsed / ev.DurationMs));
            return true;
        }

        internal void Clear() {
            activeByDevice.Clear();
        }
    }

    internal sealed class DesktopWidgetRenderer {
        internal static int ResolveEffectiveBackgroundOpacity(DesktopWidgetSettings cfg, bool expanded) {
            if (VisualDesign.HighContrast) return 100;
            if (cfg != null && BackdropColorSampler.NormalizeSurfaceMode(cfg.SurfaceMode) == "transparent") {
                return expanded ? 86 : 0;
            }
            int raw = cfg != null ? Math.Max(0, Math.Min(100, cfg.BackgroundOpacityPercent)) : 100;
            // Expanded interactive panel keeps a readable frosted backing even when collapsed widget is 0% transparent.
            return expanded ? Math.Max(82, raw) : raw;
        }

        static bool HasExplicitThemeLock() {
            var pref = DeviceSettings.Current;
            if (pref == null) return false;
            return String.Equals(pref.Theme, "light", StringComparison.OrdinalIgnoreCase)
                || String.Equals(pref.Theme, "dark", StringComparison.OrdinalIgnoreCase);
        }

        static void ResolveTransparentInk(ThemePalette palette, bool dark, DesktopWidgetSettings cfg, int bgOpacity, BackdropSample backdrop, out Color fg, out Color muted, out Color halo, out bool useHalo, bool shellDrawn = false) {
            if (shellDrawn && !VisualDesign.HighContrast) {
                fg = Color.FromArgb(248, 250, 252);
                muted = Color.FromArgb(216, 224, 234);
                useHalo = bgOpacity <= 45;
                halo = useHalo ? Color.FromArgb(178, 8, 12, 20) : Color.Transparent;
                return;
            }
            string surfaceMode = cfg != null ? BackdropColorSampler.NormalizeSurfaceMode(cfg.SurfaceMode) : "card";
            bool autoBlend = surfaceMode == "auto_blend" && bgOpacity > 0;
            bool themeLocked = HasExplicitThemeLock();
            useHalo = !VisualDesign.HighContrast && (bgOpacity <= 45 || (autoBlend && !themeLocked && backdrop != null && backdrop.IsHighVariance));
            Color customFg = Color.Empty;
            if (!VisualDesign.HighContrast && cfg != null && BackdropColorSampler.TryParseHexColor(cfg.CustomTextColor, out customFg)) {
                fg = customFg;
                muted = Color.FromArgb(196, customFg);
                bool lightCustomFg = BackdropColorSampler.ComputeRelativeLuminance(customFg) >= BackdropColorSampler.DarkLuminanceThreshold;
                halo = useHalo
                    ? (lightCustomFg ? Color.FromArgb(178, 8, 12, 20) : Color.FromArgb(200, 255, 255, 255))
                    : Color.Transparent;
                return;
            }
            Color customBg = Color.Empty;
            bool hasCustomBg = !VisualDesign.HighContrast && cfg != null && bgOpacity > 0 && surfaceMode != "transparent" && BackdropColorSampler.TryParseHexColor(cfg.CustomBackgroundColor, out customBg);
            if (hasCustomBg) {
                bool lightInkOnCustomBg = BackdropColorSampler.ComputeRelativeLuminance(customBg) < BackdropColorSampler.DarkLuminanceThreshold;
                if (lightInkOnCustomBg) {
                    fg = Color.FromArgb(248, 250, 252);
                    muted = Color.FromArgb(216, 224, 234);
                    halo = useHalo ? Color.FromArgb(178, 8, 12, 20) : Color.Transparent;
                } else {
                    fg = Color.FromArgb(20, 24, 32);
                    muted = Color.FromArgb(52, 60, 74);
                    halo = useHalo ? Color.FromArgb(200, 255, 255, 255) : Color.Transparent;
                }
                return;
            }
            if (!useHalo && (!autoBlend || themeLocked)) {
                fg = palette.Foreground;
                muted = palette.Muted;
                halo = Color.Transparent;
                return;
            }
            string tone = DesktopWidgetGeometry.NormalizeTextTone(cfg != null ? cfg.TransparentTextTone : "auto");
            bool lightInk;
            if (tone == "light") lightInk = true;
            else if (tone == "dark") lightInk = false;
            else if (autoBlend && themeLocked) lightInk = dark;
            else if (backdrop != null) lightInk = backdrop.IsDarkBackdrop;
            else lightInk = dark;
            if (lightInk) {
                fg = Color.FromArgb(248, 250, 252);
                muted = Color.FromArgb(224, 232, 240);
                halo = useHalo ? Color.FromArgb(178, 8, 12, 20) : Color.Transparent;
            } else {
                fg = Color.FromArgb(20, 24, 32);
                muted = Color.FromArgb(52, 60, 74);
                halo = useHalo ? Color.FromArgb(200, 255, 255, 255) : Color.Transparent;
            }
        }

        static void DrawContrastLabel(Graphics g, string text, RectangleF rect, float px, bool bold, Color fg, StringAlignment align, bool useHalo, Color halo, StringTrimming trimming = StringTrimming.EllipsisCharacter) {
            if (useHalo && halo.A > 0) {
                float[] ox = { -0.9f, 0.9f, 0f, 0f, 0f };
                float[] oy = { 0f, 0f, -0.9f, 0.9f, 1.2f };
                for (int i = 0; i < ox.Length; i++) {
                    var sr = new RectangleF(rect.X + ox[i], rect.Y + oy[i], rect.Width, rect.Height);
                    Color c = i == 4 ? Color.FromArgb(halo.A, halo) : Color.FromArgb(Math.Max(60, (int)halo.A * 2 / 3), halo);
                    CompactRenderer.DrawLabel(g, text, sr, px, bold, c, align, trimming);
                }
            }
            CompactRenderer.DrawLabel(g, text, rect, px, bold, fg, align, trimming);
        }

        static void DrawContrastSymbol(Graphics g, string symbol, RectangleF rect, Color fg, bool useHalo, Color halo, string deviceKey = null, bool dimmed = false) {
            if (!String.IsNullOrEmpty(deviceKey)) {
                var pref = DeviceSettings.Current;
                string vMode = AudioBindings.NormalizePopupDeviceVisualMode(pref != null ? pref.PopupDeviceVisualMode : "photo");
                if (vMode == "photo_everywhere" && CustomDeviceCardImageStore.HasCustomCardImage(deviceKey)) {
                    var photoRect = RectangleF.Inflate(rect, Math.Min(3f, rect.Width * 0.16f), Math.Min(3f, rect.Height * 0.16f));
                    if (CustomDeviceCardImageStore.TryDrawCompactThumbnail(g, deviceKey, photoRect, dimmed, false)) return;
                }
                if (CustomDeviceIconStore.TryDrawCustomIcon(g, deviceKey, rect, dimmed)) return;
            }
            if (useHalo && halo.A > 0) {
                var sr = new RectangleF(rect.X, rect.Y + 0.9f, rect.Width, rect.Height);
                CompactRenderer.DrawSymbol(g, symbol, sr, halo);
            }
            CompactRenderer.DrawSymbol(g, symbol, rect, fg);
        }

        internal static void Paint(Graphics g, SizeF logicalSize, List<DesktopWidgetEntry> entries, ThemePalette palette, bool dark, DesktopWidgetSettings cfg, bool expanded, bool edgeStripMode, bool hiddenEdgeTab, int hoveredRow) {
            var hit = hoveredRow >= 0
                ? new DesktopWidgetExpandedHit { Kind = DesktopWidgetExpandedHitKind.DeviceRow, RowIndex = hoveredRow, StageIndex = -1 }
                : DesktopWidgetExpandedHit.Empty;
            Paint(g, logicalSize, entries, palette, dark, cfg, expanded, edgeStripMode, hiddenEdgeTab, null, hit, false);
        }

        internal static void Paint(Graphics g, SizeF logicalSize, List<DesktopWidgetEntry> entries, ThemePalette palette, bool dark, DesktopWidgetSettings cfg, bool expanded, bool edgeStripMode, bool hiddenEdgeTab, DesktopWidgetAudioState audio, DesktopWidgetExpandedHit hoverHit, bool tempUnlocked = false, BackdropSample backdrop = null, string semanticColorMode = null, DesktopWidgetMicroAnimState microAnim = null, long animNowMs = 0, float micMutePressSink = 0f) {
            if (hiddenEdgeTab) {
                string edge = DesktopWidgetGeometry.NormalizeEdge(cfg != null ? cfg.DockEdge : "right");
                string hiddenStyle = DesktopWidgetGeometry.NormalizeHiddenStyle(cfg != null ? cfg.HiddenStyle : "handle");
                PaintHiddenTab(g, logicalSize, entries, palette, dark, edge, hiddenStyle);
                return;
            }
            int bgOpacity = ResolveEffectiveBackgroundOpacity(cfg, expanded);
            bool clickThrough = cfg != null && cfg.ClickThrough && !expanded && !tempUnlocked;
            string semMode = MicroAnimationEngine.NormalizeSemanticMode(semanticColorMode ?? (DeviceSettings.Current != null ? DeviceSettings.Current.BatterySemanticColorMode : "neutral"));
            // Clip smoothly inside the rounded card surface during morph/spring frames so text never bleeds outside.
            float clipRadius = expanded ? 12f : (edgeStripMode || DesktopWidgetGeometry.NormalizeStyle(cfg != null ? cfg.Style : "capsule") != "rings" ? Math.Min(logicalSize.Height / 2f, 22f) : 12f);
            var clipRect = new RectangleF(0.5f, 0.5f, Math.Max(4f, logicalSize.Width - 1f), Math.Max(4f, logicalSize.Height - 1f));
            var state = g.Save();
            try {
                using (var clipPath = VisualDesign.RoundRect(clipRect.X, clipRect.Y, clipRect.Width, clipRect.Height, Math.Max(2f, clipRadius))) {
                    g.SetClip(clipPath, CombineMode.Intersect);
                    if (expanded) {
                        PaintExpanded(g, logicalSize, entries, audio, palette, dark, hoverHit, bgOpacity, cfg, backdrop, semMode, microAnim, animNowMs, micMutePressSink);
                    } else {
                        string style = edgeStripMode ? "strip" : DesktopWidgetGeometry.NormalizeStyle(cfg != null ? cfg.Style : "capsule");
                        if (style == "rings") PaintRings(g, logicalSize, entries, palette, dark, cfg, bgOpacity, clickThrough, tempUnlocked, backdrop, semMode, microAnim, animNowMs);
                        else if (style == "strip") PaintStrip(g, logicalSize, entries, palette, dark, cfg, bgOpacity, clickThrough, tempUnlocked, backdrop, semMode, microAnim, animNowMs);
                        else PaintCapsule(g, logicalSize, entries, palette, dark, cfg, bgOpacity, clickThrough, tempUnlocked, backdrop, semMode, microAnim, animNowMs);
                    }
                }
            } finally {
                g.Restore(state);
            }
        }

        static bool PaintSurface(Graphics g, SizeF size, float radius, ThemePalette palette, bool dark, int bgOpacityPercent, bool clickThrough, bool tempUnlocked, DesktopWidgetSettings cfg = null, BackdropSample backdrop = null, string shellShape = null) {
            bool expanded = shellShape == null;
            var rect = new RectangleF(1.5f, 1.5f, Math.Max(4, size.Width - 3f), Math.Max(4, size.Height - 3f));
            int clampedBg = VisualDesign.HighContrast ? 100 : Math.Max(0, Math.Min(100, bgOpacityPercent));
            string surfaceMode = cfg != null ? BackdropColorSampler.NormalizeSurfaceMode(cfg.SurfaceMode) : "card";
            Color customBg = Color.Empty;
            bool hasCustomBg = !VisualDesign.HighContrast && cfg != null && BackdropColorSampler.TryParseHexColor(cfg.CustomBackgroundColor, out customBg);
            bool shell = !expanded && cfg != null && UiV2Assets.Shared.TryDrawShell(g, rect, shellShape, false,
                SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current), surfaceMode, clampedBg, cfg.CustomBackgroundColor, cfg.CustomTextColor, cfg.UseStudioShell);
            if (clampedBg <= 0 || (!expanded && surfaceMode == "transparent" && !VisualDesign.HighContrast)) {
                // True transparent background (0%): no card plate, shadow, or border.
                // When unlocked (!clickThrough), an invisible alpha=1 hit-test film lets users drag/right-click anywhere inside the capsule.
                if (!clickThrough) {
                    CompactRenderer.Fill(g, rect, Color.FromArgb(1, 0, 0, 0), radius);
                }
            } else if (!shell && !expanded && surfaceMode == "auto_blend" && !VisualDesign.HighContrast && (backdrop != null || hasCustomBg) && (hasCustomBg || !HasExplicitThemeLock())) {
                BackdropSample effSample = backdrop ?? BackdropColorSampler.FromSolidColor(dark ? Color.FromArgb(24, 25, 29) : Color.FromArgb(246, 247, 249));
                SurfaceBlendColors blend = BackdropColorSampler.ComputeBlendedPlate(effSample, "auto_blend", clampedBg, false, hasCustomBg ? cfg.CustomBackgroundColor : null);
                MicroAnimationEngine.DrawPrecisionSurface(g, rect.X, rect.Y, rect.Width, rect.Height, radius, blend.PlateFill, blend.PlateBorder, blend.TopRim, true);
            } else if (!shell) {
                float ratio = clampedBg / 100f;
                int fillA = VisualDesign.HighContrast ? 255 : Math.Max(1, (int)Math.Round(255 * ratio));
                Color flatCard = VisualDesign.HighContrast
                    ? SystemColors.Window
                    : (hasCustomBg
                        ? Color.FromArgb(fillA, customBg)
                        : Color.FromArgb(fillA, palette.Card));
                bool darkCard = hasCustomBg
                    ? BackdropColorSampler.ComputeRelativeLuminance(customBg) < BackdropColorSampler.DarkLuminanceThreshold
                    : dark;
                Color borderColor = VisualDesign.HighContrast
                    ? palette.Foreground
                    : (darkCard
                        ? Color.FromArgb((int)Math.Round(42 * ratio), 255, 255, 255)
                        : Color.FromArgb((int)Math.Round(38 * ratio), 15, 23, 42));
                MicroAnimationEngine.DrawPrecisionSurface(g, rect.X, rect.Y, rect.Width, rect.Height, radius, flatCard, borderColor, Color.Transparent, true);
            }
            if (tempUnlocked) {
                Color unlockRim = VisualDesign.HighContrast ? SystemColors.Highlight : Color.FromArgb(205, palette.Accent);
                using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                using (var pen = new Pen(unlockRim, 1.5f) { DashStyle = DashStyle.Dash }) {
                    g.DrawPath(pen, path);
                }
            }
            return shell;
        }

        // Builds an organic S-curve concave-fillet notch path anchored flush to the screen edge
        // (inspired by macOS Dynamic Island / Boring.Notch & Samsung Edge Panel).
        static GraphicsPath CreateConcaveNotchPath(RectangleF bounds, string edge, float flare, float tipRadius) {
            var p = new GraphicsPath();
            float l = bounds.Left, t = bounds.Top, r = bounds.Right, b = bounds.Bottom;
            float w = Math.Max(8f, bounds.Width), h = Math.Max(8f, bounds.Height);
            if (edge == "right") {
                float fl = Math.Max(1f, Math.Min(flare, h * 0.24f));
                float rad = Math.Max(1.5f, Math.Min(tipRadius, Math.Min(w * 0.6f, (h - fl * 2f) * 0.45f)));
                float bodyTop = t + fl;
                float bodyBot = Math.Max(bodyTop + rad * 2f, b - fl);
                float bodyLeft = l;
                p.AddBezier(r, t, r, t + fl * 0.62f, r - Math.Min(w * 0.48f, fl * 0.9f), bodyTop, bodyLeft + rad, bodyTop);
                p.AddArc(bodyLeft, bodyTop, rad * 2f, rad * 2f, 270, -90);
                p.AddLine(bodyLeft, bodyTop + rad, bodyLeft, bodyBot - rad);
                p.AddArc(bodyLeft, bodyBot - rad * 2f, rad * 2f, rad * 2f, 180, -90);
                p.AddBezier(bodyLeft + rad, bodyBot, r - Math.Min(w * 0.48f, fl * 0.9f), bodyBot, r, b - fl * 0.62f, r, b);
                p.AddLine(r, b, r, t);
            } else if (edge == "left") {
                float fl = Math.Max(1f, Math.Min(flare, h * 0.24f));
                float rad = Math.Max(1.5f, Math.Min(tipRadius, Math.Min(w * 0.6f, (h - fl * 2f) * 0.45f)));
                float bodyTop = t + fl;
                float bodyBot = Math.Max(bodyTop + rad * 2f, b - fl);
                float bodyRight = r;
                p.AddBezier(l, t, l, t + fl * 0.62f, l + Math.Min(w * 0.48f, fl * 0.9f), bodyTop, bodyRight - rad, bodyTop);
                p.AddArc(bodyRight - rad * 2f, bodyTop, rad * 2f, rad * 2f, 270, 90);
                p.AddLine(bodyRight, bodyTop + rad, bodyRight, bodyBot - rad);
                p.AddArc(bodyRight - rad * 2f, bodyBot - rad * 2f, rad * 2f, rad * 2f, 0, 90);
                p.AddBezier(bodyRight - rad, bodyBot, l + Math.Min(w * 0.48f, fl * 0.9f), bodyBot, l, b - fl * 0.62f, l, b);
                p.AddLine(l, b, l, t);
            } else if (edge == "top") {
                float fl = Math.Max(1f, Math.Min(flare, w * 0.22f));
                float rad = Math.Max(1.5f, Math.Min(tipRadius, Math.Min(h * 0.6f, (w - fl * 2f) * 0.45f)));
                float bodyLeft = l + fl;
                float bodyRight = Math.Max(bodyLeft + rad * 2f, r - fl);
                float bodyBot = b;
                p.AddBezier(l, t, l + fl * 0.62f, t, bodyLeft, t + Math.Min(h * 0.48f, fl * 0.9f), bodyLeft, bodyBot - rad);
                p.AddArc(bodyLeft, bodyBot - rad * 2f, rad * 2f, rad * 2f, 180, -90);
                p.AddLine(bodyLeft + rad, bodyBot, bodyRight - rad, bodyBot);
                p.AddArc(bodyRight - rad * 2f, bodyBot - rad * 2f, rad * 2f, rad * 2f, 90, -90);
                p.AddBezier(bodyRight, bodyBot - rad, bodyRight, t + Math.Min(h * 0.48f, fl * 0.9f), r - fl * 0.62f, t, r, t);
                p.AddLine(r, t, l, t);
            } else {
                float fl = Math.Max(1f, Math.Min(flare, w * 0.22f));
                float rad = Math.Max(1.5f, Math.Min(tipRadius, Math.Min(h * 0.6f, (w - fl * 2f) * 0.45f)));
                float bodyLeft = l + fl;
                float bodyRight = Math.Max(bodyLeft + rad * 2f, r - fl);
                float bodyTop = t;
                p.AddBezier(l, b, l + fl * 0.62f, b, bodyLeft, b - Math.Min(h * 0.48f, fl * 0.9f), bodyLeft, bodyTop + rad);
                p.AddArc(bodyLeft, bodyTop, rad * 2f, rad * 2f, 180, 90);
                p.AddLine(bodyLeft + rad, bodyTop, bodyRight - rad, bodyTop);
                p.AddArc(bodyRight - rad * 2f, bodyTop, rad * 2f, rad * 2f, 270, 90);
                p.AddBezier(bodyRight, bodyTop + rad, bodyRight, b - Math.Min(h * 0.48f, fl * 0.9f), r - fl * 0.62f, b, r, b);
                p.AddLine(r, b, l, b);
            }
            p.CloseFigure();
            return p;
        }

        // Draws multi-layer soft ambient drop shadow + subtle light halo so translucent glass floats crisply
        // on pure white, pure black, and vivid wallpapers without heavy black borders.
        static void PaintSoftCapsuleShadow(Graphics g, RectangleF body, float radius, bool dark) {
            if (VisualDesign.HighContrast) return;
            // Subtle outer pale aura keeps dark glass legible on pure black wallpapers
            if (dark) {
                var aura = RectangleF.Inflate(body, 2.2f, 2.2f);
                CompactRenderer.Fill(g, aura, Color.FromArgb(16, 255, 255, 255), radius + 2.2f);
            }
            float[] spreads = { 4.2f, 2.8f, 1.6f, 0.7f };
            int[] alphas = dark ? new[] { 8, 15, 24, 34 } : new[] { 6, 12, 20, 30 };
            for (int i = 0; i < spreads.Length; i++) {
                var sr = RectangleF.Inflate(body, spreads[i], spreads[i]);
                sr.Offset(0f, 0.6f);
                CompactRenderer.Fill(g, sr, Color.FromArgb(alphas[i], 10, 14, 22), radius + spreads[i]);
            }
        }

        static void ResolveEdgeBatterySummary(List<DesktopWidgetEntry> entries, out int? primaryPct, out bool anyLow, out bool anyCharging, out Color statusColor) {
            primaryPct = null;
            anyLow = false;
            anyCharging = false;
            if (entries != null) {
                foreach (var e in entries) {
                    if (e == null) continue;
                    if (e.Percent.HasValue && e.Fresh) {
                        if (!primaryPct.HasValue || e.Percent.Value < primaryPct.Value) primaryPct = e.Percent.Value;
                        if (e.Low) anyLow = true;
                        if (e.Charging) anyCharging = true;
                    }
                }
            }
            statusColor = anyCharging
                ? Color.FromArgb(46, 214, 132)
                : anyLow
                    ? Color.FromArgb(244, 96, 102)
                    : primaryPct.HasValue
                        ? (primaryPct.Value <= 30 ? Color.FromArgb(245, 182, 66) : Color.FromArgb(56, 212, 136))
                        : Color.FromArgb(156, 168, 184);
        }

        // Modern glassmorphic edge-hidden tabs in 3 selectable styles:
        // - handle ("琉璃丝带"): floating frosted glass ribbon 3px off screen edge with feathered status glow core
        // - peek ("灵动耳翼"): S-curve concave-fillet notch anchored to edge with crisp embedded mini battery ring
        // - dot ("微光露珠"): floating frosted micro-capsule with radial-glow liquid battery jewel
        static void PaintHiddenTab(Graphics g, SizeF size, List<DesktopWidgetEntry> entries, ThemePalette palette, bool dark, string edge, string hiddenStyle) {
            // Paint an invisible alpha=1 hit-test film across the edge-anchored canvas so flinging the cursor
            // right onto the 0px screen boundary always triggers WM_MOUSEENTER (never passes through alpha=0 gaps).
            using (var hitFilm = new SolidBrush(Color.FromArgb(1, 0, 0, 0))) {
                g.FillRectangle(hitFilm, 0f, 0f, size.Width, size.Height);
            }
            int? primaryPct; bool anyLow, anyCharging; Color coreColor;
            ResolveEdgeBatterySummary(entries, out primaryPct, out anyLow, out anyCharging, out coreColor);
            string style = DesktopWidgetGeometry.NormalizeHiddenStyle(hiddenStyle);
            if (style == "peek") {
                PaintHiddenPeek(g, size, primaryPct, anyLow, anyCharging, coreColor, palette, dark, edge);
                return;
            }
            if (style == "dot") {
                PaintHiddenDot(g, size, anyLow, anyCharging, coreColor, dark, edge);
                return;
            }
            PaintHiddenHandle(g, size, anyLow, anyCharging, coreColor, dark, edge);
        }

        static void PaintHiddenHandle(Graphics g, SizeF size, bool anyLow, bool anyCharging, Color coreColor, bool dark, string edge) {
            bool vertical = edge == "left" || edge == "right" || size.Height > size.Width;
            RectangleF body;
            if (vertical) {
                float bw = 6f;
                float bh = Math.Max(22f, size.Height - 16f);
                float bx = edge == "left" ? 3.5f : edge == "right" ? Math.Max(2f, size.Width - bw - 3.5f) : (size.Width - bw) / 2f;
                body = new RectangleF(bx, (size.Height - bh) / 2f, bw, bh);
            } else {
                float bh = 6f;
                float bw = Math.Max(22f, size.Width - 16f);
                float by = edge == "top" ? 3.5f : edge == "bottom" ? Math.Max(2f, size.Height - bh - 3.5f) : (size.Height - bh) / 2f;
                body = new RectangleF((size.Width - bw) / 2f, by, bw, bh);
            }
            float radius = Math.Min(body.Width, body.Height) / 2f;

            // Pure flat edge handle: solid crisp fill + uniform 1px border (no fake drop shadow or 3D bevel)
            using (var path = VisualDesign.RoundRect(body.X, body.Y, body.Width, body.Height, radius)) {
                if (VisualDesign.HighContrast) {
                    using (var b = new SolidBrush(SystemColors.Window)) g.FillPath(b, path);
                    using (var p = new Pen(SystemColors.WindowText, 1f)) g.DrawPath(p, path);
                } else {
                    Color fill = dark ? Color.FromArgb(220, 34, 38, 46) : Color.FromArgb(236, 249, 250, 252);
                    Color border = dark ? Color.FromArgb(64, 255, 255, 255) : Color.FromArgb(52, 15, 23, 42);
                    using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                    using (var p = new Pen(border, 1f)) g.DrawPath(p, path);
                }
            }

            Color ribbonColor = VisualDesign.HighContrast
                ? SystemColors.Highlight
                : (!dark && !anyLow ? Color.FromArgb(26, 152, 92) : coreColor);
            RectangleF coreRect = vertical
                ? new RectangleF(body.X + (body.Width - 2.4f) / 2f, body.Y + 9f, 2.4f, Math.Max(10f, body.Height - 18f))
                : new RectangleF(body.X + 9f, body.Y + (body.Height - 2.4f) / 2f, Math.Max(10f, body.Width - 18f), 2.4f);
            CompactRenderer.Fill(g, coreRect, ribbonColor, 1.2f);

            if (anyCharging) {
                float dot = 2.6f;
                using (var wb = new SolidBrush(Color.White)) {
                    g.FillEllipse(wb, coreRect.X + (coreRect.Width - dot) / 2f, coreRect.Y + (coreRect.Height - dot) / 2f, dot, dot);
                }
            }
        }

        static void PaintHiddenPeek(Graphics g, SizeF size, int? primaryPct, bool anyLow, bool anyCharging, Color coreColor, ThemePalette palette, bool dark, string edge) {
            bool vertical = edge == "left" || edge == "right";
            float padShadow = 7f;
            RectangleF notchBounds;
            if (edge == "right") notchBounds = new RectangleF(padShadow, padShadow, Math.Max(14f, size.Width - padShadow), Math.Max(28f, size.Height - padShadow * 2f));
            else if (edge == "left") notchBounds = new RectangleF(0f, padShadow, Math.Max(14f, size.Width - padShadow), Math.Max(28f, size.Height - padShadow * 2f));
            else if (edge == "top") notchBounds = new RectangleF(padShadow, 0f, Math.Max(28f, size.Width - padShadow * 2f), Math.Max(14f, size.Height - padShadow));
            else notchBounds = new RectangleF(padShadow, padShadow, Math.Max(28f, size.Width - padShadow * 2f), Math.Max(14f, size.Height - padShadow));

            float flare = vertical ? 11f : 10f;
            float tipRadius = vertical ? 12f : 11f;

            // Multi-layer soft shadow hugging the S-curve concave notch silhouette
            if (!VisualDesign.HighContrast) {
                if (dark) {
                    var auraRect = RectangleF.Inflate(notchBounds, 1.8f, 1.8f);
                    using (var ap = CreateConcaveNotchPath(auraRect, edge, flare + 1f, tipRadius + 1.5f))
                    using (var ab = new SolidBrush(Color.FromArgb(14, 255, 255, 255))) g.FillPath(ab, ap);
                }
                float[] spreads = { 4.2f, 2.7f, 1.4f, 0.5f };
                int[] alphas = dark ? new[] { 7, 13, 21, 30 } : new[] { 5, 10, 17, 26 };
                for (int i = 0; i < spreads.Length; i++) {
                    var sr = notchBounds;
                    if (edge == "right") sr = new RectangleF(notchBounds.X - spreads[i], notchBounds.Y - spreads[i], notchBounds.Width + spreads[i], notchBounds.Height + spreads[i] * 2f);
                    else if (edge == "left") sr = new RectangleF(notchBounds.X, notchBounds.Y - spreads[i], notchBounds.Width + spreads[i], notchBounds.Height + spreads[i] * 2f);
                    else if (edge == "top") sr = new RectangleF(notchBounds.X - spreads[i], notchBounds.Y, notchBounds.Width + spreads[i] * 2f, notchBounds.Height + spreads[i]);
                    else sr = new RectangleF(notchBounds.X - spreads[i], notchBounds.Y - spreads[i], notchBounds.Width + spreads[i] * 2f, notchBounds.Height + spreads[i]);
                    using (var sp = CreateConcaveNotchPath(sr, edge, flare + spreads[i] * 0.4f, tipRadius + spreads[i] * 0.8f))
                    using (var sb = new SolidBrush(Color.FromArgb(alphas[i], 10, 14, 22))) g.FillPath(sb, sp);
                }
            }

            using (var notchPath = CreateConcaveNotchPath(notchBounds, edge, flare, tipRadius)) {
                if (VisualDesign.HighContrast) {
                    using (var b = new SolidBrush(SystemColors.Window)) g.FillPath(b, notchPath);
                    using (var p = new Pen(SystemColors.WindowText, 1f)) g.DrawPath(p, notchPath);
                } else {
                    Color c1 = dark ? Color.FromArgb(236, 36, 41, 52) : Color.FromArgb(242, 255, 255, 255);
                    Color c2 = dark ? Color.FromArgb(228, 20, 24, 32) : Color.FromArgb(230, 238, 243, 250);
                    using (var lgb = new LinearGradientBrush(RectangleF.Inflate(notchBounds, 1f, 1f), c1, c2, vertical ? LinearGradientMode.Horizontal : LinearGradientMode.Vertical)) {
                        g.FillPath(lgb, notchPath);
                    }
                    using (var borderPen = new Pen(dark ? Color.FromArgb(62, 255, 255, 255) : Color.FromArgb(58, 18, 26, 38), 0.85f)) {
                        g.DrawPath(borderPen, notchPath);
                    }
                }
            }

            Color accent = VisualDesign.HighContrast
                ? SystemColors.Highlight
                : (dark ? coreColor : (anyLow ? Color.FromArgb(214, 52, 58) : (primaryPct.HasValue && primaryPct.Value <= 30 ? Color.FromArgb(204, 134, 16) : Color.FromArgb(22, 162, 92))));
            Color trackColor = VisualDesign.HighContrast
                ? SystemColors.ControlDark
                : (dark ? Color.FromArgb(44, 255, 255, 255) : Color.FromArgb(30, 15, 23, 42));
            Color fgColor = VisualDesign.HighContrast
                ? SystemColors.WindowText
                : (anyLow ? accent : (dark ? Color.FromArgb(244, 247, 252) : Color.FromArgb(24, 30, 40)));

            if (vertical) {
                // Crisp embedded mini battery ring centered inside the organic concave ear
                float ringSize = Math.Min(VisualDesign.LargeFont ? 25f : 23f, Math.Max(14f, notchBounds.Width - 10f));
                float rx = edge == "right" ? notchBounds.Left + (notchBounds.Width - ringSize) / 2f + 1.5f : notchBounds.Left + (notchBounds.Width - ringSize) / 2f - 1.5f;
                float ry = notchBounds.Top + (notchBounds.Height - ringSize) / 2f;
                var ring = new RectangleF(rx, ry, ringSize, ringSize);
                using (var tp = new Pen(trackColor, 2.4f)) g.DrawEllipse(tp, ring);
                if (primaryPct.HasValue) {
                    float sweep = 360f * Math.Max(0, Math.Min(100, primaryPct.Value)) / 100f;
                    if (sweep > 0.5f) {
                        using (var ap = new Pen(accent, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(ap, ring, -90f, sweep);
                    }
                }
                string digits = primaryPct.HasValue ? primaryPct.Value.ToString() : "--";
                float digitPx = digits.Length >= 3 ? (VisualDesign.LargeFont ? 8.5f : 8f) : (VisualDesign.LargeFont ? 10.5f : 9.5f);
                CompactRenderer.DrawLabel(g, digits, ring, digitPx, true, fgColor, StringAlignment.Center, StringTrimming.None);
                if (anyCharging) {
                    CompactRenderer.DrawSymbol(g, "bolt", new RectangleF(ring.X + (ring.Width - 6.5f) / 2f, ring.Bottom + 1.5f, 6.5f, 7.5f), accent);
                }
            } else {
                // Horizontal notch: compact 16px ring + single-line crisp percentage
                float ringSize = 15f;
                float cy = notchBounds.Top + (notchBounds.Height - ringSize) / 2f + (edge == "top" ? -0.5f : 0.5f);
                float startX = notchBounds.Left + flare + 2f;
                var ring = new RectangleF(startX, cy, ringSize, ringSize);
                using (var tp = new Pen(trackColor, 2.2f)) g.DrawEllipse(tp, ring);
                if (primaryPct.HasValue) {
                    float sweep = 360f * Math.Max(0, Math.Min(100, primaryPct.Value)) / 100f;
                    if (sweep > 0.5f) {
                        using (var ap = new Pen(accent, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(ap, ring, -90f, sweep);
                    }
                }
                if (anyCharging) {
                    CompactRenderer.DrawSymbol(g, "bolt", new RectangleF(ring.X + (ring.Width - 7f) / 2f, ring.Y + (ring.Height - 8f) / 2f, 7f, 8f), accent);
                }
                string label = primaryPct.HasValue ? primaryPct.Value + "%" : "--";
                float textX = ring.Right + 4f;
                float textW = Math.Max(20f, notchBounds.Right - flare - textX);
                float notchFont = label.Length >= 4 ? (VisualDesign.LargeFont ? 10.8f : 9.8f) : (VisualDesign.LargeFont ? 11.5f : 10.5f);
                CompactRenderer.DrawLabel(g, label, new RectangleF(textX, notchBounds.Top + (edge == "top" ? -0.5f : 0.5f), textW, notchBounds.Height), notchFont, true, fgColor, StringAlignment.Near, StringTrimming.None);
            }
        }

        static void PaintHiddenDot(Graphics g, SizeF size, bool anyLow, bool anyCharging, Color coreColor, bool dark, string edge) {
            bool vertical = edge == "left" || edge == "right" || size.Height > size.Width;
            RectangleF body;
            if (vertical) {
                float bw = 12f, bh = 22f;
                float bx = edge == "left" ? 4f : edge == "right" ? Math.Max(3f, size.Width - bw - 4f) : (size.Width - bw) / 2f;
                body = new RectangleF(bx, (size.Height - bh) / 2f, bw, bh);
            } else {
                float bw = 22f, bh = 12f;
                float by = edge == "top" ? 4f : edge == "bottom" ? Math.Max(3f, size.Height - bh - 4f) : (size.Height - bh) / 2f;
                body = new RectangleF((size.Width - bw) / 2f, by, bw, bh);
            }
            float radius = Math.Min(body.Width, body.Height) / 2f;
            PaintSoftCapsuleShadow(g, body, radius, dark);

            using (var path = VisualDesign.RoundRect(body.X, body.Y, body.Width, body.Height, radius)) {
                if (VisualDesign.HighContrast) {
                    using (var b = new SolidBrush(SystemColors.Window)) g.FillPath(b, path);
                    using (var p = new Pen(SystemColors.WindowText, 1f)) g.DrawPath(p, path);
                } else {
                    Color c1 = dark ? Color.FromArgb(228, 44, 50, 62) : Color.FromArgb(238, 255, 255, 255);
                    Color c2 = dark ? Color.FromArgb(218, 22, 26, 34) : Color.FromArgb(224, 236, 241, 248);
                    using (var lgb = new LinearGradientBrush(RectangleF.Inflate(body, 0.5f, 0.5f), c1, c2, LinearGradientMode.Vertical)) {
                        g.FillPath(lgb, path);
                    }
                    using (var outerPen = new Pen(dark ? Color.FromArgb(84, 0, 0, 0) : Color.FromArgb(58, 18, 26, 38), 0.85f)) {
                        g.DrawPath(outerPen, path);
                    }
                    var inner = RectangleF.Inflate(body, -0.75f, -0.75f);
                    if (inner.Width > 2f && inner.Height > 2f) {
                        using (var innerPath = VisualDesign.RoundRect(inner.X, inner.Y, inner.Width, inner.Height, Math.Max(1f, radius - 0.75f)))
                        using (var rimPen = new Pen(dark ? Color.FromArgb(72, 255, 255, 255) : Color.FromArgb(215, 255, 255, 255), 0.75f)) {
                            g.DrawPath(rimPen, innerPath);
                        }
                    }
                }
            }

            float cx = body.X + body.Width / 2f;
            float cy = body.Y + body.Height / 2f;
            Color jewelColor = VisualDesign.HighContrast
                ? SystemColors.Highlight
                : (!dark && !anyLow ? Color.FromArgb(24, 174, 102) : coreColor);

            // Soft radial glow around the liquid jewel
            if (!VisualDesign.HighContrast) {
                float halo = 11.5f;
                using (var gp = new GraphicsPath()) {
                    gp.AddEllipse(cx - halo / 2f, cy - halo / 2f, halo, halo);
                    using (var pgb = new PathGradientBrush(gp)) {
                        pgb.CenterPoint = new PointF(cx, cy);
                        pgb.CenterColor = Color.FromArgb(dark ? 115 : 82, jewelColor);
                        pgb.SurroundColors = new[] { Color.FromArgb(0, jewelColor) };
                        g.FillPath(pgb, gp);
                    }
                }
            }
            float dot = 5.6f;
            using (var db = new SolidBrush(jewelColor)) {
                g.FillEllipse(db, cx - dot / 2f, cy - dot / 2f, dot, dot);
            }
            if (anyCharging) {
                float inner = 2.4f;
                using (var wb = new SolidBrush(Color.White)) g.FillEllipse(wb, cx - inner / 2f, cy - inner / 2f, inner, inner);
            } else if (!VisualDesign.HighContrast) {
                // Subtle specular highlight for liquid-drop finish
                using (var sp = new SolidBrush(Color.FromArgb(145, 255, 255, 255))) g.FillEllipse(sp, cx - 1.5f, cy - 1.7f, 1.8f, 1.8f);
            }
        }

        static void DrawRingMicroOverlay(Graphics g, RectangleF ring, DesktopWidgetMicroAnimKind kind, float progress, Color level, Color accent, bool dark, double nowMs = 0.0) {
            if (kind == DesktopWidgetMicroAnimKind.None || VisualDesign.HighContrast) return;
            var pref = DeviceSettings.Current;
            var badge = pref != null ? SupporterBadgeVerifier.ResolveActive(pref) : null;
            string effMode = VisualTactilePolicy.ResolveEffectiveMode(pref, badge, true);
            if (effMode == VisualTactilePolicy.ModeMinimal) return;
            float fade = (float)Math.Sin(Math.PI * Math.Max(0f, Math.Min(1f, progress)));
            if (fade <= 0.02f) return;
            if (kind == DesktopWidgetMicroAnimKind.ChargingStarted) {
                float sweepAngle = -90f + progress * 360f;
                int a = (int)Math.Round(215 * fade);
                var outer = RectangleF.Inflate(ring, 1.5f, 1.5f);
                if (VisualTactilePolicy.CanUseChargingPulse(badge, true)) {
                    MicroAnimationEngine.DrawSupporterChargePulse(g, ring, nowMs, level, fade);
                }
                using (var pen = new Pen(Color.FromArgb(a, level), 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                    g.DrawArc(pen, outer, sweepAngle, 110f);
                }
                if (effMode == VisualTactilePolicy.ModeVivid && VisualTactilePolicy.CanUseChargingParticles(badge, true)) {
                    float cx = ring.X + ring.Width / 2f;
                    float cy = ring.Y + ring.Height / 2f;
                    float rad = Math.Max(4f, ring.Width / 2f + 2.2f);
                    for (int mi = 0; mi < 3; mi++) {
                        double ang = ((nowMs * 0.0045) + mi * 2.094) % (Math.PI * 2.0);
                        float mx = cx + (float)(Math.Cos(ang) * rad);
                        float my = cy + (float)(Math.Sin(ang) * rad);
                        using (var br = new SolidBrush(Color.FromArgb((int)Math.Round(210 * fade), level))) {
                            g.FillEllipse(br, mx - 1.3f, my - 1.3f, 2.6f, 2.6f);
                        }
                    }
                }
            } else if (kind == DesktopWidgetMicroAnimKind.BatteryFull) {
                if (effMode == VisualTactilePolicy.ModeVivid && VisualTactilePolicy.CanUseFounderFullChargeFireworks(badge, true)) {
                    MicroAnimationEngine.DrawFounderGoldFireworks(g, ring.X + ring.Width / 2f, ring.Y + ring.Height / 2f, Math.Max(8f, ring.Width * 0.65f), progress, fade);
                }
                int a = (int)Math.Round(235 * fade);
                float badgeSz = Math.Max(9f, Math.Min(12f, ring.Width * 0.45f));
                var br = new RectangleF(ring.Right - badgeSz * 0.72f, ring.Top - badgeSz * 0.22f, badgeSz, badgeSz);
                using (var bg = new SolidBrush(Color.FromArgb(a, level))) g.FillEllipse(bg, br);
                using (var cp = new Pen(Color.FromArgb(a, Color.White), 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) {
                    g.DrawLines(cp, new[] {
                        new PointF(br.X + badgeSz * 0.25f, br.Y + badgeSz * 0.52f),
                        new PointF(br.X + badgeSz * 0.44f, br.Y + badgeSz * 0.70f),
                        new PointF(br.X + badgeSz * 0.76f, br.Y + badgeSz * 0.34f)
                    });
                }
            } else {
                Color c = kind == DesktopWidgetMicroAnimKind.FirstAdapted ? accent : level;
                int a = (int)Math.Round((dark ? 190 : 165) * fade);
                float ease = MicroAnimationEngine.EaseOutCubic(progress);
                var outer = RectangleF.Inflate(ring, 1.2f + ease * 2.4f, 1.2f + ease * 2.4f);
                using (var pen = new Pen(Color.FromArgb(a, c), 1.4f)) g.DrawEllipse(pen, outer);
            }
        }

        static List<DesktopWidgetEntry> NonNullEntries(List<DesktopWidgetEntry> entries) {
            if (entries == null || entries.Count == 0) return new List<DesktopWidgetEntry>(0);
            bool hasNull = false;
            for (int i = 0; i < entries.Count; i++) {
                if (entries[i] == null) { hasNull = true; break; }
            }
            if (!hasNull) return entries;
            var filtered = new List<DesktopWidgetEntry>(entries.Count);
            for (int i = 0; i < entries.Count; i++) {
                if (entries[i] != null) filtered.Add(entries[i]);
            }
            return filtered;
        }

        static void PaintCapsule(Graphics g, SizeF size, List<DesktopWidgetEntry> entries, ThemePalette palette, bool dark, DesktopWidgetSettings cfg, int bgOpacity, bool clickThrough, bool tempUnlocked, BackdropSample backdrop, string semanticMode, DesktopWidgetMicroAnimState microAnim, long animNowMs) {
            entries = NonNullEntries(entries);
            bool drewShell = PaintSurface(g, size, Math.Max(2f, size.Height / 2f), palette, dark, bgOpacity, clickThrough, tempUnlocked, cfg, backdrop, "bar");
            if (drewShell)
                palette = ThemePalette.For(palette.StyleKey, true);
            if (size.Width < 36f || size.Height < 16f) return;
            Color inkFg, inkMuted, halo; bool useHalo;
            ResolveTransparentInk(palette, dark, cfg, bgOpacity, backdrop, out inkFg, out inkMuted, out halo, out useHalo, drewShell);
            bool lightText = inkFg.R > 128;
            var flatPal = MicroAnimPalette.For(lightText);
            if (entries.Count == 0) {
                DrawContrastLabel(g, "无设备", new RectangleF(6, 0, Math.Max(4f, size.Width - 12), size.Height), 12f, false, inkMuted, StringAlignment.Center, useHalo, halo);
                return;
            }
            float padX = 10f;
            float itemW = (size.Width - padX * 2f) / entries.Count;
            if (itemW < 12f) return;
            for (int i = 0; i < entries.Count; i++) {
                var e = entries[i];
                float x = padX + i * itemW;
                if (i > 0 && bgOpacity > 0) {
                    int sepA = (int)Math.Round((lightText ? 55 : 45) * (bgOpacity / 100f));
                    if (sepA > 0) using (var pen = new Pen(Color.FromArgb(sepA, palette.Border), 1f)) g.DrawLine(pen, x, 8f, x, Math.Max(9f, size.Height - 8f));
                }
                bool charging = e.Fresh && e.Charging;
                var sem = MicroAnimationEngine.ResolveSemantics(e.Percent, e.Fresh, charging, semanticMode, flatPal, lightText, e.WarningThreshold, e.CriticalThreshold);
                Color level = VisualDesign.HighContrast ? SystemColors.WindowText : sem.Gauge;
                float ringSize = Math.Min(VisualDesign.LargeFont ? 22f : 20f, Math.Max(6f, size.Height - 8f));
                var ring = new RectangleF(x + 4f, (size.Height - ringSize) / 2f, ringSize, ringSize);
                if (useHalo && halo.A > 0) {
                    using (var haloPen = new Pen(Color.FromArgb(Math.Max(60, halo.A / 2), halo), 3.6f)) g.DrawEllipse(haloPen, ring);
                }
                Color trackColor = useHalo ? Color.FromArgb(115, inkFg) : flatPal.Track;
                using (var trackPen = new Pen(trackColor, 2.2f)) g.DrawEllipse(trackPen, ring);
                if (e.Percent.HasValue) {
                    float sweep = 360f * Math.Max(0, Math.Min(100, e.Percent.Value)) / 100f;
                    if (sweep > 0.5f) {
                        using (var arcPen = new Pen(level, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(arcPen, ring, -90f, sweep);
                    }
                }
                DesktopWidgetMicroAnimKind evKind; float evProg;
                if (microAnim != null && microAnim.TryGet(e.Id, animNowMs, out evKind, out evProg)) {
                    DrawRingMicroOverlay(g, ring, evKind, evProg, level, palette.Accent, lightText, animNowMs);
                }
                float symSize = Math.Min(VisualDesign.LargeFont ? 11f : 10f, Math.Max(4f, ringSize * 0.5f));
                string displayKind = DeviceSettings.Current != null ? DeviceSettings.Current.ResolveDisplayKind(e.Id, e.Kind) : e.Kind;
                DrawContrastSymbol(g, ControlCenterTokens.SymbolForKind(displayKind), new RectangleF(ring.X + (ring.Width - symSize) / 2f, ring.Y + (ring.Height - symSize) / 2f, symSize, symSize), charging || sem.Low ? level : inkFg, useHalo, halo, e.Id, !e.Fresh);

                string txt = e.Percent.HasValue ? (e.Percent.Value + "%") : "--";
                float labelX = ring.Right + 3f;
                float labelW = Math.Max(12f, itemW - ringSize - 8f);
            var effMode = MicroAnimationEngine.NormalizeSemanticMode(semanticMode);
            var boltCol = VisualDesign.HighContrast ? SystemColors.WindowText : ThemePalette.Current(lightText).Charging;
            if (charging && labelW >= 24f) {
                float boltW = 8f;
                float boltH = 9.5f;
                DrawContrastSymbol(g, "bolt", new RectangleF(labelX, (size.Height - boltH) / 2f, boltW, boltH), boltCol, useHalo, halo);
                var chgPctCol = e.Percent.HasValue && effMode != "mono" ? ThemePalette.LevelColor(e.Percent.Value, lightText) : sem.Text;
                float chgFont = txt.Length >= 4 ? (VisualDesign.LargeFont ? 11.5f : 10.5f) : (VisualDesign.LargeFont ? 12.5f : 11.5f);
                DrawContrastLabel(g, txt, new RectangleF(labelX + boltW, 0, Math.Max(12f, labelW - boltW), size.Height), chgFont, true, chgPctCol, StringAlignment.Center, useHalo, halo, StringTrimming.None);
            } else {
                    float pctFont = txt.Length >= 4 ? (VisualDesign.LargeFont ? 12f : 11.2f) : (VisualDesign.LargeFont ? 13f : 12f);
                    DrawContrastLabel(g, txt, new RectangleF(labelX, 0, labelW, size.Height), pctFont, true, charging || sem.Low ? sem.Text : inkFg, StringAlignment.Center, useHalo, halo, StringTrimming.None);
                }
            }
        }

        static void PaintRings(Graphics g, SizeF size, List<DesktopWidgetEntry> entries, ThemePalette palette, bool dark, DesktopWidgetSettings cfg, int bgOpacity, bool clickThrough, bool tempUnlocked, BackdropSample backdrop, string semanticMode, DesktopWidgetMicroAnimState microAnim, long animNowMs) {
            entries = NonNullEntries(entries);
            bool drewShell = PaintSurface(g, size, 12f, palette, dark, bgOpacity, clickThrough, tempUnlocked, cfg, backdrop, "rings");
            if (drewShell)
                palette = ThemePalette.For(palette.StyleKey, true);
            if (size.Width < 28f || size.Height < 20f) return;
            Color inkFg, inkMuted, halo; bool useHalo;
            ResolveTransparentInk(palette, dark, cfg, bgOpacity, backdrop, out inkFg, out inkMuted, out halo, out useHalo, drewShell);
            bool lightText = inkFg.R > 128;
            var flatPal = MicroAnimPalette.For(lightText);
            if (entries.Count == 0) {
                DrawContrastLabel(g, "—", new RectangleF(0, 0, size.Width, size.Height), 13f, false, inkMuted, StringAlignment.Center, useHalo, halo);
                return;
            }
            float pad = 8f;
            float cell = (size.Width - pad * 2f) / entries.Count;
            float ringSize = Math.Min(size.Height - 10f, cell - 4f);
            // Guard mid-animation morph frames where width/height is temporarily narrower than ring diameter
            if (cell <= 6f || ringSize < 8f) return;
            for (int i = 0; i < entries.Count; i++) {
                var e = entries[i];
                float cx = pad + i * cell + (cell - ringSize) / 2f;
                float cy = (size.Height - ringSize) / 2f;
                var ring = new RectangleF(cx, cy, ringSize, ringSize);
                bool charging = e.Fresh && e.Charging;
                var sem = MicroAnimationEngine.ResolveSemantics(e.Percent, e.Fresh, charging, semanticMode, flatPal, lightText, e.WarningThreshold, e.CriticalThreshold);
                Color level = VisualDesign.HighContrast ? SystemColors.WindowText : sem.Gauge;
                if (useHalo && halo.A > 0) {
                    using (var haloPen = new Pen(Color.FromArgb(Math.Max(60, halo.A / 2), halo), 4.4f)) g.DrawEllipse(haloPen, ring);
                }
                Color trackColor = useHalo ? Color.FromArgb(115, inkFg) : flatPal.Track;
                using (var trackPen = new Pen(trackColor, 3f)) g.DrawEllipse(trackPen, ring);
                if (e.Percent.HasValue) {
                    float sweep = 360f * Math.Max(0, Math.Min(100, e.Percent.Value)) / 100f;
                    if (sweep > 0.5f) {
                        using (var arcPen = new Pen(level, 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(arcPen, ring, -90f, sweep);
                    }
                }
                DesktopWidgetMicroAnimKind evKind; float evProg;
                if (microAnim != null && microAnim.TryGet(e.Id, animNowMs, out evKind, out evProg)) {
                    DrawRingMicroOverlay(g, ring, evKind, evProg, level, palette.Accent, lightText, animNowMs);
                }
                string digits = e.Percent.HasValue ? e.Percent.Value.ToString() : "--";
                float ringDigitPx = digits.Length >= 3 ? (VisualDesign.LargeFont ? 10.5f : 9.5f) : (VisualDesign.LargeFont ? 12f : 10.5f);
                DrawContrastLabel(g, digits, ring, ringDigitPx, true, charging || sem.Low ? sem.Text : inkFg, StringAlignment.Center, useHalo, halo, StringTrimming.None);
                if (charging && ringSize >= 18f) {
                    float badgeSize = 11f;
                    var badge = new RectangleF(ring.Right - badgeSize + 1.5f, ring.Top - 1.5f, badgeSize, badgeSize);
                    if (bgOpacity > 0 || VisualDesign.HighContrast) {
                        Color badgeBg = VisualDesign.HighContrast ? SystemColors.Window : Color.FromArgb(Math.Max(180, (int)Math.Round(255 * bgOpacity / 100f)), flatPal.SurfaceSub);
                        using (var bb = new SolidBrush(badgeBg)) g.FillEllipse(bb, badge);
                    }
                    DrawContrastSymbol(g, "bolt", new RectangleF(badge.X + 2f, badge.Y + 1.2f, 7f, 8.5f), level, useHalo, halo);
                }
            }
        }

        static void PaintStrip(Graphics g, SizeF size, List<DesktopWidgetEntry> entries, ThemePalette palette, bool dark, DesktopWidgetSettings cfg, int bgOpacity, bool clickThrough, bool tempUnlocked, BackdropSample backdrop, string semanticMode, DesktopWidgetMicroAnimState microAnim, long animNowMs) {
            entries = NonNullEntries(entries);
            float outerRadius = Math.Min(10f, Math.Max(4f, size.Height / 2f));
            bool drewShell = PaintSurface(g, size, outerRadius, palette, dark, bgOpacity, clickThrough, tempUnlocked, cfg, backdrop, "strip");
            if (drewShell)
                palette = ThemePalette.For(palette.StyleKey, true);
            if (size.Width < 36f || size.Height < 14f) return;
            Color inkFg, inkMuted, halo; bool useHalo;
            ResolveTransparentInk(palette, dark, cfg, bgOpacity, backdrop, out inkFg, out inkMuted, out halo, out useHalo, drewShell);
            bool lightText = inkFg.R > 128;
            var flatPal = MicroAnimPalette.For(lightText);
            if (entries.Count == 0) {
                DrawContrastLabel(g, "MyFinder", new RectangleF(6, 0, Math.Max(4f, size.Width - 12), size.Height), 11f, false, inkMuted, StringAlignment.Center, useHalo, halo);
                return;
            }
            float padX = 6f;
            float padY = 3.5f;
            float gap = entries.Count == 1 ? 0f : 6f;
            float totalGap = gap * Math.Max(0, entries.Count - 1);
            float slotW = (size.Width - padX * 2f - totalGap) / entries.Count;
            float slotH = Math.Max(10f, size.Height - padY * 2f);
            if (slotW < 18f) return;

            for (int i = 0; i < entries.Count; i++) {
                var e = entries[i];
                float sx = padX + i * (slotW + gap);
                var slot = new RectangleF(sx, padY, slotW, slotH);

                if (i > 0 && bgOpacity > 0 && !VisualDesign.HighContrast) {
                    int sepA = (int)Math.Round((lightText ? 38 : 30) * (bgOpacity / 100f));
                    if (sepA > 0) using (var sp = new Pen(Color.FromArgb(sepA, palette.Border), 1f)) g.DrawLine(sp, sx - gap / 2f, padY + 2f, sx - gap / 2f, slot.Bottom - 2f);
                }

                bool charging = e.Fresh && e.Charging;
                var sem = MicroAnimationEngine.ResolveSemantics(e.Percent, e.Fresh, charging, semanticMode, flatPal, lightText, e.WarningThreshold, e.CriticalThreshold);
                Color level = VisualDesign.HighContrast ? SystemColors.Highlight : sem.Gauge;
                Color textCol = VisualDesign.HighContrast ? SystemColors.WindowText : (charging || sem.Low ? sem.Text : inkFg);
                Color iconCol = VisualDesign.HighContrast ? SystemColors.WindowText : (charging || sem.Low ? level : inkFg);

                // Pure flat layout: clean icon + tabular percentage above, crisp 3px flat indicator bar below
                float barH = 3f;
                float barPadX = entries.Count == 1 ? 4f : 2.5f;
                float barW = Math.Max(10f, slot.Width - barPadX * 2f);
                var barTrack = new RectangleF(slot.X + barPadX, slot.Bottom - barH - 0.5f, barW, barH);
                float topRowH = Math.Max(10f, barTrack.Top - slot.Y - 1.5f);

                string txt = e.Percent.HasValue ? (e.Percent.Value + "%") : "--";
                float fontPx = VisualDesign.LargeFont ? 11.5f : 10.5f;
                float iconSz = Math.Min(11f, Math.Max(8f, topRowH - 1f));
                float boltW = charging ? 7f : 0f;
                float iconX = slot.X + barPadX;
                var iconRect = new RectangleF(iconX, slot.Y + (topRowH - iconSz) / 2f, iconSz, iconSz);
                var boltRect = new RectangleF(iconRect.Right + 2f, slot.Y + (topRowH - 8f) / 2f, boltW, 8f);
                float textX = charging ? (boltRect.Right + 1.5f) : (iconRect.Right + 3f);
                var textRect = new RectangleF(textX, slot.Y - 0.5f, Math.Max(14f, slot.Right - barPadX - textX), topRowH + 1f);

                string barDisplayKind = DeviceSettings.Current != null ? DeviceSettings.Current.ResolveDisplayKind(e.Id, e.Kind) : e.Kind;
                DrawContrastSymbol(g, ControlCenterTokens.SymbolForKind(barDisplayKind), iconRect, iconCol, useHalo, halo, e.Id, !e.Fresh);
                if (charging) DrawContrastSymbol(g, "bolt", boltRect, level, useHalo, halo);
                DrawContrastLabel(g, txt, textRect, fontPx, true, textCol, StringAlignment.Far, useHalo, halo, StringTrimming.None);

                // Crisp flat rounded progress bar (zero vertical gradient, zero plastic top gloss)
                Color trackColor = VisualDesign.HighContrast
                    ? SystemColors.ControlDark
                    : (useHalo ? Color.FromArgb(100, inkFg) : flatPal.Track);
                CompactRenderer.Fill(g, barTrack, trackColor, barH / 2f);

                int pctVal = e.Percent.HasValue ? Math.Max(0, Math.Min(100, e.Percent.Value)) : 0;
                float fillW = e.Percent.HasValue ? (barTrack.Width * pctVal / 100f) : 0f;
                if (e.Percent.HasValue && pctVal > 0 && fillW < barH) fillW = barH;
                if (fillW > 0.5f) {
                    var fillRect = new RectangleF(barTrack.X, barTrack.Y, fillW, barTrack.Height);
                    CompactRenderer.Fill(g, fillRect, level, barH / 2f);
                    DesktopWidgetMicroAnimKind evKind; float evProg;
                    if (!VisualDesign.HighContrast && microAnim != null && microAnim.TryGet(e.Id, animNowMs, out evKind, out evProg) && evKind == DesktopWidgetMicroAnimKind.ChargingStarted) {
                        float glintW = Math.Max(8f, fillW * 0.32f);
                        float gx = barTrack.X - glintW + (fillW + glintW * 2f) * evProg;
                        int ga = (int)Math.Round(135 * Math.Sin(Math.PI * evProg));
                        if (ga > 4) {
                            var stClip = g.Save();
                            try {
                                using (var bp = VisualDesign.RoundRect(fillRect.X, fillRect.Y, fillRect.Width, fillRect.Height, barH / 2f)) {
                                    g.SetClip(bp, CombineMode.Intersect);
                                    using (var gb = new SolidBrush(Color.FromArgb(ga, Color.White))) g.FillRectangle(gb, gx, barTrack.Y, glintW, barTrack.Height);
                                }
                            } finally { g.Restore(stClip); }
                        }
                    }
                }

                DesktopWidgetMicroAnimKind slotEvKind; float slotEvProg;
                if (!VisualDesign.HighContrast && microAnim != null && microAnim.TryGet(e.Id, animNowMs, out slotEvKind, out slotEvProg) && slotEvKind != DesktopWidgetMicroAnimKind.ChargingStarted) {
                    int ra = (int)Math.Round(175 * Math.Sin(Math.PI * slotEvProg));
                    if (ra > 4) {
                        Color rc = slotEvKind == DesktopWidgetMicroAnimKind.FirstAdapted ? palette.Accent : level;
                        using (var sp = VisualDesign.RoundRect(slot.X, slot.Y, slot.Width, slot.Height, 6f))
                        using (var rp = new Pen(Color.FromArgb(ra, rc), 1.25f)) g.DrawPath(rp, sp);
                    }
                }
            }
        }

        static void PaintExpanded(Graphics g, SizeF size, List<DesktopWidgetEntry> entries, DesktopWidgetAudioState audio, ThemePalette palette, bool dark, DesktopWidgetExpandedHit hoverHit, int bgOpacity, DesktopWidgetSettings cfg, BackdropSample backdrop, string semanticMode, DesktopWidgetMicroAnimState microAnim, long animNowMs, float micMutePressSink = 0f) {
            PaintSurface(g, size, 12f, palette, dark, bgOpacity, false, false, cfg, backdrop);
            if (size.Width < 140f || size.Height < 64f) return;
            var layout = DesktopWidgetExpandedLayout.Build(entries, audio, VisualDesign.LargeFont);
            int headerH = (int)layout.HeaderRect.Height;
            int baseRowH = VisualDesign.LargeFont ? 50 : 44;
            var flatPal = MicroAnimPalette.For(dark);
            string flatStyle = DeviceSettings.Current != null ? MicroAnimationEngine.NormalizeStyle(DeviceSettings.Current.TaskbarOverlayStyle) : "native";

            CompactRenderer.DrawLabel(g, "外设电量", new RectangleF(14, 6, Math.Max(20f, size.Width - 80), headerH - 4), 13f, true, palette.Foreground, StringAlignment.Near);
            CompactRenderer.DrawLabel(g, "点击收起", new RectangleF(Math.Max(14f, size.Width - 78), 6, 66, headerH - 4), 11f, false, palette.Muted, StringAlignment.Far);

            if (entries == null || entries.Count == 0) {
                CompactRenderer.DrawLabel(g, "暂未检测到兼容设备", new RectangleF(14, headerH + 2f, Math.Max(20f, size.Width - 28), baseRowH), 12.5f, false, palette.Muted, StringAlignment.Center);
            } else {
                for (int i = 0; i < entries.Count && i < layout.RowRects.Count; i++) {
                    var e = entries[i];
                    if (e == null) continue;
                    var rowRect = layout.RowRects[i];
                    bool rowHovered = hoverHit.Kind == DesktopWidgetExpandedHitKind.DeviceRow && hoverHit.RowIndex == i;
                    if (rowHovered && !VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, rowRect, palette.RaisedSurface, 8f);
                    }
                    bool charging = e.Fresh && e.Charging;
                    var sem = MicroAnimationEngine.ResolveSemantics(e.Percent, e.Fresh, charging, semanticMode, flatPal, dark, e.WarningThreshold, e.CriticalThreshold);
                    bool useTrueLevel = charging && e.Percent.HasValue && !VisualDesign.HighContrast && MicroAnimationEngine.NormalizeSemanticMode(semanticMode) != "mono";
                    Color boltColor = VisualDesign.HighContrast ? SystemColors.WindowText : ThemePalette.Current(dark).Charging;
                    Color level = VisualDesign.HighContrast ? SystemColors.WindowText : (useTrueLevel ? ThemePalette.LevelColor(e.Percent.Value, dark) : sem.Gauge);
                    Color pctColor = VisualDesign.HighContrast ? SystemColors.WindowText : (useTrueLevel ? ThemePalette.LevelColor(e.Percent.Value, dark) : sem.Text);
                    DesktopWidgetMicroAnimKind evKind = DesktopWidgetMicroAnimKind.None; float evProg = 0f;
                    bool hasMicroEv = microAnim != null && microAnim.TryGet(e.Id, animNowMs, out evKind, out evProg);
                    var tile = new RectangleF(rowRect.X + 6, rowRect.Y + (baseRowH - 2 - 28) / 2f, 28, 28);
                    CompactRenderer.Fill(g, tile, charging && !VisualDesign.HighContrast ? ThemePalette.Blend(palette.RaisedSurface, boltColor, dark ? 24 : 16) : palette.RaisedSurface, 7f);
                    if (hasMicroEv && !VisualDesign.HighContrast) {
                        int ma = (int)Math.Round(195 * Math.Sin(Math.PI * evProg));
                        if (ma > 4) {
                            Color mc = evKind == DesktopWidgetMicroAnimKind.FirstAdapted ? palette.Accent : boltColor;
                            using (var tp = VisualDesign.RoundRect(tile.X, tile.Y, tile.Width, tile.Height, 7f))
                            using (var pen = new Pen(Color.FromArgb(ma, mc), 1.4f)) g.DrawPath(pen, tp);
                        }
                    }
                    CompactRenderer.DrawDeviceIcon(g, e.Id, ControlCenterTokens.SymbolForKind(e.Kind), new RectangleF(tile.X + 6, tile.Y + 6, 16, 16), charging ? boltColor : (sem.Low ? level : palette.Foreground), !e.Fresh, true);
                    if (hasMicroEv && evKind == DesktopWidgetMicroAnimKind.BatteryFull && !VisualDesign.HighContrast) {
                        DrawRingMicroOverlay(g, tile, evKind, evProg, boltColor, palette.Accent, dark, animNowMs);
                    }

                    float nameW = Math.Max(16f, rowRect.Width - (charging ? 114 : 104));
                    bool largeRow = VisualDesign.LargeFont;
                    float nameFontPx = largeRow ? 13.5f : 12.5f;
                    float subFontPx = largeRow ? 11.5f : 10.5f;
                    float nameY = rowRect.Y + (largeRow ? 6f : 5f);
                    float nameH = largeRow ? 20f : 18f;
                    float subY = rowRect.Y + (largeRow ? 26f : 23f);
                    float subH = largeRow ? 18f : 16f;
                    CompactRenderer.DrawLabel(g, e.Name, new RectangleF(tile.Right + 8, nameY, nameW, nameH), nameFontPx, true, palette.Foreground, StringAlignment.Near);
                    CompactRenderer.DrawLabel(g, e.Subtitle ?? "", new RectangleF(tile.Right + 8, subY, nameW, subH), subFontPx, charging, charging ? boltColor : palette.Muted, StringAlignment.Near);

                    string pct = e.Percent.HasValue ? e.Percent.Value + "%" : "—";
                    float pctY = rowRect.Y + (largeRow ? 6f : 5f);
                    float pctH = largeRow ? 21f : 19f;
                    if (charging) {
                        float pctW = pct.Length >= 4 ? (largeRow ? 42f : 38f) : (pct.Length == 3 ? (largeRow ? 34f : 31f) : (largeRow ? 26f : 23f));
                        MicroAnimationEngine.DrawFlatBolt(g, rowRect.Right - 8 - pctW - 5.5f, rowRect.Y + (largeRow ? 16.5f : 14f), 9.5f, boltColor);
                    }
                    if (flatStyle == "matrix") {
                        MicroAnimationEngine.DrawMonospaceLabel(g, pct, new RectangleF(rowRect.Right - 64, pctY, 56, pctH), largeRow ? 14.5f : 13.5f, true, pctColor, StringAlignment.Far);
                    } else {
                        CompactRenderer.DrawLabel(g, pct, new RectangleF(rowRect.Right - 64, pctY, 56, pctH), largeRow ? 15f : 14f, true, pctColor, StringAlignment.Far);
                    }
                    var bar = new RectangleF(rowRect.Right - 54, rowRect.Y + (largeRow ? 32.5f : 29f), 46, flatStyle == "matrix" ? 4f : 2.5f);
                    if (flatStyle == "matrix") {
                        bool flowTicks = charging && hasMicroEv && evKind == DesktopWidgetMicroAnimKind.ChargingStarted;
                        MicroAnimationEngine.DrawPrecisionTicks(g, bar.X, bar.Y, bar.Width, bar.Height, e.Percent ?? 0, 8, level, flatPal.Track, flowTicks, animNowMs, 1f);
                    } else {
                        CompactRenderer.Fill(g, bar, palette.Track, 1.25f);
                        if (e.Percent.HasValue) {
                            float fw = bar.Width * Math.Max(0, Math.Min(100, e.Percent.Value)) / 100f;
                            if (fw > 0) CompactRenderer.Fill(g, new RectangleF(bar.X, bar.Y, fw, bar.Height), level, 1.25f);
                        }
                    }

                    // Inline DPI quick-switch pills for writable mice
                    var dpiRects = i < layout.RowDpiRects.Count ? layout.RowDpiRects[i] : null;
                    if (dpiRects != null && e.DpiStages != null) {
                        float dpiFont = VisualDesign.LargeFont ? 12f : 11f;
                        int highlightedIdx = e.PendingDpiIndex.HasValue ? e.PendingDpiIndex.Value : e.ActiveDpiIndex;
                        for (int s = 0; s < dpiRects.Length && s < e.DpiStages.Length; s++) {
                            var pr = dpiRects[s];
                            bool active = s == highlightedIdx;
                            bool hovered = hoverHit.Kind == DesktopWidgetExpandedHitKind.DpiStage && hoverHit.RowIndex == i && hoverHit.StageIndex == s;
                            Color pillBg = active
                                ? (VisualDesign.HighContrast ? palette.Selected : Color.FromArgb(dark ? 54 : 34, palette.Accent))
                                : (hovered ? palette.RaisedSurface : palette.Track);
                            Color pillBorder = active
                                ? palette.Accent
                                : (hovered ? Color.FromArgb(dark ? 150 : 120, palette.Accent) : Color.FromArgb(dark ? 65 : 55, palette.Border));
                            Color pillFg = active
                                ? (VisualDesign.HighContrast ? palette.SelectedForeground : palette.Accent)
                                : (hovered ? palette.Foreground : palette.Muted);
                            CompactRenderer.Fill(g, pr, pillBg, 5.5f);
                            using (var path = VisualDesign.RoundRect(pr.X, pr.Y, pr.Width, pr.Height, 5.5f))
                            using (var pen = new Pen(pillBorder, active ? 1.2f : 1f)) g.DrawPath(pen, path);
                            string dpiText = e.DpiStages[s].ToString(System.Globalization.CultureInfo.InvariantCulture);
                            float pillFont = (dpiText.Length >= 5 || pr.Width < 46f) ? Math.Max(10f, dpiFont - 1f) : dpiFont;
                            CompactRenderer.DrawLabel(g, dpiText, pr, pillFont, active, pillFg, StringAlignment.Center);
                        }
                    }
                }
            }

            // Compact default audio output & mic mute bar
            if (layout.HasAudioBar && audio != null) {
                using (var sepPen = new Pen(Color.FromArgb(dark ? 65 : 55, palette.Border), 1f)) {
                    g.DrawLine(sepPen, 12, layout.AudioBarRect.Top - 2f, Math.Max(13f, size.Width - 12), layout.AudioBarRect.Top - 2f);
                }
                string effectiveOut = !String.IsNullOrEmpty(audio.PendingOutput) ? audio.PendingOutput : audio.ActiveOutput;
                PaintAudioPill(g, layout.AudioSpeakerRect, "扬声器", effectiveOut == "speaker", audio.SpeakerAvailable, hoverHit.Kind == DesktopWidgetExpandedHitKind.AudioSpeaker, palette, dark);
                PaintAudioPill(g, layout.AudioHeadsetRect, "耳机", effectiveOut == "headset", audio.HeadsetAvailable, hoverHit.Kind == DesktopWidgetExpandedHitKind.AudioHeadset, palette, dark);
                if (!layout.MicMuteRect.IsEmpty && audio.MicrophoneAvailable) {
                    bool muted = audio.MicrophoneMuted == true;
                    bool micHovered = hoverHit.Kind == DesktopWidgetExpandedHitKind.MicMute;
                    float sinkPx = Math.Max(0f, Math.Min(2.0f, micMutePressSink));
                    var micWell = layout.MicMuteRect;
                    var micCap = new RectangleF(micWell.X, micWell.Y + sinkPx, micWell.Width, Math.Max(8f, micWell.Height - sinkPx * 0.35f));
                    Color lowRed = ThemePalette.LevelColor(5, dark);
                    Color micBg = muted
                        ? (VisualDesign.HighContrast ? palette.Selected : Color.FromArgb(dark ? 54 : 34, lowRed))
                        : (micHovered ? palette.RaisedSurface : palette.Track);
                    if (!VisualDesign.HighContrast && sinkPx > 0.1f) {
                        CompactRenderer.Fill(g, micWell, Color.FromArgb(dark ? 90 : 42, Color.Black), 6f);
                        micBg = ThemePalette.Blend(micBg, Color.Black, (int)Math.Round(16 * (sinkPx / 2.0f)));
                    }
                    Color micBorder = muted ? lowRed : (micHovered ? palette.Accent : Color.FromArgb(dark ? 65 : 55, palette.Border));
                    Color micFg = muted ? (VisualDesign.HighContrast ? palette.SelectedForeground : lowRed) : (micHovered ? palette.Foreground : palette.Muted);
                    CompactRenderer.Fill(g, micCap, micBg, 6f);
                    using (var path = VisualDesign.RoundRect(micCap.X, micCap.Y, micCap.Width, micCap.Height, 6f))
                    using (var pen = new Pen(micBorder, 1f)) g.DrawPath(pen, path);
                    CompactRenderer.DrawLabel(g, muted ? "静" : "麦", micCap, VisualDesign.LargeFont ? 11.5f : 10.5f, muted, micFg, StringAlignment.Center);
                }
                if (!layout.AudioMixerRect.IsEmpty) {
                    bool mixerHovered = hoverHit.Kind == DesktopWidgetExpandedHitKind.AudioMixer;
                    Color mixerBg = mixerHovered ? palette.RaisedSurface : palette.Track;
                    Color mixerBorder = mixerHovered ? palette.Accent : Color.FromArgb(dark ? 65 : 55, palette.Border);
                    Color mixerFg = mixerHovered ? palette.Foreground : palette.Muted;
                    CompactRenderer.Fill(g, layout.AudioMixerRect, mixerBg, 6f);
                    using (var path = VisualDesign.RoundRect(layout.AudioMixerRect.X, layout.AudioMixerRect.Y, layout.AudioMixerRect.Width, layout.AudioMixerRect.Height, 6f))
                    using (var pen = new Pen(mixerBorder, 1f)) g.DrawPath(pen, path);
                    CompactRenderer.DrawSymbol(g, "mixer", VisualDesign.CenteredRect(layout.AudioMixerRect, 13f, 13f), mixerFg);
                }
            }

            float footY = layout.FooterDividerY;
            using (var pen = new Pen(palette.Border, 1f)) g.DrawLine(pen, 12, footY, Math.Max(13f, size.Width - 12), footY);
            Color footerInk = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(235, palette.Foreground);
            if (hoverHit.Kind == DesktopWidgetExpandedHitKind.Refresh && !VisualDesign.HighContrast) {
                CompactRenderer.Fill(g, RectangleF.Inflate(layout.RefreshRect, -2f, -3f), palette.RaisedSurface, 6f);
            } else if (hoverHit.Kind == DesktopWidgetExpandedHitKind.ControlCenter && !VisualDesign.HighContrast) {
                CompactRenderer.Fill(g, RectangleF.Inflate(layout.ControlCenterRect, -2f, -3f), palette.RaisedSurface, 6f);
            }
            CompactRenderer.DrawLabel(g, "刷新", layout.RefreshRect, 11.5f, false, footerInk, StringAlignment.Center);
            CompactRenderer.DrawLabel(g, "控制中心", layout.ControlCenterRect, 11.5f, false, footerInk, StringAlignment.Center);
            using (var midPen = new Pen(VisualDesign.HighContrast ? palette.Border : Color.FromArgb(dark ? 70 : 60, palette.Border), 1f)) {
                float midX = layout.RefreshRect.Right;
                g.DrawLine(midPen, midX, footY + 8f, midX, layout.RefreshRect.Bottom - 6f);
            }
        }

        static void PaintAudioPill(Graphics g, RectangleF rect, string label, bool active, bool available, bool hovered, ThemePalette palette, bool dark) {
            Color bg = !available
                ? Color.FromArgb(dark ? 32 : 24, palette.Track)
                : active
                    ? (VisualDesign.HighContrast ? palette.Selected : Color.FromArgb(dark ? 52 : 30, palette.Accent))
                    : (hovered ? palette.RaisedSurface : palette.Track);
            Color border = !available
                ? Color.FromArgb(dark ? 38 : 30, palette.Border)
                : active
                    ? palette.Accent
                    : (hovered ? Color.FromArgb(dark ? 140 : 110, palette.Accent) : Color.FromArgb(dark ? 65 : 55, palette.Border));
            Color fg = !available
                ? Color.FromArgb(120, palette.Muted)
                : active
                    ? (VisualDesign.HighContrast ? palette.SelectedForeground : palette.Accent)
                    : (hovered ? palette.Foreground : palette.Muted);
            CompactRenderer.Fill(g, rect, bg, 6f);
            using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 6f))
            using (var pen = new Pen(border, active ? 1.2f : 1f)) g.DrawPath(pen, path);
            CompactRenderer.DrawLabel(g, label, rect, VisualDesign.LargeFont ? 11.5f : 10.5f, active, fg, StringAlignment.Center);
        }
    }

    internal sealed class DesktopWidgetForm : Form {
        const int GWL_EXSTYLE = -20;
        const long WS_EX_TRANSPARENT = 0x00000020L;
        const int VK_CONTROL = 0x11;
        const int VK_LMENU = 0xA4;
        const int VK_RMENU = 0xA5;
        const int WM_CANCELMODE = 0x001F;
        const int WM_NCHITTEST = 0x0084;
        const int HTTRANSPARENT = -1;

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

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern short GetAsyncKeyState(int vKey);

        static class ExpandedFocusNative {
            [DllImport("user32.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            internal static extern IntPtr GetForegroundWindow();
        }

        const int VK_LBUTTON = 0x01;
        const int VK_RBUTTON = 0x02;
        const int VK_ESCAPE = 0x1B;

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        const uint SWP_NOSIZE = 0x0001;
        const uint SWP_NOMOVE = 0x0002;
        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_FRAMECHANGED = 0x0020;
        const int WM_SETTINGCHANGE = 0x001A;
        const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
        const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        const int OBJID_WINDOW = 0;
        const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        static readonly int[] StartupSettleIntervalsMs = new int[] { 2000, 5000, 10000 };

        delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        static IntPtr GetWindowLongPtrCompat(IntPtr hWnd, int nIndex) {
            return IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));
        }

        static IntPtr SetWindowLongPtrCompat(IntPtr hWnd, int nIndex, IntPtr dwNewLong) {
            return IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
        }

        static bool IsCtrlAltHeld() {
            // Require Left Alt and exclude Right Alt (AltGr) so AltGr typing never accidentally unlocks click-through.
            return (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
                && (GetAsyncKeyState(VK_LMENU) & 0x8000) != 0
                && (GetAsyncKeyState(VK_RMENU) & 0x8000) == 0;
        }

        readonly TrayContext owner;
        readonly LayeredSurface surface = new LayeredSurface();
        readonly Timer watchTimer = new Timer { Interval = 650 };
        readonly Timer displayEventTimer = new Timer { Interval = 120 };
        readonly Timer hoverWatchTimer = new Timer { Interval = 100 };
        readonly WinEventDelegate displayWinEventProc;
        IntPtr foregroundHookHandle;
        IntPtr moveSizeHookHandle;
        IntPtr locationHookHandle;
        object animMotionHandle;
        readonly Stopwatch animClock = new Stopwatch();
        object microAnimMotionHandle;
        readonly Timer backdropSettleTimer = new Timer { Interval = BackdropSampleDebouncer.DefaultDebounceMs + 20 };
        readonly Timer startupSettleTimer = new Timer { Interval = StartupSettleIntervalsMs[0] };
        readonly Stopwatch microAnimClock = Stopwatch.StartNew();
        readonly DesktopWidgetMicroAnimState microAnim = new DesktopWidgetMicroAnimState();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly ToolTip widgetTip = new ToolTip { InitialDelay = 350, ReshowDelay = 120, AutoPopDelay = 2500, ShowAlways = true };
        string lastWidgetTip;
        int startupSettleStep;

        bool expanded, hovered, dragging, dragMoved, disposed;
        bool sceneSuppressed;
        IntPtr expandedInitialForeground;
        bool expandedSawMouseReleased;
        bool expandedSawEscReleased;
        ExpandedDismissMessageFilter expandedFilter;
        bool isFullscreenFrozen;
        readonly SpringChannel micMutePressDepth = new SpringChannel(0f, SpringParams.BraunDetent);
        bool autoHiddenOnEdge;
        bool effectiveClickThrough;
        bool tempUnlockActive;
        bool hasCommittedFrame;
        DateTime lastCursorInsideUtc = DateTime.UtcNow;
        WidgetVisibilityMode visibilityMode = WidgetVisibilityMode.Normal;
        bool compactedByMaximized;
        bool refreshing;
        bool backdropDirty;
        string lastAppliedSurfaceMode;
        Point dragStartCursor, dragStartLocation, dragPhysicalLocation;
        int dragGrabOffsetX, dragGrabOffsetY;
        float dragGrabDpiScale = 1f;
        Size logicalSize;
        Rectangle currentPhysicalBounds;
        Point currentPhysicalPos;
        byte currentAlpha = 255;
        float currentDpiScale = 1f;
        DesktopWidgetExpandedHit hoverHit = DesktopWidgetExpandedHit.Empty;
        string lastRenderSignature;
        readonly BackdropSampleDebouncer backdropDebouncer = new BackdropSampleDebouncer();
        BackdropSample currentBackdrop;
        Point lastBackdropPos;
        List<DesktopWidgetEntry> cachedEntries = new List<DesktopWidgetEntry>();
        DesktopWidgetAudioState cachedAudio = new DesktopWidgetAudioState();

        // Spring animation state
        bool animating;
        Point animStartPos, animTargetPos;
        Size animStartLogicalSize, animTargetLogicalSize;
        byte animStartAlpha = 255, animTargetAlpha = 255;
        int animDurationMs = 260;
        bool animBouncy = true;
        double animOvershoot = 1.45;
        bool animTargetHiddenTab;
        bool animTargetExpanded;
        bool animTargetStripMode;
        Rectangle animWorkArea;

        internal DesktopWidgetForm(TrayContext owner) {
            this.owner = owner;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = false;
            TopMost = DeviceSettings.Current.DesktopWidget.TopMost;
            Cursor = Cursors.SizeAll;
            Name = "MyFinderDesktopWidgetForm";

            BuildContextMenu();
            displayWinEventProc = HandleDisplayWinEvent;
            watchTimer.Tick += delegate { EvaluateDisplayState(); };
            displayEventTimer.Tick += delegate {
                displayEventTimer.Stop();
                if (!disposed && !IsDisposed && !dragging) EvaluateDisplayState();
            };
            hoverWatchTimer.Tick += delegate {
                EvaluateClickThroughTick(IsCtrlAltHeld() && IsPointNearWidget(Cursor.Position, 10));
                EvaluateExpandedDismissTick();
                EvaluateEdgeAutoHideTick(Cursor.Position, DateTime.UtcNow);
            };
            backdropSettleTimer.Tick += delegate {
                backdropSettleTimer.Stop();
                if (!disposed && !IsDisposed && Visible && !dragging && !animating) {
                    RenderNow(false);
                }
            };
            startupSettleTimer.Tick += delegate {
                startupSettleTimer.Stop();
                if (disposed || IsDisposed) return;
                if (Visible && !dragging) {
                    Style.InvalidateTheme();
                    InvalidateBackdrop();
                    RefreshFromSettingsOrData(true);
                }
                startupSettleStep++;
                if (!disposed && !IsDisposed && startupSettleStep < StartupSettleIntervalsMs.Length) {
                    startupSettleTimer.Interval = StartupSettleIntervalsMs[startupSettleStep];
                    startupSettleTimer.Start();
                }
            };
            menu.Closed += delegate {
                lastCursorInsideUtc = DateTime.UtcNow;
                hovered = IsPointNearWidget(Cursor.Position, 8);
                SyncClickThroughStyle();
                SyncHoverWatch();
            };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                var w = DeviceSettings.Current.DesktopWidget;
                if (w != null && w.TopMost) cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
                if (w != null && w.ClickThrough) cp.ExStyle |= 0x00000020; // WS_EX_TRANSPARENT
                return cp;
            }
        }

        internal bool IsExpanded { get { return expanded; } }
        internal bool IsWatchTimerRunningForTest { get { return watchTimer.Enabled; } }
        internal bool IsHoverWatchTimerRunningForTest { get { return hoverWatchTimer.Enabled; } }
        internal bool HasDisplayEventHookForTest { get { return foregroundHookHandle != IntPtr.Zero; } }
        internal bool IsIdleStoppedForTest {
            get {
                return !watchTimer.Enabled
                    && !hoverWatchTimer.Enabled
                    && animMotionHandle == null
                    && microAnimMotionHandle == null;
            }
        }

        void InstallDisplayWinEventHooks() {
            if (disposed || IsDisposed || !IsHandleCreated) return;
            if (foregroundHookHandle == IntPtr.Zero) {
                try {
                    foregroundHookHandle = SetWinEventHook(
                        EVENT_SYSTEM_FOREGROUND,
                        EVENT_SYSTEM_FOREGROUND,
                        IntPtr.Zero,
                        displayWinEventProc,
                        0,
                        0,
                        WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("desktop_widget", "fg_hook_err:" + ex.GetType().Name);
                }
            }
            if (moveSizeHookHandle == IntPtr.Zero) {
                try {
                    moveSizeHookHandle = SetWinEventHook(
                        EVENT_SYSTEM_MOVESIZEEND,
                        EVENT_SYSTEM_MOVESIZEEND,
                        IntPtr.Zero,
                        displayWinEventProc,
                        0,
                        0,
                        WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("desktop_widget", "ms_hook_err:" + ex.GetType().Name);
                }
            }
            if (locationHookHandle == IntPtr.Zero) {
                try {
                    locationHookHandle = SetWinEventHook(
                        EVENT_OBJECT_LOCATIONCHANGE,
                        EVENT_OBJECT_LOCATIONCHANGE,
                        IntPtr.Zero,
                        displayWinEventProc,
                        0,
                        0,
                        WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("desktop_widget", "loc_hook_err:" + ex.GetType().Name);
                }
            }
        }

        void UninstallDisplayWinEventHooks() {
            IntPtr h1 = foregroundHookHandle; foregroundHookHandle = IntPtr.Zero;
            if (h1 != IntPtr.Zero) { try { UnhookWinEvent(h1); } catch (Exception ex) { SafeDiagnostic.Transition("desktop_widget", "unhook_fg_err:" + ex.GetType().Name); } }
            IntPtr h2 = moveSizeHookHandle; moveSizeHookHandle = IntPtr.Zero;
            if (h2 != IntPtr.Zero) { try { UnhookWinEvent(h2); } catch (Exception ex) { SafeDiagnostic.Transition("desktop_widget", "unhook_ms_err:" + ex.GetType().Name); } }
            IntPtr h3 = locationHookHandle; locationHookHandle = IntPtr.Zero;
            if (h3 != IntPtr.Zero) { try { UnhookWinEvent(h3); } catch (Exception ex) { SafeDiagnostic.Transition("desktop_widget", "unhook_loc_err:" + ex.GetType().Name); } }
        }

        void HandleDisplayWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime) {
            if (disposed || IsDisposed || dragging || sceneSuppressed) return;
            if (eventType == EVENT_OBJECT_LOCATIONCHANGE) {
                if (idObject != OBJID_WINDOW || hwnd == IntPtr.Zero || hwnd != ExpandedFocusNative.GetForegroundWindow()) return;
            }
            if (!displayEventTimer.Enabled) {
                displayEventTimer.Start();
            }
        }

        // Event-driven display watch: stop the 650ms polling timer whenever native WinEvent hooks are active
        // so idle desktop widgets consume strictly 0% CPU. Fall back to watchTimer only if hooks fail.
        void SyncDisplayWatch() {
            if (disposed || IsDisposed || sceneSuppressed) {
                if (watchTimer.Enabled) watchTimer.Stop();
                if (displayEventTimer.Enabled) displayEventTimer.Stop();
                return;
            }
            bool needFallbackPoll = foregroundHookHandle == IntPtr.Zero;
            if (needFallbackPoll) {
                if (!watchTimer.Enabled) watchTimer.Start();
            } else {
                if (watchTimer.Enabled) watchTimer.Stop();
            }
        }

        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);
            InstallDisplayWinEventHooks();
            SyncDisplayWatch();
        }

        protected override void OnHandleDestroyed(EventArgs e) {
            if (watchTimer.Enabled) watchTimer.Stop();
            if (displayEventTimer.Enabled) displayEventTimer.Stop();
            if (hoverWatchTimer.Enabled) hoverWatchTimer.Stop();
            UninstallDisplayWinEventHooks();
            base.OnHandleDestroyed(e);
        }
        internal bool IsAutoHiddenOnEdge { get { return autoHiddenOnEdge; } }
        internal bool IsClickThroughActive { get { return effectiveClickThrough; } }
        internal bool IsTempUnlocked { get { return tempUnlockActive; } }
        internal bool IsAnimating { get { return animating; } }
        internal WidgetVisibilityMode CurrentVisibilityMode { get { return visibilityMode; } }
        internal Size LogicalSize { get { return logicalSize; } }

        internal void SyncClickThroughStyle() {
            if (disposed || IsDisposed || !IsHandleCreated) return;
            var cfg = DeviceSettings.Current.DesktopWidget;
            bool configured = cfg != null && cfg.ClickThrough;
            if (!configured) tempUnlockActive = false;
            bool next = DesktopWidgetClickThroughPolicy.ResolveEffectiveClickThrough(configured, expanded, dragging, menu.Visible, tempUnlockActive);
            long currentStyle = GetWindowLongPtrCompat(Handle, GWL_EXSTYLE).ToInt64();
            bool hasNativeBit = (currentStyle & WS_EX_TRANSPARENT) != 0;
            if (hasNativeBit != next) {
                long updatedStyle = next ? (currentStyle | WS_EX_TRANSPARENT) : (currentStyle & ~WS_EX_TRANSPARENT);
                SetWindowLongPtrCompat(Handle, GWL_EXSTYLE, new IntPtr(updatedStyle));
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
            effectiveClickThrough = next;
        }

        internal void EvaluateClickThroughTick(bool ctrlAltNearWidget) {
            if (disposed || IsDisposed) return;
            var cfg = DeviceSettings.Current.DesktopWidget;
            if (cfg == null || !cfg.ClickThrough) {
                if (tempUnlockActive || effectiveClickThrough) {
                    tempUnlockActive = false;
                    SyncClickThroughStyle();
                    RenderNow(false);
                }
                return;
            }
            bool nextTemp = ctrlAltNearWidget || dragging || menu.Visible;
            if (nextTemp != tempUnlockActive) {
                tempUnlockActive = nextTemp;
                SyncClickThroughStyle();
                RenderNow(false);
            } else {
                SyncClickThroughStyle();
            }
        }

        bool IsPointNearWidget(Point screenPoint, int inflatePx) {
            if (currentPhysicalBounds.IsEmpty) return false;
            var hit = Rectangle.Inflate(currentPhysicalBounds, inflatePx, inflatePx);
            return hit.Contains(screenPoint);
        }

        sealed class ExpandedDismissMessageFilter : IMessageFilter {
            readonly DesktopWidgetForm host;
            internal ExpandedDismissMessageFilter(DesktopWidgetForm host) { this.host = host; }
            public bool PreFilterMessage(ref Message m) {
                if (host == null || host.disposed || host.IsDisposed || !host.expanded || host.dragging || host.menu.Visible) return false;
                if (m.Msg == 0x0100 && ((int)(m.WParam.ToInt64() & 0xFFFF)) == VK_ESCAPE) {
                    host.CollapseExpanded();
                    return true;
                }
                if ((m.Msg == 0x0201 || m.Msg == 0x0204 || m.Msg == 0x00A1 || m.Msg == 0x00A4) && (!host.IsHandleCreated || m.HWnd != host.Handle)) {
                    if (!host.IsPointNearWidget(Cursor.Position, 2)) {
                        host.CollapseExpanded();
                    }
                }
                return false;
            }
        }

        void EnsureExpandedFilter(bool active) {
            if (active && !disposed && !IsDisposed) {
                if (expandedFilter == null) {
                    expandedFilter = new ExpandedDismissMessageFilter(this);
                    try { Application.AddMessageFilter(expandedFilter); }
                    catch (Exception ex) { SafeDiagnostic.Transition("desktop_widget", "add_filter:" + ex.GetType().Name); }
                }
            } else if (expandedFilter != null) {
                try { Application.RemoveMessageFilter(expandedFilter); }
                catch (Exception ex) { SafeDiagnostic.Transition("desktop_widget", "rem_filter:" + ex.GetType().Name); }
                expandedFilter = null;
            }
        }

        void BeginExpandedWatch() {
            expandedInitialForeground = ExpandedFocusNative.GetForegroundWindow();
            bool mouseDown = ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0) || ((GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0);
            expandedSawMouseReleased = !mouseDown;
            expandedSawEscReleased = (GetAsyncKeyState(VK_ESCAPE) & 0x8000) == 0;
            EnsureExpandedFilter(true);
            SyncHoverWatch();
        }

        void EvaluateExpandedDismissTick() {
            if (disposed || IsDisposed || !expanded || dragging || menu.Visible) return;
            bool escDown = (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0;
            if (!escDown) expandedSawEscReleased = true;
            else if (expandedSawEscReleased) {
                CollapseExpanded();
                return;
            }
            bool mouseDown = ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0) || ((GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0);
            if (!mouseDown) {
                expandedSawMouseReleased = true;
            } else if (expandedSawMouseReleased && !IsPointNearWidget(Cursor.Position, 4)) {
                CollapseExpanded();
                return;
            }
            IntPtr curFg = ExpandedFocusNative.GetForegroundWindow();
            if (curFg != IntPtr.Zero && (!IsHandleCreated || curFg != Handle)) {
                if (expandedInitialForeground == IntPtr.Zero) {
                    expandedInitialForeground = curFg;
                } else if (curFg != expandedInitialForeground) {
                    CollapseExpanded();
                }
            }
        }

        internal void SetSceneSuppressed(bool suppressed) {
            sceneSuppressed = suppressed;
            if (suppressed) {
                EnsureExpandedFilter(false);
                expanded = false;
                hoverHit = DesktopWidgetExpandedHit.Empty;
                StopAnimation();
                StopMicroAnimation();
                if (Visible) Hide();
                SyncHoverWatch();
            }
        }

        void SyncHoverWatch() {
            if (disposed || IsDisposed) return;
            if (sceneSuppressed) {
                if (hoverWatchTimer.Enabled) hoverWatchTimer.Stop();
                SyncDisplayWatch();
                return;
            }
            var cfg = DeviceSettings.Current.DesktopWidget;
            bool shouldWatchEdge = cfg != null && cfg.AutoHideOnEdge && !cfg.ClickThrough && DesktopWidgetGeometry.NormalizeEdge(cfg.DockEdge) != "none" && !autoHiddenOnEdge && !dragging;
            bool shouldWatchClickThrough = cfg != null && cfg.ClickThrough && !dragging;
            bool shouldWatchExpanded = expanded && !dragging;
            bool shouldWatch = shouldWatchEdge || shouldWatchClickThrough || shouldWatchExpanded;
            if (shouldWatch) {
                if (!hoverWatchTimer.Enabled) hoverWatchTimer.Start();
            } else {
                if (hoverWatchTimer.Enabled) hoverWatchTimer.Stop();
            }
            SyncDisplayWatch();
        }

        // Exposed internally so deterministic tests can verify auto-hide even when Windows drops WM_MOUSELEAVE.
        internal void EvaluateEdgeAutoHideTick(Point cursorPos, DateTime utcNow) {
            if (disposed || IsDisposed || dragging) return;
            var cfg = DeviceSettings.Current.DesktopWidget;
            if (cfg == null || cfg.ClickThrough || !cfg.AutoHideOnEdge || DesktopWidgetGeometry.NormalizeEdge(cfg.DockEdge) == "none") {
                if (cfg != null && cfg.ClickThrough) autoHiddenOnEdge = false;
                SyncHoverWatch();
                return;
            }
            if (autoHiddenOnEdge) {
                SyncHoverWatch();
                return;
            }
            if (menu.Visible) {
                lastCursorInsideUtc = utcNow;
                return;
            }
            bool inside = IsPointNearWidget(cursorPos, 8);
            if (inside) {
                hovered = true;
                lastCursorInsideUtc = utcNow;
                return;
            }
            if (hovered) {
                hovered = false;
                hoverHit = DesktopWidgetExpandedHit.Empty;
                lastCursorInsideUtc = utcNow;
                if (expanded) RenderNow(false);
                return;
            }
            if (expanded) return;
            // Re-anchor cleanly if system clock stepped backward so edge auto-hide never freezes.
            if (utcNow < lastCursorInsideUtc) {
                lastCursorInsideUtc = utcNow;
                return;
            }
            // After cursor stays outside for 380ms, smoothly retract back to the edge handle.
            if ((utcNow - lastCursorInsideUtc).TotalMilliseconds >= 380.0) {
                autoHiddenOnEdge = true;
                SyncHoverWatch();
                TransitionToCurrentState(230, false, 1.0);
            }
        }

        static void DisposeMenuItems(ToolStripItemCollection items) {
            if (items == null || items.Count == 0) return;
            var snapshot = new ToolStripItem[items.Count];
            items.CopyTo(snapshot, 0);
            items.Clear();
            for (int i = 0; i < snapshot.Length; i++) {
                var item = snapshot[i];
                if (item == null) continue;
                var dd = item as ToolStripDropDownItem;
                if (dd != null && dd.HasDropDownItems) DisposeMenuItems(dd.DropDownItems);
                item.Dispose();
            }
        }

        void BuildContextMenu() {
            ThemedContextMenu.Apply(menu);
            menu.Opening += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                DisposeMenuItems(menu.Items);
                var cfg = DeviceSettings.Current.DesktopWidget;

                // Quick actions: mouse DPI stages & audio output/mic switching
                bool addedQuickSection = false;
                var liveEntries = CollectEntries(6);
                for (int i = 0; i < liveEntries.Count; i++) {
                    var entry = liveEntries[i];
                    if (entry == null || !entry.HasWritableDpi) continue;
                    var dpiMenu = new ToolStripMenuItem("切换 DPI · " + (entry.Name ?? "鼠标").Replace("&", "&&"));
                    int activeIdx = entry.PendingDpiIndex.HasValue ? entry.PendingDpiIndex.Value : entry.ActiveDpiIndex;
                    for (int s = 0; s < entry.DpiStages.Length; s++) {
                        int stageIdx = s;
                        int dpiVal = entry.DpiStages[s];
                        var capturedEntry = entry;
                        var stageItem = new ToolStripMenuItem(dpiVal.ToString(System.Globalization.CultureInfo.InvariantCulture) + " DPI") { Checked = stageIdx == activeIdx };
                        stageItem.Click += delegate { TriggerDpiSwitch(capturedEntry, stageIdx); };
                        dpiMenu.DropDownItems.Add(stageItem);
                    }
                    menu.Items.Add(dpiMenu);
                    addedQuickSection = true;
                }

                var audio = CollectAudioState();
                if (audio.ShowOutputBar || audio.MicrophoneAvailable) {
                    var audioMenu = new ToolStripMenuItem("音频快捷切换");
                    string effectiveOut = !String.IsNullOrEmpty(audio.PendingOutput) ? audio.PendingOutput : audio.ActiveOutput;
                    if (audio.ShowOutputBar) {
                        string spkText = String.IsNullOrEmpty(audio.SpeakerName) ? "扬声器" : "扬声器 · " + ShortAudioLabel(audio.SpeakerName);
                        var spkItem = new ToolStripMenuItem(spkText.Replace("&", "&&")) {
                            Enabled = audio.SpeakerAvailable,
                            Checked = audio.SpeakerAvailable && effectiveOut == "speaker"
                        };
                        spkItem.Click += delegate { owner.SelectAudioOutput("speaker"); RenderNow(false); };
                        audioMenu.DropDownItems.Add(spkItem);

                        string hsText = String.IsNullOrEmpty(audio.HeadsetName) ? "耳机" : "耳机 · " + ShortAudioLabel(audio.HeadsetName);
                        var hsItem = new ToolStripMenuItem(hsText.Replace("&", "&&")) {
                            Enabled = audio.HeadsetAvailable,
                            Checked = audio.HeadsetAvailable && effectiveOut == "headset"
                        };
                        hsItem.Click += delegate { owner.SelectAudioOutput("headset"); RenderNow(false); };
                        audioMenu.DropDownItems.Add(hsItem);
                    }
                    if (audio.MicrophoneAvailable) {
                        if (audioMenu.DropDownItems.Count > 0) audioMenu.DropDownItems.Add(new ToolStripSeparator());
                        var micItem = new ToolStripMenuItem("麦克风静音") { Checked = audio.MicrophoneMuted == true };
                        micItem.Click += delegate { owner.ToggleMicrophoneMute(); RenderNow(false); };
                        audioMenu.DropDownItems.Add(micItem);
                    }
                    if (audioMenu.DropDownItems.Count > 0) audioMenu.DropDownItems.Add(new ToolStripSeparator());
                    var mixerMenuItem = new ToolStripMenuItem("应用音量混音器...");
                    mixerMenuItem.Click += delegate { owner.ShowVolumeMixerFromWidget(); };
                    audioMenu.DropDownItems.Add(mixerMenuItem);
                    menu.Items.Add(audioMenu);
                    addedQuickSection = true;
                } else {
                    var mixerTopItem = new ToolStripMenuItem("应用音量混音器...");
                    mixerTopItem.Click += delegate { owner.ShowVolumeMixerFromWidget(); };
                    menu.Items.Add(mixerTopItem);
                    addedQuickSection = true;
                }

                if (addedQuickSection) menu.Items.Add(new ToolStripSeparator());

                var styleMenu = new ToolStripMenuItem(compactedByMaximized ? "收起形态（最大化时自动缩为细条）" : "收起形态");
                for (int i = 0; i < DesktopWidgetGeometry.StyleKeys.Length; i++) {
                    string key = DesktopWidgetGeometry.StyleKeys[i];
                    var item = new ToolStripMenuItem(DesktopWidgetGeometry.StyleNames[i]) { Checked = DesktopWidgetGeometry.NormalizeStyle(cfg.Style) == key };
                    item.Click += delegate {
                        UpdateWidgetConfig(delegate(DesktopWidgetSettings w) {
                            w.Style = key;
                            if (compactedByMaximized && key != "strip") w.CompactOnMaximized = false;
                        });
                    };
                    styleMenu.DropDownItems.Add(item);
                }
                menu.Items.Add(styleMenu);

                var surfaceMenu = new ToolStripMenuItem("外观融合模式");
                string curSurface = BackdropColorSampler.NormalizeSurfaceMode(cfg.SurfaceMode);
                for (int i = 0; i < BackdropColorSampler.SurfaceModeKeys.Length; i++) {
                    string key = BackdropColorSampler.SurfaceModeKeys[i];
                    var item = new ToolStripMenuItem(BackdropColorSampler.SurfaceModeNames[i]) { Checked = curSurface == key };
                    item.Click += delegate {
                        UpdateWidgetConfig(delegate(DesktopWidgetSettings w) {
                            w.SurfaceMode = key;
                            if (key != "transparent" && w.BackgroundOpacityPercent <= 0) {
                                w.BackgroundOpacityPercent = 100;
                            }
                        });
                    };
                    surfaceMenu.DropDownItems.Add(item);
                }
                menu.Items.Add(surfaceMenu);

                bool hasShellEntitlement = UiV2Assets.ShellMaterial(SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current)) != null;
                var studioShellItem = new ToolStripMenuItem(hasShellEntitlement ? Localization.T("placement.studio_shell.title", "实体棚拍表壳") : Localization.T("placement.studio_shell.menu_supporter_only", "实体棚拍表壳（支持者专享）")) {
                    Name = "WidgetMenuStudioShell",
                    Enabled = hasShellEntitlement,
                    Checked = hasShellEntitlement && cfg.UseStudioShell
                };
                studioShellItem.Click += delegate { UpdateWidgetConfig(delegate(DesktopWidgetSettings w) { w.UseStudioShell = !w.UseStudioShell; }); };
                menu.Items.Add(studioShellItem);

                var edgeMenu = new ToolStripMenuItem("贴边位置");
                for (int i = 0; i < DesktopWidgetGeometry.EdgeKeys.Length; i++) {
                    string key = DesktopWidgetGeometry.EdgeKeys[i];
                    var item = new ToolStripMenuItem(DesktopWidgetGeometry.EdgeNames[i]) { Checked = DesktopWidgetGeometry.NormalizeEdge(cfg.DockEdge) == key };
                    item.Click += delegate { UpdateWidgetConfig(delegate(DesktopWidgetSettings w) { w.DockEdge = key; }); };
                    edgeMenu.DropDownItems.Add(item);
                }
                menu.Items.Add(edgeMenu);

                var autoHide = new ToolStripMenuItem("贴边时自动隐藏") { Checked = cfg.AutoHideOnEdge };
                autoHide.Click += delegate { UpdateWidgetConfig(delegate(DesktopWidgetSettings w) { w.AutoHideOnEdge = !w.AutoHideOnEdge; }); };
                menu.Items.Add(autoHide);

                var hiddenStyleMenu = new ToolStripMenuItem("贴边隐藏样式");
                for (int i = 0; i < DesktopWidgetGeometry.HiddenStyleKeys.Length; i++) {
                    string key = DesktopWidgetGeometry.HiddenStyleKeys[i];
                    var item = new ToolStripMenuItem(DesktopWidgetGeometry.HiddenStyleNames[i]) { Checked = DesktopWidgetGeometry.NormalizeHiddenStyle(cfg.HiddenStyle) == key };
                    item.Click += delegate { UpdateWidgetConfig(delegate(DesktopWidgetSettings w) { w.HiddenStyle = key; }); };
                    hiddenStyleMenu.DropDownItems.Add(item);
                }
                menu.Items.Add(hiddenStyleMenu);

                var compactMax = new ToolStripMenuItem("窗口最大化时缩为指示条") { Checked = cfg.CompactOnMaximized };
                compactMax.Click += delegate { UpdateWidgetConfig(delegate(DesktopWidgetSettings w) { w.CompactOnMaximized = !w.CompactOnMaximized; }); };
                menu.Items.Add(compactMax);

                var topMost = new ToolStripMenuItem("总在最前") { Checked = cfg.TopMost };
                topMost.Click += delegate { UpdateWidgetConfig(delegate(DesktopWidgetSettings w) { w.TopMost = !w.TopMost; }); };
                menu.Items.Add(topMost);

                var bgMenu = new ToolStripMenuItem("背景不透明度");
                int effectiveBg = DesktopWidgetRenderer.ResolveEffectiveBackgroundOpacity(cfg, false);
                int curBgIdx = DesktopWidgetGeometry.NearestBackgroundOpacityIndex(effectiveBg);
                for (int i = 0; i < DesktopWidgetGeometry.BackgroundOpacitySteps.Length; i++) {
                    int pct = DesktopWidgetGeometry.BackgroundOpacitySteps[i];
                    var item = new ToolStripMenuItem(DesktopWidgetGeometry.BackgroundOpacityNames[i]) { Checked = i == curBgIdx };
                    item.Click += delegate {
                        UpdateWidgetConfig(delegate(DesktopWidgetSettings w) {
                            w.BackgroundOpacityPercent = pct;
                            if (pct <= 0) {
                                w.SurfaceMode = "transparent";
                            } else if (BackdropColorSampler.NormalizeSurfaceMode(w.SurfaceMode) == "transparent") {
                                w.SurfaceMode = "card";
                            }
                        });
                    };
                    bgMenu.DropDownItems.Add(item);
                }
                menu.Items.Add(bgMenu);

                var clickThrough = new ToolStripMenuItem("锁定位置（鼠标穿透）") { Checked = cfg.ClickThrough };
                clickThrough.Click += delegate { UpdateWidgetConfig(delegate(DesktopWidgetSettings w) { w.ClickThrough = !w.ClickThrough; }); };
                menu.Items.Add(clickThrough);

                var resetPos = new ToolStripMenuItem("重置位置（移回屏幕中央）");
                resetPos.Click += delegate {
                    var screen = Screen.FromPoint(Cursor.Position);
                    ResetPositionToCenter(screen != null ? screen.DeviceName : null);
                };
                menu.Items.Add(resetPos);

                menu.Items.Add(new ToolStripSeparator());
                var openCc = new ToolStripMenuItem("打开控制中心");
                openCc.Click += delegate { owner.ShowControlCenter(ControlCenterPage.Placement); };
                menu.Items.Add(openCc);

                var toggleTray = new ToolStripMenuItem("显示托盘图标") { Checked = !DeviceSettings.Current.HideTrayIcon };
                toggleTray.Click += delegate {
                    var pref = DeviceSettings.Current;
                    pref.HideTrayIcon = !pref.HideTrayIcon;
                    try { owner.SavePreferences(pref); owner.ConfigurationChanged(false); }
                    catch (Exception ex) { SafeDiagnostic.Transition("desktop_widget", "toggle_tray_err:" + ex.GetType().Name); }
                };
                menu.Items.Add(toggleTray);

                var closeItem = new ToolStripMenuItem("关闭桌面小组件");
                closeItem.Click += delegate { UpdateWidgetConfig(delegate(DesktopWidgetSettings w) { w.Enabled = false; }); };
                menu.Items.Add(closeItem);

                menu.Items.Add(new ToolStripSeparator());
                var exitItem = new ToolStripMenuItem("退出");
                exitItem.Click += delegate { owner.ExitThread(); };
                menu.Items.Add(exitItem);
                ThemedContextMenu.SyncMenuTheme(menu);
                e.Cancel = false;
            };
        }

        internal void ResetPositionToCenter(string monitorDeviceName = null) {
            expanded = false;
            autoHiddenOnEdge = false;
            UpdateWidgetConfig(delegate(DesktopWidgetSettings w) {
                w.DockEdge = "none";
                w.AnchorXRatio = 0.5;
                w.AnchorYRatio = 0.5;
                w.ClickThrough = false;
                if (!String.IsNullOrEmpty(monitorDeviceName)) w.MonitorDeviceName = monitorDeviceName;
            });
        }

        bool UpdateWidgetConfig(Action<DesktopWidgetSettings> mutate) {
            var pref = DeviceSettings.Current;
            mutate(pref.DesktopWidget);
            try {
                owner.SavePreferences(pref);
                owner.ConfigurationChanged(false);
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("desktop_widget", "save_pref_err:" + ex.GetType().Name);
                return false;
            }
        }

        static string ShortAudioLabel(string raw) {
            if (String.IsNullOrEmpty(raw)) return "";
            string trimmed = raw.Trim();
            return trimmed.Length > 22 ? trimmed.Substring(0, 21) + "…" : trimmed;
        }

        internal DesktopWidgetAudioState CollectAudioState() {
            var state = new DesktopWidgetAudioState();
            if (owner == null) return state;
            var audio = owner.Audio;
            if (audio == null) return state;
            state.SpeakerAvailable = audio.SpeakerAvailable && !String.IsNullOrEmpty(audio.SpeakerId);
            state.HeadsetAvailable = audio.HeadsetAvailable && !String.IsNullOrEmpty(audio.HeadsetId);
            state.MicrophoneAvailable = audio.MicrophoneAvailable && !String.IsNullOrEmpty(audio.MicrophoneId) && audio.MicrophoneMuted.HasValue;
            state.MicrophoneMuted = audio.MicrophoneMuted;
            state.ActiveOutput = audio.ActiveOutput ?? "other";
            state.SpeakerName = audio.SpeakerName;
            state.HeadsetName = audio.HeadsetName;
            try {
                var fb = owner.GetFeedback();
                if (fb != null) state.PendingOutput = fb.PendingOutput;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("desktop_widget", "feedback_err:" + ex.GetType().Name);
            }
            return state;
        }

        internal List<DesktopWidgetEntry> CollectEntries(int maxCount) {
            var list = new List<DesktopWidgetEntry>();
            var layout = WirelessLayout.Build(owner, 0, 100000, false);
            var pref = DeviceSettings.Current;
            bool dpiEnabled = pref.DpiControlEnabled;
            foreach (var card in layout.All) {
                if (card == null || card.Id == "empty" || card.AudioOnly || card.ShowcaseAudio || AudioBindings.IsShowcaseDeviceKey(card.Id)) continue;
                var bv = card.Battery;
                string baseSub = card.Device != null ? WirelessLayout.Subtitle(card.Device, bv) : (bv != null && bv.Fresh ? "2.4 GHz · 在线" : "暂未取得读数");
                if (bv != null && bv.Fresh && bv.Charging && (baseSub == null || !baseSub.Contains("充电"))) {
                    baseSub = String.IsNullOrEmpty(baseSub) ? bv.ChargingLabel : bv.ChargingLabel + " · " + baseSub;
                }
                string eta = bv != null && bv.Fresh && bv.Charging ? null : owner.EstimatedRemainingText(card.Id, bv, true);
                if (!String.IsNullOrEmpty(eta)) baseSub = String.IsNullOrEmpty(baseSub) ? eta : baseSub + " · " + eta;
                int warnThresh = pref.EffectiveWarningThreshold(card.Id);
                int critThresh = pref.EffectiveCriticalThreshold(card.Id);
                if (bv != null && bv.Approximate && !bv.ExternalChargeSpike && warnThresh < 34) warnThresh = 34;
                var entry = new DesktopWidgetEntry {
                    Id = card.Id,
                    Name = card.Name,
                    Kind = card.Kind ?? "device",
                    Subtitle = baseSub,
                    Percent = bv != null ? bv.Percent : (int?)null,
                    Fresh = bv != null && bv.Fresh,
                    Charging = bv != null && bv.Charging,
                    WiredCharging = bv != null && bv.Charging && bv.WiredCharging,
                    Low = ThemePalette.IsLow(bv, pref.EffectiveWarningThreshold(card.Id)),
                    WarningThreshold = warnThresh,
                    CriticalThreshold = critThresh
                };

                if (dpiEnabled && card.NativeMouse && card.Dpi != null && card.Dpi.Stages != null && card.Dpi.Stages.Count > 0) {
                    int stageCount = Math.Min(8, card.Dpi.Stages.Count);
                    var stages = new int[stageCount];
                    for (int s = 0; s < stageCount; s++) stages[s] = card.Dpi.Stages[s].XDpi;
                    entry.DpiStages = stages;
                    entry.ActiveDpiIndex = card.Dpi.ActiveStage >= 0 && card.Dpi.ActiveStage < stageCount ? card.Dpi.ActiveStage : -1;
                    int? nativePending = owner.PendingNativeDpiStage;
                    entry.PendingDpiIndex = nativePending.HasValue && nativePending.Value >= 0 && nativePending.Value < stageCount ? nativePending : null;
                    entry.IsNativeDpi = true;
                    entry.CanSetDpi = owner.CanSetNativeDpi && stageCount > 1;
                    entry.DpiTargetToken = owner.NativeDpiToken;
                    if (!entry.CanSetDpi && entry.ActiveDpiIndex >= 0) {
                        entry.Subtitle = (entry.Subtitle ?? "") + " · " + stages[entry.ActiveDpiIndex] + " DPI";
                    }
                } else if (dpiEnabled && card.Device != null && card.Device.Kind == "mouse" && card.Device.Dpi != null && card.Device.Dpi.Supported) {
                    var wd = card.Device.Dpi;
                    int[] effectiveStages = WirelessLayout.EffectiveDpiStages(card.Device, pref);
                    if (effectiveStages.Length > 0) {
                        int stageCount = effectiveStages.Length;
                        int activeIdx = -1;
                        int? pendingIdx = null;
                        int? desired = owner.DesiredWirelessDpi(card.Device.Id, wd.TargetToken);
                        for (int s = 0; s < stageCount; s++) {
                            if (wd.Current.HasValue && effectiveStages[s] == wd.Current.Value) activeIdx = s;
                            if (desired.HasValue && effectiveStages[s] == desired.Value) pendingIdx = s;
                        }
                        entry.DpiStages = effectiveStages;
                        entry.ActiveDpiIndex = activeIdx;
                        entry.PendingDpiIndex = pendingIdx;
                        entry.IsNativeDpi = false;
                        entry.DpiTargetToken = wd.TargetToken;
                        entry.CanSetDpi = stageCount >= 1 && owner.CanSetWirelessDpi(card.Device.Id, wd.TargetToken);
                    }
                    if ((!entry.HasWritableDpi || entry.ActiveDpiIndex < 0) && wd.Current.HasValue && WirelessDpi.ValidValue(wd.Current.Value)) {
                        entry.Subtitle = (entry.Subtitle ?? "") + " · " + wd.Current.Value + " DPI";
                    }
                }

                list.Add(entry);
                if (list.Count >= maxCount) break;
            }
            return list;
        }

        void TriggerDpiSwitch(DesktopWidgetEntry entry, int stageIndex) {
            if (owner == null || entry == null || !entry.HasWritableDpi || stageIndex < 0 || stageIndex >= entry.DpiStages.Length) return;
            if (entry.IsNativeDpi) {
                owner.SelectDpiStage(stageIndex, entry.DpiTargetToken);
            } else {
                owner.SelectWirelessDpi(entry.Id, entry.DpiTargetToken, entry.DpiStages[stageIndex], stageIndex);
            }
            RenderNow(true);
        }

        Screen ResolveTargetScreen(DesktopWidgetSettings cfg) {
            var screens = Screen.AllScreens;
            if (screens != null && screens.Length > 0) {
                var names = new string[screens.Length];
                int primaryIdx = 0;
                for (int i = 0; i < screens.Length; i++) {
                    names[i] = screens[i].DeviceName;
                    if (screens[i].Primary) primaryIdx = i;
                }
                int selected = DesktopWidgetGeometry.SelectScreenIndex(cfg != null ? cfg.MonitorDeviceName : null, names, primaryIdx);
                if (selected >= 0 && selected < screens.Length) return screens[selected];
            }
            return IsHandleCreated ? Screen.FromHandle(Handle) : Screen.PrimaryScreen;
        }

        internal void StartWatching() {
            if (disposed) return;
            var cfg = DeviceSettings.Current.DesktopWidget;
            autoHiddenOnEdge = cfg.AutoHideOnEdge && !cfg.ClickThrough && DesktopWidgetGeometry.NormalizeEdge(cfg.DockEdge) != "none";
            InstallDisplayWinEventHooks();
            SyncClickThroughStyle();
            EvaluateDisplayState(true);
            RenderNow(true);
            SyncHoverWatch();
            SyncDisplayWatch();
            // Bounded cold-boot shell/wallpaper settle (#2484): re-evaluate workArea and backdrop
            // after Explorer finishes initializing taskbar & wallpaper, then stop (0% idle CPU).
            startupSettleStep = 0;
            startupSettleTimer.Stop();
            startupSettleTimer.Interval = StartupSettleIntervalsMs[0];
            startupSettleTimer.Start();
        }

        internal void InvalidateBackdrop() {
            if (disposed || IsDisposed || Disposing) return;
            if (InvokeRequired) {
                if (!IsHandleCreated) return;
                try { BeginInvoke((MethodInvoker)delegate { InvalidateBackdrop(); }); }
                catch (ObjectDisposedException ex) { SafeDiagnostic.Transition("desktop_widget", "invoke_backdrop_err:" + ex.GetType().Name); }
                catch (InvalidOperationException ex) { SafeDiagnostic.Transition("desktop_widget", "invoke_backdrop_err:" + ex.GetType().Name); }
                return;
            }
            InvalidateBackdropUi();
        }

        void InvalidateBackdropUi() {
            currentBackdrop = null;
            backdropDirty = true;
            backdropDebouncer.Reset();
            lastRenderSignature = null;
        }

        void ScheduleBackdropResample() {
            backdropDebouncer.Request(DateTime.UtcNow);
            if (!disposed && !IsDisposed && Visible) {
                backdropSettleTimer.Stop();
                backdropSettleTimer.Start();
            }
        }

        void StartAnimMotion() {
            if (animMotionHandle != null || disposed || IsDisposed) return;
            animMotionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                return StepAnimation();
            });
        }

        void StopAnimation() {
            animating = false;
            var handle = animMotionHandle;
            animMotionHandle = null;
            if (handle != null) SharedMotionDriver.Unsubscribe(handle);
            if (animClock.IsRunning) animClock.Stop();
        }

        void StartMicroAnimMotion() {
            if (microAnimMotionHandle != null || disposed || IsDisposed) return;
            microAnimMotionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                return StepMicroAnimation(dt);
            });
        }

        void StopMicroAnimation() {
            var handle = microAnimMotionHandle;
            microAnimMotionHandle = null;
            if (handle != null) SharedMotionDriver.Unsubscribe(handle);
        }

        bool MicroAnimationsEnabled {
            get {
                if (isFullscreenFrozen || visibilityMode == WidgetVisibilityMode.Hidden) return false;
                var pref = DeviceSettings.Current;
                var badge = pref != null ? SupporterBadgeVerifier.ResolveActive(pref) : null;
                string effMode = VisualTactilePolicy.ResolveEffectiveMode(pref, badge, true);
                return effMode != VisualTactilePolicy.ModeMinimal && !PopupPages.Reduced && !VisualDesign.HighContrast;
            }
        }

        internal bool MicroAnimTimerRunning { get { return microAnimMotionHandle != null; } }
        internal bool IsMicroAnimationFrozen { get { return isFullscreenFrozen || visibilityMode == WidgetVisibilityMode.Hidden || !MicroAnimationsEnabled; } }

        internal void ApplyFullscreenFreezeForTest(bool frozen) {
            isFullscreenFrozen = frozen;
            if (frozen) {
                StopAnimation();
                StopMicroAnimation();
                microAnim.Clear();
                micMutePressDepth.Snap(0f);
            }
        }

        internal void NotifyFirstAdapted(string deviceId) {
            if (disposed || IsDisposed || String.IsNullOrEmpty(deviceId)) return;
            if (InvokeRequired) {
                if (!IsHandleCreated) return;
                try { BeginInvoke((MethodInvoker)delegate { NotifyFirstAdapted(deviceId); }); }
                catch (InvalidOperationException) { SafeDiagnostic.Transition("desktop_widget", "first_adapt_invoke_skipped"); }
                return;
            }
            if (microAnim.TriggerFirstAdapted(deviceId, microAnimClock.ElapsedMilliseconds, MicroAnimationsEnabled)) {
                StartMicroAnimMotion();
                if (!animating) RenderNow(true);
            }
        }

        void SyncMicroAnimations(List<DesktopWidgetEntry> entries) {
            bool enabled = MicroAnimationsEnabled;
            bool active = microAnim.RecordEntries(entries, microAnimClock.ElapsedMilliseconds, enabled);
            if (!enabled) {
                micMutePressDepth.Snap(0f);
                StopMicroAnimation();
                return;
            }
            if (active || !micMutePressDepth.Settled) {
                StartMicroAnimMotion();
            } else {
                StopMicroAnimation();
            }
        }

        bool StepMicroAnimation(float dt) {
            if (disposed || IsDisposed || !IsHandleCreated) {
                microAnimMotionHandle = null;
                return false;
            }
            if (!MicroAnimationsEnabled) {
                microAnim.Clear();
                micMutePressDepth.Snap(0f);
                microAnimMotionHandle = null;
                RenderNow(true);
                return false;
            }
            bool stillActive = microAnim.Prune(microAnimClock.ElapsedMilliseconds);
            float stepDt = dt > 0f ? Math.Min(0.05f, dt) : 0.016f;
            bool muteBounceActive = micMutePressDepth.Step(stepDt);
            bool keep = stillActive || muteBounceActive;
            if (!keep) {
                microAnimMotionHandle = null;
            }
            if (!animating) RenderNow(true);
            return keep;
        }

        void ComputeTargetState(out DesktopWidgetSettings cfg, out bool dark, out ThemePalette palette, out bool hiddenTab, out bool stripMode, out Rectangle workArea, out Size targetLogical, out Point targetPos, out byte targetAlpha) {
            cfg = DeviceSettings.Current.DesktopWidget;
            int maxDev = expanded ? DesktopWidgetSettings.MaxAllowedDevices : Math.Max(1, Math.Min(DesktopWidgetSettings.MaxAllowedDevices, cfg.MaxDevices));
            cachedEntries = CollectEntries(maxDev);
            cachedAudio = CollectAudioState();
            SyncMicroAnimations(cachedEntries);

            dark = Style.Dark;
            palette = ThemePalette.Current(dark);
            hiddenTab = !expanded && !cfg.ClickThrough && autoHiddenOnEdge && DesktopWidgetGeometry.NormalizeEdge(cfg.DockEdge) != "none";
            stripMode = visibilityMode == WidgetVisibilityMode.EdgeStrip;

            var screen = dragging ? Screen.FromPoint(Cursor.Position) : ResolveTargetScreen(cfg);
            workArea = screen.WorkingArea;
            currentDpiScale = NativeDisplay.ScaleAt(new Point(workArea.Left + workArea.Width / 2, workArea.Top + workArea.Height / 2));

            targetLogical = expanded
                ? DesktopWidgetGeometry.ExpandedLogicalSize(cachedEntries, cachedAudio, VisualDesign.LargeFont)
                : DesktopWidgetGeometry.CollapsedLogicalSize(stripMode ? "strip" : cfg.Style, cachedEntries.Count, VisualDesign.LargeFont, cfg.DockEdge, hiddenTab, cfg.HiddenStyle);

            var physSize = LayeredSurface.ComputePhysicalSize(targetLogical, currentDpiScale);
            targetPos = dragging ? dragPhysicalLocation : DesktopWidgetGeometry.ComputePhysicalLocation(cfg.DockEdge, physSize, workArea, cfg.AnchorXRatio, cfg.AnchorYRatio, hiddenTab);

            targetAlpha = (byte)Math.Max(140, Math.Min(255, (int)Math.Round(cfg.OpacityPercent * 2.55)));
            if (hiddenTab) targetAlpha = 255;
        }

        void TransitionToCurrentState(int durationMs, bool bouncy, double overshoot) {
            if (disposed || IsDisposed || !IsHandleCreated) return;
            if (visibilityMode == WidgetVisibilityMode.Hidden) return;

            DesktopWidgetSettings cfg; bool dark, hiddenTab, stripMode; ThemePalette palette; Rectangle workArea; Size targetLogical; Point targetPos; byte targetAlpha;
            ComputeTargetState(out cfg, out dark, out palette, out hiddenTab, out stripMode, out workArea, out targetLogical, out targetPos, out targetAlpha);

            if (!hasCommittedFrame || dragging || !SharedMotionDriver.MotionEnabled || isFullscreenFrozen || durationMs <= 0 ||
                (currentPhysicalPos == targetPos && logicalSize == targetLogical && currentAlpha == targetAlpha)) {
                StopAnimation();
                RenderNow(true);
                SyncHoverWatch();
                return;
            }

            animStartPos = currentPhysicalPos;
            animTargetPos = targetPos;
            animStartLogicalSize = logicalSize.Width > 0 && logicalSize.Height > 0 ? logicalSize : targetLogical;
            animTargetLogicalSize = targetLogical;
            animStartAlpha = currentAlpha;
            animTargetAlpha = targetAlpha;
            animDurationMs = durationMs;
            animBouncy = bouncy;
            animOvershoot = overshoot;
            animTargetHiddenTab = hiddenTab;
            animTargetExpanded = expanded;
            animTargetStripMode = stripMode;
            animWorkArea = workArea;
            animating = true;
            lastRenderSignature = null;
            animClock.Reset();
            animClock.Start();
            StartAnimMotion();
            StepAnimation();
        }

        bool StepAnimation() {
            if (!animating || disposed || IsDisposed || !IsHandleCreated) {
                StopAnimation();
                return false;
            }
            double t = animDurationMs <= 0 ? 1.0 : animClock.Elapsed.TotalMilliseconds / (double)animDurationMs;
            if (t >= 1.0) {
                StopAnimation();
                RenderNow(true);
                SyncHoverWatch();
                return false;
            }

            Point framePos; Size frameLogical; byte frameAlpha;
            DesktopWidgetSpring.InterpolateFrame(
                animStartPos, animTargetPos,
                animStartLogicalSize, animTargetLogicalSize,
                animStartAlpha, animTargetAlpha,
                animWorkArea, currentDpiScale,
                t, animBouncy, animOvershoot,
                out framePos, out frameLogical, out frameAlpha);

            var cfg = DeviceSettings.Current.DesktopWidget;
            bool dark = Style.Dark;
            var palette = ThemePalette.Current(dark);
            bool drawHiddenTab = animTargetHiddenTab
                ? (t >= 0.72 || Math.Min(frameLogical.Width, frameLogical.Height) <= 16)
                : (t < 0.22 && Math.Min(frameLogical.Width, frameLogical.Height) <= 18);

            var physSize = LayeredSurface.ComputePhysicalSize(frameLogical, currentDpiScale);
            string semMode = DeviceSettings.Current != null ? DeviceSettings.Current.BatterySemanticColorMode : "neutral";
            long nowMs = microAnimClock.ElapsedMilliseconds;
            var animState = microAnim.HasActive ? microAnim : null;
            try {
                surface.Commit(Handle, framePos, frameLogical, currentDpiScale, frameAlpha, delegate(Graphics g, SizeF sz) {
                    DesktopWidgetRenderer.Paint(g, sz, cachedEntries, palette, dark, cfg, animTargetExpanded && !drawHiddenTab, animTargetStripMode, drawHiddenTab, cachedAudio, hoverHit, tempUnlockActive, currentBackdrop, semMode, animState, nowMs);
                });
                logicalSize = frameLogical;
                currentPhysicalPos = framePos;
                currentAlpha = frameAlpha;
                currentPhysicalBounds = new Rectangle(framePos, physSize);
                hasCommittedFrame = true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("desktop_widget", "anim_commit_err:" + ex.GetType().Name);
                StopAnimation();
                try {
                    RenderNow(true);
                } catch (Exception fallbackEx) {
                    SafeDiagnostic.Transition("desktop_widget", "anim_fallback_err:" + fallbackEx.GetType().Name);
                }
                return false;
            }
            return true;
        }

        bool pendingSnapAnim;
        bool pendingRefresh;
        bool pendingRefreshForce;
        bool pendingRefreshInvalidateBackdrop;

        internal void RefreshFromSettingsOrData(bool force, bool invalidateBackdrop = false) {
            if (disposed || IsDisposed || Disposing) return;
            if (InvokeRequired) {
                if (!IsHandleCreated) return;
                try { BeginInvoke((MethodInvoker)delegate { RefreshFromSettingsOrData(force, invalidateBackdrop); }); }
                catch (ObjectDisposedException ex) { SafeDiagnostic.Transition("desktop_widget", "invoke_refresh_err:" + ex.GetType().Name); }
                catch (InvalidOperationException ex) { SafeDiagnostic.Transition("desktop_widget", "invoke_refresh_err:" + ex.GetType().Name); }
                return;
            }
            if (refreshing) {
                pendingRefresh = true;
                pendingRefreshForce |= force;
                pendingRefreshInvalidateBackdrop |= invalidateBackdrop;
                return;
            }
            refreshing = true;
            try {
                bool nextForce = force;
                bool nextInvalidate = invalidateBackdrop;
                int pass = 0;
                while (pass < 4 && !disposed && !IsDisposed && !Disposing) {
                    pass++;
                    pendingRefresh = false;
                    pendingRefreshForce = false;
                    pendingRefreshInvalidateBackdrop = false;
                    if (nextInvalidate) InvalidateBackdropUi();
                    RefreshFromSettingsOrDataCore(nextForce);
                    if (!pendingRefresh) break;
                    nextForce = pendingRefreshForce;
                    nextInvalidate = pendingRefreshInvalidateBackdrop;
                }
            } finally {
                refreshing = false;
            }
        }

        void RefreshFromSettingsOrDataCore(bool force) {
            var cfg = DeviceSettings.Current.DesktopWidget;
            string curSurfaceMode = BackdropColorSampler.NormalizeSurfaceMode(cfg.SurfaceMode);
            if (force && curSurfaceMode != lastAppliedSurfaceMode) {
                lastAppliedSurfaceMode = curSurfaceMode;
                backdropDirty = true;
            }
            if (TopMost != cfg.TopMost) TopMost = cfg.TopMost;
            if (cfg.ClickThrough && expanded) expanded = false;
            bool docked = DesktopWidgetGeometry.NormalizeEdge(cfg.DockEdge) != "none";
            bool wasHidden = autoHiddenOnEdge;
            if (!docked || !cfg.AutoHideOnEdge || cfg.ClickThrough) {
                autoHiddenOnEdge = false;
            } else if (!expanded && !dragging && !autoHiddenOnEdge) {
                if (IsPointNearWidget(Cursor.Position, 8)) lastCursorInsideUtc = DateTime.UtcNow;
            }
            SyncClickThroughStyle();
            SyncHoverWatch();
            if (force && !dragging) {
                EvaluateDisplayState();
            }

            if (pendingSnapAnim) {
                pendingSnapAnim = false;
                TransitionToCurrentState(260, true, 1.35);
                return;
            }
            if (wasHidden && !autoHiddenOnEdge) {
                TransitionToCurrentState(270, true, 1.40);
                return;
            }
            if (animating) {
                int maxDev = expanded ? DesktopWidgetSettings.MaxAllowedDevices : Math.Max(1, Math.Min(DesktopWidgetSettings.MaxAllowedDevices, cfg.MaxDevices));
                cachedEntries = CollectEntries(maxDev);
                cachedAudio = CollectAudioState();
                return;
            }
            RenderNow(force);
        }

        void EvaluateDisplayState(bool initialEvaluation = false) {
            if (disposed || IsDisposed || dragging) return;
            if (sceneSuppressed) {
                if (Visible) Hide();
                return;
            }
            var cfg = DeviceSettings.Current.DesktopWidget;
            var screen = ResolveTargetScreen(cfg);
            var snap = DesktopDisplayWatch.Capture(screen);
            var obs = DesktopDisplayWatch.Evaluate(snap);
            bool nowFullscreen = obs == DisplayObstruction.Fullscreen || obs == DisplayObstruction.UncertainFullscreen;
            if (nowFullscreen != isFullscreenFrozen) {
                isFullscreenFrozen = nowFullscreen;
                if (isFullscreenFrozen) {
                    // 100% freeze all animations/particles on fullscreen exclusive detection (0% CPU)
                    StopAnimation();
                    StopMicroAnimation();
                    microAnim.Clear();
                    micMutePressDepth.Snap(0f);
                }
            }
            var nextMode = DesktopDisplayWatch.ResolveMode(obs, cfg.FullscreenPolicy, cfg.CompactOnMaximized);
            compactedByMaximized = nextMode == WidgetVisibilityMode.EdgeStrip && obs == DisplayObstruction.Maximized && cfg.CompactOnMaximized;
            if (initialEvaluation) {
                visibilityMode = nextMode;
                if (visibilityMode == WidgetVisibilityMode.Hidden || visibilityMode == WidgetVisibilityMode.EdgeStrip) expanded = false;
                if (visibilityMode == WidgetVisibilityMode.Hidden) {
                    StopAnimation();
                    StopMicroAnimation();
                    microAnim.Clear();
                }
                return;
            }
            if (nextMode != visibilityMode) {
                bool wasHiddenByDisplay = visibilityMode == WidgetVisibilityMode.Hidden;
                visibilityMode = nextMode;
                if (visibilityMode == WidgetVisibilityMode.Hidden) {
                    StopAnimation();
                    StopMicroAnimation();
                    microAnim.Clear();
                    expanded = false;
                    if (Visible) Hide();
                    return;
                }
                if (visibilityMode == WidgetVisibilityMode.EdgeStrip) expanded = false;
                if (wasHiddenByDisplay) {
                    // Commit fresh pixels offscreen BEFORE revealing the layered window to avoid a 1-frame pre-fullscreen flash.
                    backdropDirty = true;
                    RenderNow(true);
                    if (!Visible) Show();
                    SyncHoverWatch();
                    return;
                }
                if (!Visible) Show();
                TransitionToCurrentState(220, false, 1.0);
            }
        }

        internal void RenderNow(bool force) {
            if (disposed || IsDisposed || !IsHandleCreated) return;
            if (sceneSuppressed || visibilityMode == WidgetVisibilityMode.Hidden) return;

            DesktopWidgetSettings cfg; bool dark, hiddenTab, stripMode; ThemePalette palette; Rectangle workArea; Size targetLogical; Point physPos; byte alpha;
            ComputeTargetState(out cfg, out dark, out palette, out hiddenTab, out stripMode, out workArea, out targetLogical, out physPos, out alpha);
            var physSize = LayeredSurface.ComputePhysicalSize(targetLogical, currentDpiScale);

            DateTime nowUtc = DateTime.UtcNow;
            bool needBackdrop = currentBackdrop == null || backdropDirty || backdropDebouncer.TryConsume(nowUtc);
            if (!needBackdrop && lastBackdropPos != physPos) {
                lastBackdropPos = physPos;
                ScheduleBackdropResample();
            }
            if (needBackdrop) {
                backdropDirty = false;
                lastBackdropPos = physPos;
                bool? prevDark = currentBackdrop != null ? (bool?)currentBackdrop.IsDarkBackdrop : null;
                currentBackdrop = BackdropColorSampler.SampleAdjacentStrip(new Rectangle(physPos, physSize), workArea, false, dark, prevDark);
            }

            string sig = BuildRenderSignature(cfg, dark, hiddenTab, stripMode, physPos, physSize);
            if (!force && sig == lastRenderSignature) return;

            // UpdateLayeredWindow atomically commits physical position, size and alpha.
            // Avoid redundant WinForms Location/Size writes that can trigger double-DPI scaling.
            // Only update signature, bounds, and committed state when Commit() returns true (Astra P1-21).
            string semMode = DeviceSettings.Current != null ? DeviceSettings.Current.BatterySemanticColorMode : "neutral";
            long nowMs = microAnimClock.ElapsedMilliseconds;
            var animState = microAnim.HasActive ? microAnim : null;
            bool committed = surface.Commit(Handle, physPos, targetLogical, currentDpiScale, alpha, delegate(Graphics g, SizeF sz) {
                DesktopWidgetRenderer.Paint(g, sz, cachedEntries, palette, dark, cfg, expanded, stripMode, hiddenTab, cachedAudio, hoverHit, tempUnlockActive, currentBackdrop, semMode, animState, nowMs, micMutePressDepth.Value * 1.8f);
            });
            if (!committed) {
                lastRenderSignature = null;
                return;
            }
            lastRenderSignature = sig;
            logicalSize = targetLogical;
            currentPhysicalPos = physPos;
            currentAlpha = alpha;
            currentPhysicalBounds = new Rectangle(physPos, physSize);
            hasCommittedFrame = true;
        }

        string BuildRenderSignature(DesktopWidgetSettings cfg, bool dark, bool hiddenTab, bool stripMode, Point pos, Size size) {
            var curPref = DeviceSettings.Current;
            var sb = new StringBuilder();
            sb.Append(dark).Append('|').Append(curPref != null ? (curPref.Theme ?? "") : "").Append('|').Append(curPref != null ? (curPref.ThemeStyle ?? "") : "").Append('|').Append(curPref != null ? (curPref.TaskbarOverlayStyle ?? "") : "").Append('|').Append(curPref != null ? (curPref.BatterySemanticColorMode ?? "") : "").Append('|').Append(curPref != null ? (curPref.PopupDeviceVisualMode ?? "photo") : "photo").Append('|').Append(VisualDesign.LargeFont).Append('|').Append(VisualDesign.HighContrast).Append('|').Append(CustomDeviceIconStore.CacheRevision).Append('|').Append(CustomDeviceCardImageStore.CacheRevision).Append('|');
            sb.Append(UiV2Assets.ShellMaterial(SupporterBadgeVerifier.ResolveActive(curPref))).Append('|').Append(cfg.UseStudioShell).Append('|');
            sb.Append(cfg.Style).Append('|').Append(cfg.SurfaceMode).Append('|').Append(cfg.DockEdge).Append('|').Append(cfg.HiddenStyle).Append('|').Append(cfg.OpacityPercent).Append('|').Append(cfg.BackgroundOpacityPercent).Append('|').Append(cfg.ClickThrough).Append('|').Append(cfg.TransparentTextTone ?? "").Append('|').Append(cfg.CustomBackgroundColor ?? "").Append('|').Append(cfg.CustomTextColor ?? "").Append('|').Append(currentBackdrop != null ? currentBackdrop.AverageColor.ToArgb() : 0).Append(':').Append(currentBackdrop != null && currentBackdrop.IsHighVariance).Append('|').Append(tempUnlockActive).Append('|').Append(expanded).Append('|').Append(hiddenTab).Append('|').Append(stripMode).Append('|');
            sb.Append((int)hoverHit.Kind).Append(':').Append(hoverHit.RowIndex).Append(':').Append(hoverHit.StageIndex).Append('|').Append(pos.X).Append(',').Append(pos.Y).Append('|').Append(size.Width).Append('x').Append(size.Height).Append('|');
            if (cachedEntries != null) {
                foreach (var e in cachedEntries) {
                    if (e == null) continue;
                    string iconPath = curPref != null ? curPref.CustomIconForDevice(e.Id) : null;
                    sb.Append(e.Id).Append(':').Append(e.Name).Append(':').Append(e.Subtitle ?? "").Append(':').Append(e.Percent).Append(':').Append(e.Fresh).Append(':').Append(e.Charging).Append(':').Append(e.WiredCharging).Append(':')
                      .Append(e.CanSetDpi).Append(':').Append(e.ActiveDpiIndex).Append(':').Append(e.PendingDpiIndex).Append(':').Append(iconPath ?? "");
                    if (e.DpiStages != null && e.DpiStages.Length > 0) {
                        sb.Append(':');
                        for (int di = 0; di < e.DpiStages.Length; di++) {
                            if (di > 0) sb.Append(',');
                            sb.Append(e.DpiStages[di]);
                        }
                    }
                    sb.Append(';');
                }
            }
            if (cachedAudio != null) {
                sb.Append("A:").Append(cachedAudio.SpeakerAvailable).Append(',').Append(cachedAudio.HeadsetAvailable).Append(',')
                  .Append(cachedAudio.ActiveOutput).Append(',').Append(cachedAudio.PendingOutput).Append(',')
                  .Append(cachedAudio.MicrophoneAvailable).Append(',').Append(cachedAudio.MicrophoneMuted);
            }
            return sb.ToString();
        }

        void CancelActiveDrag() {
            if (!dragging) return;
            bool hadMoved = dragMoved;
            dragging = false;
            dragMoved = false;
            if (Capture) Capture = false;
            EvaluateClickThroughTick(IsCtrlAltHeld() && IsPointNearWidget(Cursor.Position, 10));
            SyncHoverWatch();
            if (hadMoved) RenderNow(true);
        }

        protected override void OnMouseCaptureChanged(EventArgs e) {
            base.OnMouseCaptureChanged(e);
            if (dragging && !Capture) CancelActiveDrag();
        }

        protected override void WndProc(ref Message m) {
            if (m.Msg == WM_NCHITTEST && effectiveClickThrough) {
                m.Result = new IntPtr(HTTRANSPARENT);
                return;
            }
            if (m.Msg == WM_CANCELMODE) {
                CancelActiveDrag();
                base.WndProc(ref m);
                return;
            }
            if (m.Msg == 0x0021) { // WM_MOUSEACTIVATE
                m.Result = new IntPtr(3); // MA_NOACTIVATE
                return;
            }
            if (m.Msg == 0x007E || m.Msg == WM_SETTINGCHANGE || m.Msg == 0x02E0 || m.Msg == 0x0218 || m.Msg == BackdropColorSampler.WmDwmColorizationColorChanged || m.Msg == BackdropColorSampler.WmThemeChanged) {
                Style.InvalidateTheme();
                InvalidateBackdrop();
                ScheduleBackdropResample();
                if (m.Msg == 0x02E0) {
                    m.Result = IntPtr.Zero;
                    if (!dragging) { StopAnimation(); lastRenderSignature = null; RenderNow(true); SyncHoverWatch(); }
                    return;
                }
                base.WndProc(ref m);
                if (!dragging) { StopAnimation(); lastRenderSignature = null; RenderNow(true); SyncHoverWatch(); }
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnMouseEnter(EventArgs e) {
            base.OnMouseEnter(e);
            hovered = true;
            lastCursorInsideUtc = DateTime.UtcNow;
            if (!expanded && !effectiveClickThrough) Cursor = Cursors.SizeAll;
            if (autoHiddenOnEdge) {
                autoHiddenOnEdge = false;
                TransitionToCurrentState(280, true, 1.45);
            }
            SyncHoverWatch();
        }

        void SetWidgetTip(string text) {
            if (text == lastWidgetTip) return;
            try { widgetTip.SetToolTip(this, text); lastWidgetTip = text; }
            catch (Exception) { lastWidgetTip = null; }
        }

        void ClearWidgetTip() {
            if (lastWidgetTip == null) return;
            try { widgetTip.SetToolTip(this, null); lastWidgetTip = null; }
            catch (Exception) { lastWidgetTip = null; }
        }

        protected override void OnVisibleChanged(EventArgs e) {
            base.OnVisibleChanged(e);
            if (!Visible) {
                StopAnimation();
                StopMicroAnimation();
                if (hoverWatchTimer.Enabled) hoverWatchTimer.Stop();
                if (backdropSettleTimer.Enabled) backdropSettleTimer.Stop();
                backdropDebouncer.Cancel();
                ClearWidgetTip();
            } else {
                SyncHoverWatch();
            }
        }

        protected override void OnMouseLeave(EventArgs e) {
            base.OnMouseLeave(e);
            if (dragging) return;
            ClearWidgetTip();
            if (!IsPointNearWidget(Cursor.Position, 6)) {
                hovered = false;
                hoverHit = DesktopWidgetExpandedHit.Empty;
                lastCursorInsideUtc = DateTime.UtcNow;
                if (expanded && !animating) RenderNow(false);
            }
            // Always keep hoverWatchTimer active while revealed on a docked edge so dropped WM_MOUSELEAVE never stalls auto-hide.
            SyncHoverWatch();
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right) {
                ThemedContextMenu.ShowFromNoActivateWindow(menu, Cursor.Position);
                return;
            }
            if (e.Button == MouseButtons.Left) {
                ClearWidgetTip();
                StopAnimation();
                dragging = true;
                dragMoved = false;
                dragStartCursor = Cursor.Position;
                dragStartLocation = currentPhysicalBounds.IsEmpty ? Location : currentPhysicalBounds.Location;
                dragPhysicalLocation = dragStartLocation;
                int grabMaxW = currentPhysicalBounds.Width > 0 ? currentPhysicalBounds.Width : Width;
                int grabMaxH = currentPhysicalBounds.Height > 0 ? currentPhysicalBounds.Height : Height;
                dragGrabOffsetX = Math.Max(0, Math.Min(grabMaxW, dragStartCursor.X - dragStartLocation.X));
                dragGrabOffsetY = Math.Max(0, Math.Min(grabMaxH, dragStartCursor.Y - dragStartLocation.Y));
                dragGrabDpiScale = Math.Max(1f, currentDpiScale);
                Capture = true;
                SyncHoverWatch();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            base.OnMouseMove(e);
            if (dragging) {
                Cursor = Cursors.SizeAll;
                var now = Cursor.Position;
                int dx = now.X - dragStartCursor.X;
                int dy = now.Y - dragStartCursor.Y;
                if (!dragMoved && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4)) dragMoved = true;
                if (dragMoved) {
                    float liveScale = Math.Max(1f, NativeDisplay.ScaleAt(now));
                    if (Math.Abs(liveScale - dragGrabDpiScale) > 0.01f) {
                        float ratio = liveScale / dragGrabDpiScale;
                        dragPhysicalLocation = new Point(
                            now.X - (int)Math.Round(dragGrabOffsetX * ratio),
                            now.Y - (int)Math.Round(dragGrabOffsetY * ratio));
                    } else {
                        dragPhysicalLocation = new Point(dragStartLocation.X + dx, dragStartLocation.Y + dy);
                    }
                    RenderNow(true);
                }
                return;
            }
            lastCursorInsideUtc = DateTime.UtcNow;
            if (!expanded) {
                Cursor = effectiveClickThrough ? Cursors.Default : Cursors.SizeAll;
                return;
            }
            if (expanded && !animating) {
                float lx = e.X / Math.Max(1f, currentDpiScale);
                float ly = e.Y / Math.Max(1f, currentDpiScale);
                var layout = DesktopWidgetExpandedLayout.Build(cachedEntries, cachedAudio, VisualDesign.LargeFont);
                var nextHit = layout.HitTest(lx, ly);
                if (!nextHit.SameAs(hoverHit)) {
                    hoverHit = nextHit;
                    bool interactive = nextHit.Kind != DesktopWidgetExpandedHitKind.None;
                    if (nextHit.Kind == DesktopWidgetExpandedHitKind.AudioSpeaker && (cachedAudio == null || !cachedAudio.SpeakerAvailable)) interactive = false;
                    if (nextHit.Kind == DesktopWidgetExpandedHitKind.AudioHeadset && (cachedAudio == null || !cachedAudio.HeadsetAvailable)) interactive = false;
                    Cursor = interactive ? NativeCursors.Hand : Cursors.SizeAll;
                    if (nextHit.Kind == DesktopWidgetExpandedHitKind.AudioMixer) SetWidgetTip("应用音量混音器");
                    else if (nextHit.Kind == DesktopWidgetExpandedHitKind.MicMute) SetWidgetTip(cachedAudio != null && cachedAudio.MicrophoneMuted == true ? "取消麦克风静音" : "麦克风静音");
                    else ClearWidgetTip();
                    RenderNow(false);
                }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e) {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !dragging) return;
            dragging = false;
            Capture = false;
            if (dragMoved) {
                var physRect = currentPhysicalBounds.IsEmpty ? new Rectangle(dragPhysicalLocation, Size) : currentPhysicalBounds;
                var cursor = Cursor.Position;
                var screen = Screen.FromPoint(cursor);
                var workArea = screen.WorkingArea;
                float scale = Math.Max(1f, NativeDisplay.ScaleAt(cursor));
                int snapThreshold = Math.Max(28, (int)Math.Round(36f * scale));
                string snapped = DesktopWidgetGeometry.DetectSnapEdge(physRect, workArea, snapThreshold);
                // Also snap if cursor itself was dragged right onto the screen edge
                if (snapped == "none") {
                    int edgeCursorThreshold = Math.Max(12, (int)Math.Round(16f * scale));
                    if (cursor.X <= workArea.Left + edgeCursorThreshold) snapped = "left";
                    else if (cursor.X >= workArea.Right - edgeCursorThreshold) snapped = "right";
                    else if (cursor.Y <= workArea.Top + edgeCursorThreshold) snapped = "top";
                    else if (cursor.Y >= workArea.Bottom - edgeCursorThreshold) snapped = "bottom";
                }
                double rx, ry;
                DesktopWidgetGeometry.ComputeAnchorRatios(physRect.Location, physRect.Size, workArea, out rx, out ry);
                pendingSnapAnim = snapped != "none";
                bool saved = UpdateWidgetConfig(delegate(DesktopWidgetSettings w) {
                    w.DockEdge = snapped;
                    w.AnchorXRatio = rx;
                    w.AnchorYRatio = ry;
                    w.MonitorDeviceName = screen.DeviceName;
                });
                if (!saved) {
                    pendingSnapAnim = false;
                    RenderNow(true);
                }
                lastCursorInsideUtc = DateTime.UtcNow;
                hovered = IsPointNearWidget(Cursor.Position, 8);
                EvaluateClickThroughTick(IsCtrlAltHeld() && IsPointNearWidget(Cursor.Position, 10));
                SyncHoverWatch();
                return;
            }
            HandleClick(e.Location);
        }

        void CollapseExpanded() {
            ClearWidgetTip();
            EnsureExpandedFilter(false);
            expanded = false;
            hoverHit = DesktopWidgetExpandedHit.Empty;
            lastCursorInsideUtc = DateTime.UtcNow;
            SyncClickThroughStyle();
            TransitionToCurrentState(210, false, 1.0);
            SyncHoverWatch();
        }

        internal void HandleClick(Point physicalPoint) {
            float lx = physicalPoint.X / Math.Max(1f, currentDpiScale);
            float ly = physicalPoint.Y / Math.Max(1f, currentDpiScale);
            if (!expanded) {
                expanded = true;
                autoHiddenOnEdge = false;
                SyncClickThroughStyle();
                BeginExpandedWatch();
                TransitionToCurrentState(270, true, 1.35);
                return;
            }
            var layout = DesktopWidgetExpandedLayout.Build(cachedEntries, cachedAudio, VisualDesign.LargeFont);
            var hit = layout.HitTest(lx, ly);
            switch (hit.Kind) {
                case DesktopWidgetExpandedHitKind.DpiStage:
                    if (hit.RowIndex >= 0 && hit.RowIndex < cachedEntries.Count) {
                        TactileMicroSoundEngine.TryPlayWithFallback(TactileSoundId.CeramicDetent, TactileSoundId.Click);
                        TriggerDpiSwitch(cachedEntries[hit.RowIndex], hit.StageIndex);
                    }
                    return;
                case DesktopWidgetExpandedHitKind.AudioSpeaker:
                    if (cachedAudio != null && cachedAudio.SpeakerAvailable) {
                        TactileMicroSoundEngine.TryPlay(TactileSoundId.Click);
                        owner.SelectAudioOutput("speaker");
                        RenderNow(true);
                    }
                    return;
                case DesktopWidgetExpandedHitKind.AudioHeadset:
                    if (cachedAudio != null && cachedAudio.HeadsetAvailable) {
                        TactileMicroSoundEngine.TryPlay(TactileSoundId.Click);
                        owner.SelectAudioOutput("headset");
                        RenderNow(true);
                    }
                    return;
                case DesktopWidgetExpandedHitKind.MicMute:
                    if (cachedAudio != null && cachedAudio.MicrophoneAvailable) {
                        TactileMicroSoundEngine.TryPlayWithFallback(TactileSoundId.MuteThud, TactileSoundId.Click);
                        if (MicroAnimationsEnabled) {
                            micMutePressDepth.Snap(1f);
                            micMutePressDepth.SetTarget(0f, true);
                            StartMicroAnimMotion();
                        }
                        owner.ToggleMicrophoneMute();
                        RenderNow(true);
                    }
                    return;
                case DesktopWidgetExpandedHitKind.AudioMixer:
                    CollapseExpanded();
                    owner.ShowVolumeMixerFromWidget();
                    return;
                case DesktopWidgetExpandedHitKind.Refresh:
                    owner.RefreshBattery(true);
                    return;
                case DesktopWidgetExpandedHitKind.ControlCenter:
                    CollapseExpanded();
                    owner.ShowControlCenter(ControlCenterPage.Devices);
                    return;
                case DesktopWidgetExpandedHitKind.DeviceRow:
                    string targetDeviceId = (cachedEntries != null && hit.RowIndex >= 0 && hit.RowIndex < cachedEntries.Count && cachedEntries[hit.RowIndex] != null)
                        ? cachedEntries[hit.RowIndex].Id
                        : null;
                    CollapseExpanded();
                    if (!String.IsNullOrEmpty(targetDeviceId)) {
                        owner.ShowControlCenterForDevice(ControlCenterPage.Devices, targetDeviceId);
                    } else {
                        owner.ShowControlCenter(ControlCenterPage.Devices);
                    }
                    return;
                default:
                    CollapseExpanded();
                    return;
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposed) return;
            disposed = true;
            if (disposing) {
                UninstallDisplayWinEventHooks();
                EnsureExpandedFilter(false);
                StopAnimation();
                watchTimer.Stop();
                watchTimer.Dispose();
                displayEventTimer.Stop();
                displayEventTimer.Dispose();
                hoverWatchTimer.Stop();
                hoverWatchTimer.Dispose();
                StopMicroAnimation();
                backdropSettleTimer.Stop();
                backdropSettleTimer.Dispose();
                startupSettleTimer.Stop();
                startupSettleTimer.Dispose();
                menu.Dispose();
                widgetTip.Dispose();
                surface.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class DesktopWidgetController : IDisposable {
        readonly TrayContext owner;
        DesktopWidgetForm active;
        bool sceneSuppressed;
        bool disposed;

        internal DesktopWidgetController(TrayContext owner) {
            this.owner = owner;
        }

        internal bool IsRunning { get { return !disposed && active != null && !active.IsDisposed; } }
        internal DesktopWidgetForm ActiveForm { get { return IsRunning ? active : null; } }
        internal bool IsSceneSuppressed { get { return sceneSuppressed; } }

        internal void SetSceneSuppressed(bool suppressed) {
            if (disposed || sceneSuppressed == suppressed) return;
            sceneSuppressed = suppressed;
            if (suppressed) {
                if (active != null && !active.IsDisposed) {
                    active.SetSceneSuppressed(true);
                }
            } else {
                if (active != null && !active.IsDisposed) {
                    active.SetSceneSuppressed(false);
                }
                ApplySettings();
                if (active != null && !active.IsDisposed) {
                    active.SetSceneSuppressed(false);
                    if (active.CurrentVisibilityMode != WidgetVisibilityMode.Hidden && !active.Visible) {
                        active.RenderNow(true);
                        active.Show();
                    }
                }
            }
        }

        internal void ApplySettings() {
            if (disposed) return;
            var cfg = DeviceSettings.Current.DesktopWidget;
            if (cfg == null || !cfg.Enabled) {
                CloseAndDispose();
                return;
            }
            if (sceneSuppressed) {
                if (active != null && !active.IsDisposed) active.SetSceneSuppressed(true);
                return;
            }
            if (active == null || active.IsDisposed) {
                var form = new DesktopWidgetForm(owner);
                form.FormClosed += delegate { if (active == form) active = null; };
                active = form;
                // Commit first layered frame offscreen before revealing to prevent a 1-frame empty flash.
                var unused = form.Handle;
                form.StartWatching();
                if (form.CurrentVisibilityMode != WidgetVisibilityMode.Hidden && !form.Visible) {
                    form.Show();
                }
            } else {
                active.RefreshFromSettingsOrData(true);
            }
        }

        internal void NotifyDataChanged() {
            var form = active;
            if (!disposed && form != null && !form.IsDisposed && !form.Disposing) {
                try { form.RefreshFromSettingsOrData(false); }
                catch (InvalidOperationException ex) { SafeDiagnostic.Transition("desktop_widget", "host_refresh_err:" + ex.GetType().Name); }
            }
        }

        internal void NotifyThemeChanged() {
            var form = active;
            if (!disposed && form != null && !form.IsDisposed && !form.Disposing) {
                try {
                    Style.InvalidateTheme();
                    form.RefreshFromSettingsOrData(true, true);
                }
                catch (ObjectDisposedException) { SafeDiagnostic.Transition("desktop_widget", "theme_notify_skipped"); }
                catch (InvalidOperationException) { SafeDiagnostic.Transition("desktop_widget", "theme_notify_skipped"); }
            }
        }

        internal void NotifyFirstAdapted(string deviceId) {
            var form = active;
            if (!disposed && form != null && !form.IsDisposed && !form.Disposing) {
                try { form.NotifyFirstAdapted(deviceId); }
                catch (InvalidOperationException) { SafeDiagnostic.Transition("desktop_widget", "first_adapt_notify_skipped"); }
            }
        }

        internal void CloseAndDispose() {
            var form = active;
            active = null;
            if (form != null && !form.IsDisposed) {
                form.Close();
                if (!form.IsDisposed) form.Dispose();
            }
        }

        public void Dispose() {
            if (disposed) return;
            disposed = true;
            CloseAndDispose();
        }
    }
}
