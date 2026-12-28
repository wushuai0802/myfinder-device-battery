using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Windows.Forms;
using MyFinder.SharedUi;

namespace MyFinderSkinWidget {
    internal enum AirPopEdge {
        RightBottom = 0,
        LeftBottom = 1,
        RightTop = 2,
        LeftTop = 3
    }

    internal enum AirPopPhase {
        Hidden = 0,
        Entering = 1,
        Visible = 2,
        Exiting = 3
    }

    internal sealed class AirPopPayload {
        internal string EventType; // "device_connected" | "charging_started" | "battery_full"
        internal string DeviceId;
        internal string DeviceName;
        internal string DeviceKind;
        internal int? Percent;
        internal bool Charging;
        internal ApiBudsSnapshot Buds;
        internal Bitmap DevicePhoto;
        internal string EntitlementTier; // "free" | "trial" | "supporter" | "coffee" | "founder"
        internal int TrialRemainingSeconds;
        internal string TrialBadgeText;
        internal string MemberNo; // e.g. "NO.042"
    }

    // W3C open-ui Collision Flip & Shift placement for multi-monitor, negative coordinates, and MyDockFinder safe zones.
    internal static class AirPopPlacement {
        internal const int DefaultMarginPx = 16;

        internal static Rectangle ComputeSafeRect(
            Size cardSize,
            Rectangle workingArea,
            Rectangle[] avoidRects,
            AirPopEdge preferredEdge,
            out AirPopEdge resolvedEdge,
            int marginPx = DefaultMarginPx) {
            int w = Math.Max(1, cardSize.Width);
            int h = Math.Max(1, cardSize.Height);
            int m = Math.Max(0, marginPx);

            AirPopEdge[] order = BuildFlipOrder(preferredEdge);
            Rectangle bestRect = Rectangle.Empty;
            AirPopEdge bestEdge = preferredEdge;
            long bestOverlapArea = Int64.MaxValue;

            // Phase 1 (W3C open-ui Collision Flip): try preferred edge, then flip to opposite edges without shifting first.
            for (int i = 0; i < order.Length; i++) {
                AirPopEdge edge = order[i];
                Point anchor = AnchorForEdge(edge, w, h, workingArea, m);
                Rectangle candidate = ClampShiftToWorkArea(new Rectangle(anchor.X, anchor.Y, w, h), workingArea, m);
                long overlap = TotalAvoidOverlapArea(candidate, avoidRects);
                if (overlap == 0) {
                    resolvedEdge = edge;
                    return candidate;
                }
                if (overlap < bestOverlapArea) {
                    bestOverlapArea = overlap;
                    bestRect = candidate;
                    bestEdge = edge;
                }
            }

            // Phase 2 (W3C open-ui Collision Shift): if all flipped edges still collide, shift cleanly away from avoid zones.
            for (int i = 0; i < order.Length; i++) {
                AirPopEdge edge = order[i];
                Point anchor = AnchorForEdge(edge, w, h, workingArea, m);
                Rectangle candidate = ClampShiftToWorkArea(new Rectangle(anchor.X, anchor.Y, w, h), workingArea, m);
                Rectangle shifted = TryShiftAwayFromAvoidRects(candidate, workingArea, avoidRects, edge, m);
                long shiftedOverlap = TotalAvoidOverlapArea(shifted, avoidRects);
                if (shiftedOverlap == 0) {
                    resolvedEdge = edge;
                    return shifted;
                }
                if (shiftedOverlap < bestOverlapArea) {
                    bestOverlapArea = shiftedOverlap;
                    bestRect = shifted;
                    bestEdge = edge;
                }
            }

            resolvedEdge = bestEdge;
            return bestRect.IsEmpty
                ? ClampShiftToWorkArea(new Rectangle(workingArea.Right - w - m, workingArea.Bottom - h - m, w, h), workingArea, m)
                : bestRect;
        }

        internal static Point ApplySlideOffset(Rectangle targetRect, AirPopEdge edge, float visibleFraction, int slideDistancePx = 36, Rectangle? clampWorkArea = null) {
            float hiddenFraction = 1f - SkinAnimationMath.Clamp01(visibleFraction);
            int delta = (int)Math.Round(hiddenFraction * Math.Max(8, slideDistancePx));
            bool isLeft = edge == AirPopEdge.LeftBottom || edge == AirPopEdge.LeftTop;
            int x = isLeft ? targetRect.X - delta : targetRect.X + delta;
            int y = targetRect.Y;
            if (clampWorkArea.HasValue && !clampWorkArea.Value.IsEmpty) {
                Rectangle wa = clampWorkArea.Value;
                int minX = wa.Left;
                int maxX = Math.Max(minX, wa.Right - targetRect.Width);
                int minY = wa.Top;
                int maxY = Math.Max(minY, wa.Bottom - targetRect.Height);
                x = Math.Max(minX, Math.Min(maxX, x));
                y = Math.Max(minY, Math.Min(maxY, y));
            }
            return new Point(x, y);
        }

        static AirPopEdge[] BuildFlipOrder(AirPopEdge preferred) {
            switch (preferred) {
                case AirPopEdge.LeftBottom:
                    return new[] { AirPopEdge.LeftBottom, AirPopEdge.RightBottom, AirPopEdge.LeftTop, AirPopEdge.RightTop };
                case AirPopEdge.RightTop:
                    return new[] { AirPopEdge.RightTop, AirPopEdge.RightBottom, AirPopEdge.LeftTop, AirPopEdge.LeftBottom };
                case AirPopEdge.LeftTop:
                    return new[] { AirPopEdge.LeftTop, AirPopEdge.LeftBottom, AirPopEdge.RightTop, AirPopEdge.RightBottom };
                default:
                    return new[] { AirPopEdge.RightBottom, AirPopEdge.LeftBottom, AirPopEdge.RightTop, AirPopEdge.LeftTop };
            }
        }

        static Point AnchorForEdge(AirPopEdge edge, int w, int h, Rectangle wa, int m) {
            bool left = edge == AirPopEdge.LeftBottom || edge == AirPopEdge.LeftTop;
            bool top = edge == AirPopEdge.RightTop || edge == AirPopEdge.LeftTop;
            int x = left ? (wa.Left + m) : (wa.Right - w - m);
            int y = top ? (wa.Top + m) : (wa.Bottom - h - m);
            return new Point(x, y);
        }

        static Rectangle ClampShiftToWorkArea(Rectangle r, Rectangle wa, int m) {
            int effM = (wa.Width > r.Width + m * 2) ? m : 0;
            int effMy = (wa.Height > r.Height + m * 2) ? m : 0;
            int minX = wa.Left + effM;
            int maxX = Math.Max(minX, wa.Right - r.Width - effM);
            int minY = wa.Top + effMy;
            int maxY = Math.Max(minY, wa.Bottom - r.Height - effMy);
            int x = Math.Max(minX, Math.Min(maxX, r.X));
            int y = Math.Max(minY, Math.Min(maxY, r.Y));
            return new Rectangle(x, y, r.Width, r.Height);
        }

        static Rectangle TryShiftAwayFromAvoidRects(Rectangle candidate, Rectangle wa, Rectangle[] avoidRects, AirPopEdge edge, int m) {
            if (avoidRects == null || avoidRects.Length == 0) return candidate;
            Rectangle cur = candidate;
            bool preferUp = edge == AirPopEdge.RightBottom || edge == AirPopEdge.LeftBottom;
            for (int i = 0; i < avoidRects.Length; i++) {
                Rectangle av = avoidRects[i];
                if (av.IsEmpty || !cur.IntersectsWith(av)) continue;
                int yUp = av.Top - cur.Height - 8;
                int yDown = av.Bottom + 8;
                Rectangle tryUp = ClampShiftToWorkArea(new Rectangle(cur.X, yUp, cur.Width, cur.Height), wa, m);
                Rectangle tryDown = ClampShiftToWorkArea(new Rectangle(cur.X, yDown, cur.Width, cur.Height), wa, m);
                long ovUp = TotalAvoidOverlapArea(tryUp, avoidRects);
                long ovDown = TotalAvoidOverlapArea(tryDown, avoidRects);
                if (preferUp) {
                    cur = ovUp <= ovDown ? tryUp : tryDown;
                } else {
                    cur = ovDown <= ovUp ? tryDown : tryUp;
                }
            }
            return cur;
        }

        static long TotalAvoidOverlapArea(Rectangle rect, Rectangle[] avoidRects) {
            if (avoidRects == null || avoidRects.Length == 0) return 0;
            long area = 0;
            for (int i = 0; i < avoidRects.Length; i++) {
                Rectangle inter = Rectangle.Intersect(rect, avoidRects[i]);
                if (!inter.IsEmpty && inter.Width > 0 && inter.Height > 0) {
                    area += (long)inter.Width * inter.Height;
                }
            }
            return area;
        }
    }

    // Deterministic Air-Pop lifecycle state machine:
    // - Auto-dismisses after 3.5s
    // - Pause-on-Hover freezes countdown; mouse leave resumes with 1.2s grace
    // - Manual close 'x' transitions straight to Exiting
    // - Hidden state requests zero timers (0% idle CPU)
    internal sealed class AirPopStateMachine {
        internal const double DefaultAutoDismissMs = 3500.0;
        internal const double HoverLeaveDismissMs = 1200.0;
        internal const double EnterDurationMs = 220.0;
        internal const double ExitDurationMs = 200.0;

        DateTime phaseStartUtc;
        DateTime dismissDeadlineUtc;
        bool hovered;

        internal AirPopPhase Phase { get; private set; }
        internal AirPopPayload Payload { get; private set; }
        internal bool IsHovered { get { return hovered; } }
        internal float SlideProgress { get; private set; }
        internal float OpacityProgress { get; private set; }
        internal bool NeedsAnimationFrame { get { return Phase == AirPopPhase.Entering || Phase == AirPopPhase.Exiting; } }
        internal bool NeedsTimer { get { return Phase == AirPopPhase.Entering || Phase == AirPopPhase.Exiting || (Phase == AirPopPhase.Visible && !hovered); } }

        internal int MillisecondsUntilDismiss(DateTime nowUtc) {
            if (Phase != AirPopPhase.Visible || hovered) return 0;
            double remaining = (dismissDeadlineUtc - nowUtc).TotalMilliseconds;
            if (remaining <= 16.0) return 16;
            if (remaining > 60000.0) return 60000;
            return (int)Math.Ceiling(remaining);
        }

        internal static bool ShouldTriggerForMicroEvent(string eventType) {
            if (String.IsNullOrWhiteSpace(eventType)) return false;
            string t = eventType.Trim().ToLowerInvariant();
            return t == "device_connected" || t == "charging_started";
        }

        // The payload owns a private copy of the device photo; nothing else will free it once the payload is gone.
        internal void ReleasePhoto() {
            if (Payload == null || Payload.DevicePhoto == null) return;
            Payload.DevicePhoto.Dispose();
            Payload.DevicePhoto = null;
        }

        internal void Show(AirPopPayload payload, DateTime nowUtc) {
            if (payload == null) return;
            if (!ReferenceEquals(Payload, payload)) ReleasePhoto();
            Payload = payload;
            hovered = false;
            Phase = AirPopPhase.Entering;
            phaseStartUtc = nowUtc;
            dismissDeadlineUtc = nowUtc.AddMilliseconds(EnterDurationMs + DefaultAutoDismissMs);
            SlideProgress = 0f;
            OpacityProgress = 0f;
        }

        internal void SetHovered(bool isHovered, DateTime nowUtc) {
            if (Phase == AirPopPhase.Hidden || Phase == AirPopPhase.Exiting) return;
            if (hovered == isHovered) return;
            hovered = isHovered;
            if (!hovered) {
                // Pause-on-Hover released: start 1.2s grace countdown before auto-dismiss.
                dismissDeadlineUtc = nowUtc.AddMilliseconds(HoverLeaveDismissMs);
            }
        }

        internal void DismissNow(DateTime nowUtc) {
            if (Phase == AirPopPhase.Hidden || Phase == AirPopPhase.Exiting) return;
            hovered = false;
            Phase = AirPopPhase.Exiting;
            phaseStartUtc = nowUtc;
        }

        internal bool Step(DateTime nowUtc) {
            if (Phase == AirPopPhase.Hidden) {
                SlideProgress = 0f;
                OpacityProgress = 0f;
                return false;
            }
            if (nowUtc < phaseStartUtc) {
                phaseStartUtc = nowUtc;
            }
            double elapsed = Math.Max(0.0, (nowUtc - phaseStartUtc).TotalMilliseconds);
            if (Phase == AirPopPhase.Entering) {
                float t = SkinAnimationMath.Clamp01((float)(elapsed / EnterDurationMs));
                SlideProgress = SkinAnimationMath.EaseOutCubic(t);
                OpacityProgress = SlideProgress;
                if (t >= 1f) {
                    Phase = AirPopPhase.Visible;
                    phaseStartUtc = nowUtc;
                    if (!hovered) {
                        dismissDeadlineUtc = nowUtc.AddMilliseconds(DefaultAutoDismissMs);
                    }
                }
                return true;
            }
            if (Phase == AirPopPhase.Visible) {
                SlideProgress = 1f;
                OpacityProgress = 1f;
                if (!hovered && nowUtc >= dismissDeadlineUtc) {
                    Phase = AirPopPhase.Exiting;
                    phaseStartUtc = nowUtc;
                }
                return true;
            }
            if (Phase == AirPopPhase.Exiting) {
                float t = SkinAnimationMath.Clamp01((float)(elapsed / ExitDurationMs));
                float remain = 1f - SkinAnimationMath.EaseInOutSine(t);
                SlideProgress = remain;
                OpacityProgress = remain;
                if (t >= 1f) {
                    Phase = AirPopPhase.Hidden;
                    ReleasePhoto();
                    Payload = null;
                    hovered = false;
                    SlideProgress = 0f;
                    OpacityProgress = 0f;
                    return false;
                }
                return true;
            }
            return false;
        }
    }

    internal static class AirPopRenderer {
        internal static Size ComputeLogicalSize(AirPopPayload payload) {
            bool hasBuds = payload != null && payload.Buds != null && payload.Buds.HasAnyReading;
            return hasBuds ? new Size(318, 114) : new Size(302, 86);
        }

        internal static RectangleF GetCloseButtonRect(SizeF size) {
            return new RectangleF(size.Width - 24f, 8f, 16f, 16f);
        }

        internal static void Paint(Graphics g, SizeF size, AirPopPayload payload, bool closeHovered, float animPhase) {
            Paint(g, size, payload, closeHovered, animPhase, new PluginAppearance(true, false));
        }

        // A translucent hairline or fill that reads on the card: white over night glass, ink over day glass.
        static Color Veil(bool day, int alpha) {
            return day ? Color.FromArgb(alpha, 30, 41, 59) : Color.FromArgb(alpha, 255, 255, 255);
        }

        static Color LevelColor(bool day, bool charging, int percent, Color normal) {
            if (charging) return day ? Color.FromArgb(255, 5, 150, 105) : Color.FromArgb(255, 52, 211, 153);
            if (percent <= 15) return day ? Color.FromArgb(255, 220, 38, 38) : Color.FromArgb(255, 239, 68, 68);
            return normal;
        }

        // Where every part of the card goes. The vector card uses the frozen v2.2 geometry; a v2.3 P2 shell lays the
        // photo tile into its left cavity and the text, battery and close hotspot into its right glass panel.
        internal struct AirPopLayout {
            internal RectangleF Card;
            internal ShellSpec Shell;
            internal RectangleF Stage;
            internal float TextX;
            internal float TitleRight;
            internal float TitleY;
            internal float SubY;
            internal RectangleF BarTrack;
            internal RectangleF PercentRect;
            internal float RingY;
            // Horizontal pitch of the three TWS rings (58 px wide each).
            internal float RingStep;
            internal RectangleF Close;
            internal RectangleF Plaque;
        }

        internal static AirPopLayout ComputeLayout(SizeF size, AirPopPayload payload) {
            bool hasBuds = payload != null && payload.Buds != null && payload.Buds.HasAnyReading;
            string tier = payload == null ? "free" : (payload.EntitlementTier ?? "free").Trim().ToLowerInvariant();
            var l = new AirPopLayout();
            l.Card = new RectangleF(
                SkinRenderer.AlignHalfPixel(1f),
                SkinRenderer.AlignHalfPixel(1f),
                Math.Max(4f, (float)Math.Floor(size.Width) - 2f),
                Math.Max(4f, (float)Math.Floor(size.Height) - 2f));
            l.Shell = ShellCatalog.Available(ShellCatalog.AirPopFor(ShellCatalog.RankForTier(tier), hasBuds));
            if (l.Shell == null) {
                l.Stage = new RectangleF(14f, hasBuds ? 18f : 14f, 56f, 56f);
                l.TextX = 82f;
                l.TitleRight = size.Width - 32f;
                l.TitleY = 13f;
                l.SubY = 33f;
                l.BarTrack = new RectangleF(l.TextX, 58f, size.Width - l.TextX - 32f - 46f, 7f);
                l.PercentRect = new RectangleF(size.Width - 60f, 51f, 46f, 20f);
                l.RingY = 55f;
                l.RingStep = 66f;
                l.Close = GetCloseButtonRect(size);
                l.Plaque = PlaqueRect(size, tier);
                return l;
            }
            RectangleF stage = l.Shell.Cavity(ShellCatalog.PopStage, l.Card);
            RectangleF panel = l.Shell.Cavity(ShellCatalog.PopPanel, l.Card);
            l.Stage = RectangleF.Inflate(stage, -4f, -4f);
            l.Close = new RectangleF(panel.Right - 21f, panel.Y + 4f, 16f, 16f);
            l.TextX = panel.X + 10f;
            l.TitleRight = l.Close.X - 4f;
            l.TitleY = panel.Y + 2f;
            l.SubY = l.TitleY + 17f;
            float barY = panel.Bottom - 15f;
            l.PercentRect = new RectangleF(panel.Right - 56f, barY - 7f, 46f, 20f);
            l.BarTrack = new RectangleF(l.TextX, barY, Math.Max(20f, l.PercentRect.X - 4f - l.TextX), 7f);
            l.RingY = l.SubY + 15f;
            l.RingStep = Math.Max(48f, Math.Min(66f, (panel.Right - 8f - l.TextX - 58f) / 2f));
            float w = tier == "trial" ? 94f : tier == "founder" ? 72f : 64f;
            l.Plaque = new RectangleF(panel.Right - 10f - w, l.SubY, w, 16f);
            return l;
        }

        // Close hotspot for hit-testing the card actually shown (shell cards keep it inside the glass panel).
        internal static RectangleF GetCloseButtonRect(SizeF size, AirPopPayload payload) {
            return ComputeLayout(size, payload).Close;
        }

        internal static void Paint(Graphics g, SizeF size, AirPopPayload payload, bool closeHovered, float animPhase, PluginAppearance look) {
            if (g == null || payload == null) return;
            bool day = !look.Dark;
            bool solid = look.HighContrast;
            AirPopLayout layout = ComputeLayout(size, payload);
            bool shellCard = layout.Shell != null;

            string tier = (payload.EntitlementTier ?? "free").Trim().ToLowerInvariant();
            bool isTrial = tier == "trial";
            bool isFounder = tier == "founder";
            bool isCoffee = tier == "coffee";
            bool isSupporter = tier == "supporter";
            bool isPaidOrTrial = isTrial || isSupporter || isCoffee || isFounder;
            bool hasPrismSweep = isTrial || isCoffee || isFounder;
            bool hasBuds = payload.Buds != null && payload.Buds.HasAnyReading;
            // Free cards follow the main app's v2.3 theme (ThemeTokens6); paid cards keep their collector materials.
            bool themed = !isPaidOrTrial && !solid;
            ThemeTokenSet tokens = look.Tokens;
            Color themedSurface = tokens.OpaqueSurface;

            Color ink = solid ? (day ? Color.Black : Color.White) : day ? Color.FromArgb(255, 15, 23, 42) : Color.FromArgb(255, 248, 250, 252);
            Color inkSoft = solid ? ink : day ? Color.FromArgb(255, 71, 85, 105) : Color.FromArgb(220, 148, 163, 184);
            Color gold = day ? Color.FromArgb(255, 161, 98, 7) : Color.FromArgb(255, 245, 208, 138);
            Color sky = day ? Color.FromArgb(255, 2, 132, 199) : Color.FromArgb(255, 56, 189, 248);
            if (themed) {
                ink = ThemeTokens6.MeetsAa(tokens.Ink, themedSurface) ? tokens.Ink : ink;
                Color sub = ThemeTokens6.Composite(tokens.SubInk, themedSurface);
                if (ThemeTokens6.MeetsAa(sub, themedSurface)) inkSoft = sub;
                Color blue = ThemeTokens6.Composite(tokens.Get(ThemeColor.Blue), themedSurface);
                if (ThemeTokens6.MeetsAaLarge(blue, themedSurface)) sky = blue;
            }
            if (shellCard && !solid) {
                // The shell's right panel is dark glass in every material, whatever the tone.
                ink = Color.FromArgb(255, 246, 243, 236);
                inkSoft = Color.FromArgb(230, 176, 184, 196);
                gold = Color.FromArgb(255, 245, 208, 138);
                sky = Color.FromArgb(255, 56, 189, 248);
                day = false;
            }
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            var rect = layout.Card;
            float radius = 16f;

            if (shellCard) {
                ShellCatalog.Draw(g, layout.Shell, rect, look);
                RectangleF panel = layout.Shell.Cavity(ShellCatalog.PopPanel, rect);
                using (var panelPath = SkinRenderer.RoundRect(panel.X, panel.Y, panel.Width, panel.Height, Math.Min(8f, panel.Height * 0.12f))) {
                    if (hasPrismSweep) DrawPrismSweepBand(g, panelPath, panel, animPhase, isFounder);
                    if (isFounder || (isTrial && payload.Charging)) DrawFounderAscendingGoldParticles(g, panelPath, panel, animPhase, payload.Charging || isFounder);
                }
            } else {
                using (var path = SkinRenderer.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius)) {
                    Color bg1 = solid ? (day ? Color.White : Color.Black)
                        : themed ? Color.FromArgb(day ? 242 : 232, themedSurface)
                        : day ? (isFounder ? Color.FromArgb(246, 255, 252, 244) : hasPrismSweep ? Color.FromArgb(244, 253, 253, 255) : Color.FromArgb(242, 252, 253, 255))
                        : isFounder ? Color.FromArgb(240, 22, 18, 12)
                        : (hasPrismSweep ? Color.FromArgb(236, 16, 19, 30) : Color.FromArgb(232, 18, 24, 34));
                    Color bg2 = solid ? bg1
                        : themed ? Color.FromArgb(day ? 244 : 236, ThemeTokens6.Composite(tokens.Get(ThemeColor.WellBackground), themedSurface))
                        : day ? (isFounder ? Color.FromArgb(248, 240, 226, 198) : hasPrismSweep ? Color.FromArgb(246, 233, 233, 246) : Color.FromArgb(244, 228, 235, 243))
                        : isFounder ? Color.FromArgb(244, 36, 28, 16)
                        : (hasPrismSweep ? Color.FromArgb(240, 26, 22, 42) : Color.FromArgb(236, 24, 32, 46));
                    using (var lgb = new LinearGradientBrush(rect, bg1, bg2, 138f)) {
                        g.FillPath(lgb, path);
                    }

                    // Subtle frosted noise texture cached once
                    var tex = SkinTextureCache.GetOrCreate("noise", isPaidOrTrial ? 0.14f : 0.10f, day);
                    if (tex != null && !solid) g.FillPath(tex, path);

                    // Coffee / Trial prism diagonal sweep sheen; Founder exclusive 18K ascending gold particles
                    if (hasPrismSweep) {
                        DrawPrismSweepBand(g, path, rect, animPhase, isFounder);
                    }
                    if (isFounder || (isTrial && payload.Charging)) {
                        DrawFounderAscendingGoldParticles(g, path, rect, animPhase, payload.Charging || isFounder);
                    }

                    // Dual-layer inner glass highlight
                    var innerRect = new RectangleF(rect.X + 1f, rect.Y + 1f, rect.Width - 2f, rect.Height - 2f);
                    using (var innerPath = SkinRenderer.RoundRect(innerRect.X, innerRect.Y, innerRect.Width, innerRect.Height, Math.Max(0f, radius - 1f)))
                    using (var rimPen = new Pen(day ? Color.FromArgb(200, 255, 255, 255) : isFounder ? Color.FromArgb(78, 245, 208, 138) : (isPaidOrTrial ? Color.FromArgb(48, 165, 243, 252) : Color.FromArgb(34, 255, 255, 255)), 1f)) {
                        g.DrawPath(rimPen, innerPath);
                    }

                    if (solid) {
                        using (var pen = new Pen(ink, 2f)) g.DrawPath(pen, path);
                    } else if (isFounder) {
                        using (var borderBrush = new LinearGradientBrush(rect, Color.FromArgb(240, 250, 204, 21), Color.FromArgb(235, 192, 132, 252), 24f + animPhase * 60f)) {
                            var cb = new ColorBlend(4) {
                                Colors = new[] {
                                    Color.FromArgb(245, 254, 240, 138),
                                    Color.FromArgb(240, 245, 158, 11),
                                    Color.FromArgb(235, 56, 189, 248),
                                    Color.FromArgb(245, 253, 224, 71)
                                },
                                Positions = new[] { 0f, 0.34f, 0.68f, 1f }
                            };
                            borderBrush.InterpolationColors = cb;
                            using (var pen = new Pen(borderBrush, 1.6f)) g.DrawPath(pen, path);
                        }
                    } else if (isCoffee || isTrial) {
                        using (var borderBrush = new LinearGradientBrush(rect, Color.FromArgb(220, 56, 189, 248), Color.FromArgb(220, 244, 114, 182), 28f + animPhase * 90f)) {
                            var cb = new ColorBlend(4) {
                                Colors = new[] {
                                    Color.FromArgb(225, 56, 189, 248),
                                    Color.FromArgb(225, 167, 139, 250),
                                    Color.FromArgb(225, 244, 114, 182),
                                    Color.FromArgb(230, 245, 208, 138)
                                },
                                Positions = new[] { 0f, 0.35f, 0.70f, 1f }
                            };
                            borderBrush.InterpolationColors = cb;
                            using (var pen = new Pen(borderBrush, 1.4f)) g.DrawPath(pen, path);
                        }
                    } else if (isSupporter) {
                        // Supporter tier: gentle breathing theme border
                        float breath = 0.55f + 0.45f * (float)(0.5 + 0.5 * Math.Sin(animPhase * Math.PI * 2.0));
                        Color supBorder = Color.FromArgb((int)Math.Round(130 + 90 * breath), day ? Color.FromArgb(202, 138, 4) : Color.FromArgb(245, 208, 138));
                        using (var pen = new Pen(supBorder, 1.3f)) g.DrawPath(pen, path);
                    } else if (themed) {
                        Color edge = tokens.Get(ThemeColor.CardBorder);
                        if (edge.A == 0) edge = tokens.Get(ThemeColor.Rule);
                        using (var pen = new Pen(edge.A == 0 ? (day ? Veil(true, 44) : Veil(false, 72)) : Color.FromArgb(Math.Max(72, (int)edge.A), edge), 1f)) g.DrawPath(pen, path);
                    } else {
                        using (var pen = new Pen(day ? Veil(true, 44) : Veil(false, 72), 1f)) g.DrawPath(pen, path);
                    }
                }
            }

            // Left device photo / vector icon stage
            var stageRect = layout.Stage;
            if (!shellCard) {
                using (var stagePath = SkinRenderer.RoundRect(stageRect.X, stageRect.Y, stageRect.Width, stageRect.Height, 12f)) {
                    using (var br = new SolidBrush(day ? Veil(true, 16) : Veil(false, 30))) g.FillPath(br, stagePath);
                    using (var pen = new Pen(day ? (isPaidOrTrial ? Color.FromArgb(120, 202, 138, 4) : Veil(true, 30))
                        : isFounder ? Color.FromArgb(92, 250, 204, 21) : (isPaidOrTrial ? Color.FromArgb(62, 245, 208, 138) : Color.FromArgb(32, 255, 255, 255)), 1f)) g.DrawPath(pen, stagePath);
                }
            }
            float photoSide = Math.Max(8f, Math.Min(stageRect.Width, stageRect.Height) - 10f);
            if (payload.DevicePhoto != null && payload.DevicePhoto.Width > 0 && payload.DevicePhoto.Height > 0) {
                double sc = Math.Min(photoSide / payload.DevicePhoto.Width, photoSide / payload.DevicePhoto.Height);
                float dw = Math.Max(1f, (float)(payload.DevicePhoto.Width * sc));
                float dh = Math.Max(1f, (float)(payload.DevicePhoto.Height * sc));
                g.DrawImage(payload.DevicePhoto, new RectangleF(stageRect.X + (stageRect.Width - dw) / 2f, stageRect.Y + (stageRect.Height - dh) / 2f, dw, dh));
            } else {
                float glyph = Math.Max(8f, Math.Min(stageRect.Width, stageRect.Height) / 2f);
                DrawDeviceGlyph(g, payload.DeviceKind, new RectangleF(stageRect.X + (stageRect.Width - glyph) / 2f, stageRect.Y + (stageRect.Height - glyph) / 2f, glyph, glyph),
                    isPaidOrTrial ? gold : shellCard ? ink : themed ? ink : day ? Color.FromArgb(255, 51, 65, 85) : Color.FromArgb(255, 226, 232, 240));
            }

            // Header name & subtitle
            string title = SkinSecurity.SanitizeUntrustedText(payload.DeviceName ?? PluginText.T("无线外设"), 28);
            bool pluggedIn = String.Equals(payload.EventType, "charging_started", StringComparison.OrdinalIgnoreCase);
            string eventLabel = pluggedIn ? PluginText.T("已接通电源 · 充电中")
                : String.Equals(payload.EventType, "battery_full", StringComparison.OrdinalIgnoreCase) ? PluginText.T("✓ 电量已充满")
                : PluginText.T("● 设备已连接");
            float textX = layout.TextX;
            float textW = layout.TitleRight - textX;
            DrawText(g, title, new RectangleF(textX, layout.TitleY, textW, 20f), 13f, true, ink, StringAlignment.Near);
            Color subCol = payload.Charging ? LevelColor(day, true, 100, sky) : inkSoft;
            string plaqueText = FormatPlaqueLabel(payload);
            RectangleF plaqueRect = layout.Plaque;
            float subW = plaqueText.Length == 0 ? textW : plaqueRect.X - 6f - textX;
            float boltW = pluggedIn && VectorIconRegistry.Draw(g, "bolt", new RectangleF(textX, layout.SubY + 2f, 12f, 12f), subCol, IconRenderMode.Duotone) ? 12f : 0f;
            DrawText(g, eventLabel, new RectangleF(textX + boltW, layout.SubY, subW - boltW, 16f), 10.5f, false, subCol, StringAlignment.Near);

            // Battery content: TWS triple rings OR single progress bar + percent
            if (hasBuds) {
                float ringY = layout.RingY;
                DrawBudRing(g, new RectangleF(textX, ringY, 58f, 44f), "L", payload.Buds.Left, payload.Buds.LeftCharging, day, ink, inkSoft, sky);
                DrawBudRing(g, new RectangleF(textX + layout.RingStep, ringY, 58f, 44f), "R", payload.Buds.Right, payload.Buds.RightCharging, day, ink, inkSoft, sky);
                DrawBudRing(g, new RectangleF(textX + layout.RingStep * 2f, ringY, 58f, 44f), PluginText.T("仓"), payload.Buds.Case, payload.Buds.CaseCharging, day, ink, inkSoft, sky);
            } else {
                int pct = payload.Percent.HasValue ? Math.Max(0, Math.Min(100, payload.Percent.Value)) : 0;
                string pctStr = payload.Percent.HasValue ? (pct.ToString(CultureInfo.InvariantCulture) + "%") : "--";
                Color barCol = LevelColor(day, payload.Charging, pct, isPaidOrTrial ? gold : sky);
                var barTrack = layout.BarTrack;
                using (var tp = SkinRenderer.RoundRect(barTrack.X, barTrack.Y, barTrack.Width, barTrack.Height, 3.5f))
                using (var tb = new SolidBrush(day ? Veil(true, 34) : Veil(false, 52))) g.FillPath(tb, tp);
                if (payload.Percent.HasValue && pct > 0) {
                    float fw = Math.Max(6f, barTrack.Width * pct / 100f);
                    using (var fp = SkinRenderer.RoundRect(barTrack.X, barTrack.Y, fw, barTrack.Height, 3.5f))
                    using (var fb = new SolidBrush(barCol)) g.FillPath(fb, fp);
                }
                DrawText(g, pctStr, layout.PercentRect, 13.5f, true, barCol, StringAlignment.Far);
            }

            // Tier plaque at the right end of the status row: clear of the photo tile, close button and battery bar.
            if (plaqueText.Length > 0) {
                using (var bp = SkinRenderer.RoundRect(plaqueRect.X, plaqueRect.Y, plaqueRect.Width, plaqueRect.Height, plaqueRect.Height / 2f)) {
                    Color pBg = day ? (isFounder ? Color.FromArgb(235, 250, 232, 184) : Color.FromArgb(225, 250, 243, 224)) : isFounder ? Color.FromArgb(215, 56, 40, 12) : Color.FromArgb(190, 32, 28, 22);
                    Color pStroke = day ? Color.FromArgb(200, 180, 120, 10) : isFounder ? Color.FromArgb(225, 250, 204, 21) : Color.FromArgb(180, 245, 208, 138);
                    using (var fill = new SolidBrush(pBg)) g.FillPath(fill, bp);
                    using (var pen = new Pen(pStroke, 0.9f)) g.DrawPath(pen, bp);
                }
                DrawText(g, plaqueText, plaqueRect, 10f, true, day ? Color.FromArgb(255, 113, 63, 18) : isFounder ? Color.FromArgb(255, 254, 249, 195) : Color.FromArgb(255, 254, 243, 199), StringAlignment.Center);
            }

            // Subtle top-right '×' close hotspot
            var closeRect = layout.Close;
            if (closeHovered) {
                using (var cb = new SolidBrush(Veil(day, day ? 32 : 58))) {
                    g.FillEllipse(cb, closeRect);
                }
            }
            using (var xPen = new Pen(closeHovered ? ink : day ? Color.FromArgb(170, 71, 85, 105) : Color.FromArgb(145, 203, 213, 225), 1.3f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                float pad = 4.6f;
                g.DrawLine(xPen, closeRect.Left + pad, closeRect.Top + pad, closeRect.Right - pad, closeRect.Bottom - pad);
                g.DrawLine(xPen, closeRect.Right - pad, closeRect.Top + pad, closeRect.Left + pad, closeRect.Bottom - pad);
            }
        }

        internal static RectangleF PlaqueRect(SizeF size, string tier) {
            float w = tier == "trial" ? 94f : tier == "founder" ? 72f : 64f;
            return new RectangleF(size.Width - 14f - w, 33f, w, 16f);
        }

        // What the card shows. A bare member number means nothing to a reader, so paid tiers carry their name.
        internal static string FormatPlaqueLabel(AirPopPayload payload) {
            string raw = FormatTierPlaqueText(payload);
            if (raw.Length == 0) return "";
            string tier = (payload.EntitlementTier ?? "").Trim().ToLowerInvariant();
            return tier == "founder" ? PluginText.T("曜金会员") : tier == "coffee" ? PluginText.T("咖啡会员") : raw;
        }

        internal static string FormatTierPlaqueText(AirPopPayload payload) {
            if (payload == null) return "";
            string tier = (payload.EntitlementTier ?? "free").Trim().ToLowerInvariant();
            if (tier == "trial") {
                return !String.IsNullOrEmpty(payload.TrialBadgeText)
                    ? payload.TrialBadgeText
                    : SkinEntitlementGate.FormatTrialBadge(payload.TrialRemainingSeconds);
            }
            string num = !String.IsNullOrWhiteSpace(payload.MemberNo) ? payload.MemberNo.Trim().ToUpperInvariant() : "NO.001";
            if (tier == "founder") return "FOUNDER " + num;
            if (tier == "coffee") return num;
            if (tier == "supporter") return PluginText.T("支持者");
            return "";
        }

        static void DrawPrismSweepBand(Graphics g, GraphicsPath clipPath, RectangleF rect, float phase, bool goldTint) {
            var saved = g.Save();
            try {
                g.SetClip(clipPath);
                float sweepX = rect.Left - rect.Width * 0.3f + (rect.Width * 1.4f) * (phase % 1f);
                var band = new RectangleF(sweepX, rect.Top, rect.Width * 0.42f, rect.Height);
                Color mid = goldTint ? Color.FromArgb(46, 253, 224, 71) : Color.FromArgb(36, 167, 139, 250);
                using (var lgb = new LinearGradientBrush(band, Color.FromArgb(0, 56, 189, 248), Color.FromArgb(0, 244, 114, 182), 18f)) {
                    lgb.InterpolationColors = new ColorBlend(3) {
                        Colors = new[] { Color.FromArgb(0, mid), mid, Color.FromArgb(0, mid) },
                        Positions = new[] { 0f, 0.5f, 1f }
                    };
                    g.FillRectangle(lgb, band);
                }
            } finally {
                g.Restore(saved);
            }
        }

        static void DrawFounderAscendingGoldParticles(Graphics g, GraphicsPath clipPath, RectangleF rect, float phase, bool intense) {
            var saved = g.Save();
            try {
                g.SetClip(clipPath);
                float[,] seeds = {
                    { 0.14f, 0.20f, 2.6f }, { 0.30f, 0.55f, 2.0f }, { 0.48f, 0.80f, 2.8f },
                    { 0.64f, 0.32f, 2.2f }, { 0.78f, 0.68f, 2.5f }, { 0.89f, 0.42f, 1.9f },
                    { 0.22f, 0.90f, 2.1f }
                };
                int count = intense ? 7 : 5;
                for (int i = 0; i < count; i++) {
                    float life = (phase + seeds[i, 1]) % 1f;
                    float py = rect.Bottom - 6f - life * (rect.Height - 12f);
                    float px = rect.Left + rect.Width * seeds[i, 0] + (float)Math.Sin(life * Math.PI * 2.0 + i) * 3.2f;
                    float sz = seeds[i, 2] * (0.7f + 0.3f * (1f - life));
                    float env = (float)Math.Sin(life * Math.PI);
                    int a = Math.Max(30, Math.Min(245, (int)Math.Round(env * (intense ? 235 : 175))));
                    using (var br = new SolidBrush(Color.FromArgb(a, 253, 224, 110))) {
                        g.FillEllipse(br, px, py, sz, sz);
                    }
                }
            } finally {
                g.Restore(saved);
            }
        }

        static void DrawBudRing(Graphics g, RectangleF area, string label, int? percent, bool charging, bool day, Color ink, Color inkSoft, Color sky) {
            float d = 28f;
            var ringRect = new RectangleF(area.X + (area.Width - d) / 2f, area.Y, d, d);
            using (var trackPen = new Pen(day ? Veil(true, 38) : Veil(false, 60), 3f)) {
                g.DrawEllipse(trackPen, ringRect);
            }
            if (percent.HasValue) {
                int p = Math.Max(0, Math.Min(100, percent.Value));
                Color c = LevelColor(day, charging, p, sky);
                using (var arcPen = new Pen(c, 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                    g.DrawArc(arcPen, ringRect, -90f, 360f * p / 100f);
                }
            }
            string center = percent.HasValue ? percent.Value.ToString(CultureInfo.InvariantCulture) : "--";
            DrawText(g, center, ringRect, 9f, true, ink, StringAlignment.Center);
            DrawText(g, label, new RectangleF(area.X, area.Y + 30f, area.Width, 14f), 9f, false, inkSoft, StringAlignment.Center);
            if (charging) {
                float labelW;
                using (var font = SkinRenderer.CreateFontSafe("Segoe UI", 9f, false)) labelW = g.MeasureString(label, font).Width;
                VectorIconRegistry.Draw(g, "bolt", new RectangleF(area.X + (area.Width + labelW) / 2f - 1f, area.Y + 32f, 10f, 10f), LevelColor(day, true, 100, sky), IconRenderMode.Duotone);
            }
        }

        internal static void DrawDeviceGlyph(Graphics g, string kind, RectangleF r, Color color) {
            // v2.3 D1 icon library first (mouse / keyboard / headset / earbuds / gamepad / speaker / ...), so the card
            // matches the main app; unknown kinds keep the hand-drawn glyphs below.
            string iconId = VectorIconRegistry.ForDeviceKind(kind);
            if (iconId != null && VectorIconRegistry.Draw(g, iconId, r, color, IconRenderMode.Duotone)) return;
            string k = (kind ?? "device").Trim().ToLowerInvariant();
            using (var pen = new Pen(color, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) {
                if (k == "mouse") {
                    using (var p = SkinRenderer.RoundRect(r.X + 6f, r.Y + 2f, r.Width - 12f, r.Height - 4f, 8f)) g.DrawPath(pen, p);
                    g.DrawLine(pen, r.X + r.Width / 2f, r.Y + 7f, r.X + r.Width / 2f, r.Y + 12f);
                } else if (k == "keyboard") {
                    using (var p = SkinRenderer.RoundRect(r.X + 2f, r.Y + 6f, r.Width - 4f, r.Height - 12f, 3f)) g.DrawPath(pen, p);
                    g.DrawLine(pen, r.X + 7f, r.Y + r.Height - 10f, r.Right - 7f, r.Y + r.Height - 10f);
                } else if (k == "headset" || k == "earbuds") {
                    g.DrawArc(pen, r.X + 3f, r.Y + 3f, r.Width - 6f, r.Height - 6f, 180f, 180f);
                    using (var lp = SkinRenderer.RoundRect(r.X + 3f, r.Y + 14f, 6f, 10f, 2f)) g.DrawPath(pen, lp);
                    using (var rp = SkinRenderer.RoundRect(r.Right - 9f, r.Y + 14f, 6f, 10f, 2f)) g.DrawPath(pen, rp);
                } else if (k == "gamepad" || k == "controller") {
                    float bodyX = r.X + r.Width * 0.08f;
                    float bodyY = r.Y + r.Height * 0.22f;
                    float bodyW = r.Width * 0.84f;
                    float bodyH = r.Height * 0.56f;
                    using (var p = SkinRenderer.RoundRect(bodyX, bodyY, bodyW, bodyH, bodyH * 0.48f)) g.DrawPath(pen, p);
                    float dpadCx = r.X + r.Width * 0.32f;
                    float dpadCy = r.Y + r.Height * 0.50f;
                    float arm = Math.Max(2f, r.Width * 0.09f);
                    g.DrawLine(pen, dpadCx - arm, dpadCy, dpadCx + arm, dpadCy);
                    g.DrawLine(pen, dpadCx, dpadCy - arm, dpadCx, dpadCy + arm);
                    float dot = Math.Max(1.8f, r.Width * 0.095f);
                    using (var br = new SolidBrush(color)) {
                        g.FillEllipse(br, r.X + r.Width * 0.65f - dot / 2f, r.Y + r.Height * 0.42f - dot / 2f, dot, dot);
                        g.FillEllipse(br, r.X + r.Width * 0.74f - dot / 2f, r.Y + r.Height * 0.56f - dot / 2f, dot, dot);
                    }
                } else {
                    g.DrawArc(pen, r.X + 4f, r.Y + 4f, r.Width - 8f, r.Height - 8f, -50f, 280f);
                    g.DrawLine(pen, r.X + r.Width / 2f, r.Y + 2f, r.X + r.Width / 2f, r.Y + 13f);
                }
            }
        }

        static void DrawText(Graphics g, string text, RectangleF rect, float px, bool bold, Color color, StringAlignment align) {
            using (var font = SkinRenderer.CreateFontSafe("Segoe UI", px, bold))
            using (var br = new SolidBrush(color))
            using (var sf = new StringFormat { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                g.DrawString(text ?? "", font, br, rect, sf);
            }
        }
    }

    internal sealed class AirPopWindow : Form {
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;
        const int WM_DISPLAYCHANGE = 0x007E;
        const int WM_DPICHANGED = 0x02E0;

        readonly DibLayeredSurface surface = new DibLayeredSurface();
        readonly AirPopStateMachine stateMachine = new AirPopStateMachine();
        readonly Timer tickTimer = new Timer { Interval = 16 };

        Size logicalSize = new Size(302, 86);
        Rectangle targetPhysicalRect;
        AirPopEdge resolvedEdge = AirPopEdge.RightBottom;
        float dpiScale = 1f;
        bool closeHovered;
        float dustPhase;
        bool allowClose;
        bool disposed;

        internal bool IsTimerRunning { get { return tickTimer.Enabled; } }
        internal int CurrentTimerInterval { get { return tickTimer.Interval; } }
        internal AirPopPhase CurrentPhase { get { return stateMachine.Phase; } }
        internal AirPopStateMachine StateMachine { get { return stateMachine; } }
        internal Func<PluginAppearance> AppearanceSource;
        PluginAppearance look = new PluginAppearance(true, false);
        string placementMonitor = "";
        Rectangle[] placementAvoid;
        AirPopEdge placementEdge = AirPopEdge.RightBottom;
        internal Rectangle TargetPhysicalRect { get { return targetPhysicalRect; } }

        internal AirPopWindow() {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Name = "MyFinderAirPopWindow";

            tickTimer.Tick += delegate {
                StepFrame(DateTime.UtcNow);
            };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
                return cp;
            }
        }

        internal void AllowClose() { allowClose = true; }

        protected override void OnFormClosing(FormClosingEventArgs e) {
            if (!allowClose && e.CloseReason == CloseReason.UserClosing) {
                e.Cancel = true;
                return;
            }
            base.OnFormClosing(e);
        }

        internal void ShowForPayload(AirPopPayload payload, Screen targetScreen, Rectangle[] avoidRects = null, AirPopEdge preferredEdge = AirPopEdge.RightBottom) {
            ShowForPayload(payload, targetScreen, avoidRects, preferredEdge, DateTime.UtcNow);
        }

        internal void ShowForPayload(AirPopPayload payload, Screen targetScreen, Rectangle[] avoidRects, AirPopEdge preferredEdge, DateTime nowUtc) {
            if (disposed || IsDisposed || payload == null) return;
            Screen scr = targetScreen ?? Screen.PrimaryScreen;
            placementMonitor = scr != null ? scr.DeviceName ?? "" : "";
            placementAvoid = avoidRects;
            placementEdge = preferredEdge;
            look = ResolveLook();
            Place(payload, scr);
            closeHovered = false;
            bool cursorInside = Visible && targetPhysicalRect.Contains(Cursor.Position);
            stateMachine.Show(payload, nowUtc);
            if (cursorInside) stateMachine.SetHovered(true, nowUtc);
            if (!Visible) Show();
            SyncTimerForPhase(nowUtc);
            RenderFrame();
        }

        PluginAppearance ResolveLook() {
            var source = AppearanceSource;
            return source != null ? source() : new PluginAppearance(true, false);
        }

        internal void SyncAppearance() {
            if (disposed || IsDisposed || stateMachine.Phase == AirPopPhase.Hidden) return;
            var next = ResolveLook();
            if (next.SameAs(look)) return;
            look = next;
            RenderFrame();
        }

        // Works out size, scale and position from the screen as it is now; also used when the display changes while a card is up.
        void Place(AirPopPayload payload, Screen scr) {
            Rectangle[] avoidRects = placementAvoid;
            AirPopEdge preferredEdge = placementEdge;
            Rectangle wa = scr != null ? scr.WorkingArea : new Rectangle(0, 0, 1920, 1040);
            logicalSize = AirPopRenderer.ComputeLogicalSize(payload);
            dpiScale = NativeDpi.ScaleAt(new Point(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2));
            if (wa.Width > 80 && logicalSize.Width * dpiScale > wa.Width - 16) {
                float fit = Math.Max(0.55f, (wa.Width - 16f) / Math.Max(1f, logicalSize.Width * dpiScale));
                logicalSize = new Size(Math.Max(120, (int)Math.Round(logicalSize.Width * fit)), Math.Max(48, (int)Math.Round(logicalSize.Height * fit)));
            }
            targetWorkArea = wa;
            Size physSize = DibLayeredSurface.ComputePhysicalSize(logicalSize, dpiScale);
            targetPhysicalRect = AirPopPlacement.ComputeSafeRect(physSize, wa, avoidRects, preferredEdge, out resolvedEdge);
        }

        internal void ReplaceOnDisplayChange() {
            if (disposed || IsDisposed || stateMachine.Payload == null || stateMachine.Phase == AirPopPhase.Hidden) return;
            Screen target = null;
            foreach (Screen s in Screen.AllScreens) if (String.Equals(s.DeviceName, placementMonitor, StringComparison.OrdinalIgnoreCase)) target = s;
            Place(stateMachine.Payload, target ?? Screen.PrimaryScreen);
            RenderFrame();
        }

        internal void RefreshLanguage() {
            if (!disposed && !IsDisposed && stateMachine.Phase != AirPopPhase.Hidden) RenderFrame();
        }

        internal void RefreshEntitlement(string tier, int trialRemSeconds, string trialBadgeText, string memberNo, DateTime nowUtc) {
            if (disposed || IsDisposed || stateMachine.Payload == null || stateMachine.Phase == AirPopPhase.Hidden) return;
            var p = stateMachine.Payload;
            if (String.Equals(p.EntitlementTier, tier, StringComparison.OrdinalIgnoreCase)
                && String.Equals(p.MemberNo ?? "", memberNo ?? "", StringComparison.Ordinal)
                && p.TrialRemainingSeconds == trialRemSeconds
                && String.Equals(p.TrialBadgeText, trialBadgeText, StringComparison.Ordinal)) return;
            p.EntitlementTier = tier ?? "free";
            p.TrialRemainingSeconds = Math.Max(0, trialRemSeconds);
            p.TrialBadgeText = trialBadgeText ?? "";
            p.MemberNo = memberNo ?? "";
            RenderFrame();
        }

        Rectangle targetWorkArea;

        void DisposePayloadPhoto() { stateMachine.ReleasePhoto(); }

        void SyncTimerForPhase(DateTime nowUtc) {
            if (disposed || IsDisposed || stateMachine.Phase == AirPopPhase.Hidden) {
                if (tickTimer.Enabled) tickTimer.Stop();
                return;
            }
            if (stateMachine.NeedsAnimationFrame) {
                if (tickTimer.Interval != 16) tickTimer.Interval = 16;
                if (!tickTimer.Enabled) tickTimer.Start();
                return;
            }
            if (stateMachine.IsHovered) {
                if (tickTimer.Enabled) tickTimer.Stop();
                return;
            }
            int waitMs = stateMachine.MillisecondsUntilDismiss(nowUtc);
            if (tickTimer.Enabled) tickTimer.Stop();
            tickTimer.Interval = Math.Max(16, waitMs);
            tickTimer.Start();
        }

        internal void ApplyHoverState(bool isHovered, DateTime nowUtc) {
            if (disposed || IsDisposed) return;
            stateMachine.SetHovered(isHovered, nowUtc);
            SyncTimerForPhase(nowUtc);
        }

        internal void StepFrame(DateTime nowUtc) {
            if (disposed || IsDisposed) {
                if (tickTimer.Enabled) tickTimer.Stop();
                DisposePayloadPhoto();
                return;
            }
            AirPopPhase prevPhase = stateMachine.Phase;
            bool active = stateMachine.Step(nowUtc);
            if (!active) {
                if (tickTimer.Enabled) tickTimer.Stop();
                DisposePayloadPhoto();
                if (Visible) Hide();
                return;
            }
            if (stateMachine.NeedsAnimationFrame) {
                dustPhase = (dustPhase + 0.015f) % 1f;
            }
            SyncTimerForPhase(nowUtc);
            if (stateMachine.NeedsAnimationFrame || prevPhase != stateMachine.Phase) {
                RenderFrame();
            }
        }

        void RenderFrame() {
            if (disposed || IsDisposed || !IsHandleCreated || stateMachine.Payload == null) return;
            Point pos = AirPopPlacement.ApplySlideOffset(targetPhysicalRect, resolvedEdge, stateMachine.SlideProgress, 36, targetWorkArea.IsEmpty ? (Rectangle?)null : targetWorkArea);
            byte alpha = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(stateMachine.OpacityProgress * 255f)));
            var payload = stateMachine.Payload;
            try {
                surface.Commit(Handle, pos, logicalSize, dpiScale, alpha, delegate(Graphics g, SizeF sz) {
                    AirPopRenderer.Paint(g, sz, payload, closeHovered, dustPhase, look);
                });
            } catch (Exception ex) {
                SkinPluginContext.LogPluginError("airpop_render", ex);
            }
        }

        PointF ScreenToLogical(Point clientPt) {
            float s = dpiScale > 0.1f ? dpiScale : 1f;
            return new PointF(clientPt.X / s, clientPt.Y / s);
        }

        protected override void OnMouseEnter(EventArgs e) {
            base.OnMouseEnter(e);
            ApplyHoverState(true, DateTime.UtcNow);
        }

        protected override void OnMouseLeave(EventArgs e) {
            base.OnMouseLeave(e);
            closeHovered = false;
            ApplyHoverState(false, DateTime.UtcNow);
            RenderFrame();
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            base.OnMouseMove(e);
            ApplyHoverState(true, DateTime.UtcNow);
            bool nextClose = AirPopRenderer.GetCloseButtonRect(logicalSize, stateMachine.Payload).Contains(ScreenToLogical(e.Location));
            if (nextClose != closeHovered) {
                closeHovered = nextClose;
                Cursor = closeHovered ? Cursors.Hand : Cursors.Default;
                RenderFrame();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && AirPopRenderer.GetCloseButtonRect(logicalSize, stateMachine.Payload).Contains(ScreenToLogical(e.Location))) {
                DateTime now = DateTime.UtcNow;
                stateMachine.DismissNow(now);
                SyncTimerForPhase(now);
                RenderFrame();
            }
        }

        protected override void WndProc(ref Message m) {
            if (m.Msg == WM_MOUSEACTIVATE) {
                m.Result = new IntPtr(MA_NOACTIVATE);
                return;
            }
            if (m.Msg == WM_DPICHANGED) {
                m.Result = IntPtr.Zero;
                ReplaceOnDisplayChange();
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == WM_DISPLAYCHANGE) ReplaceOnDisplayChange();
            else if (PluginThemeResolver.IsAppearanceMessage(m.Msg)) SyncAppearance();
        }

        protected override void Dispose(bool disposing) {
            if (disposed) return;
            disposed = true;
            if (disposing) {
                tickTimer.Stop();
                tickTimer.Dispose();
                DisposePayloadPhoto();
                surface.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
