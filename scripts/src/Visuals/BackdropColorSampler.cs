using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using AtkBattery;
using Microsoft.Win32;

namespace AtkBatteryTray {
    internal sealed class BackdropSample {
        internal Color AverageColor;
        internal double RelativeLuminance;
        internal double SpatialVariance;
        internal bool IsDarkBackdrop;
        internal bool IsHighVariance;
        internal bool FromScreenSample;
        internal bool AccentColorized;
    }

    internal sealed class SurfaceBlendColors {
        internal Color PlateFill;
        internal Color PlateBorder;
        internal Color TopRim;
        internal bool DarkInk;
        internal bool NeedsTextScrim;
        internal Color ScrimColor;
    }

    // Event-driven 300ms debouncer for backdrop sampling (0% idle CPU).
    internal sealed class BackdropSampleDebouncer {
        internal const int DefaultDebounceMs = 300;
        readonly int debounceMs;
        bool pending;
        DateTime lastTriggerUtc;

        internal BackdropSampleDebouncer(int debounceMs = DefaultDebounceMs) {
            this.debounceMs = Math.Max(50, debounceMs);
        }

        internal bool Pending { get { return pending; } }

        internal void Request(DateTime nowUtc) {
            pending = true;
            lastTriggerUtc = nowUtc;
        }

        internal void Cancel() {
            pending = false;
        }

        internal bool TryConsume(DateTime nowUtc) {
            if (!pending) return false;
            if (nowUtc < lastTriggerUtc) {
                lastTriggerUtc = nowUtc;
                return false;
            }
            if ((nowUtc - lastTriggerUtc).TotalMilliseconds < debounceMs) return false;
            pending = false;
            return true;
        }

        internal void Reset() {
            pending = false;
            lastTriggerUtc = DateTime.MinValue;
        }
    }

    // Flicker-free event-driven backdrop color & luminance sampler for TaskbarBatteryOverlay,
    // DesktopWidget, and TrayGlyph. Never enables SetWindowCompositionAttribute Acrylic on
    // WS_EX_LAYERED/UpdateLayeredWindow surfaces and never hides own windows while sampling.
    internal static class BackdropColorSampler {
        internal const int WmDwmColorizationColorChanged = 0x0320;
        internal const int WmThemeChanged = 0x031A;
        internal const double DarkLuminanceThreshold = 0.48;
        internal const double DarkToLightThreshold = 0.52;
        internal const double LightToDarkThreshold = 0.44;
        internal const double HighVarianceThreshold = 0.14;

        internal static bool ResolveIsDarkWithHysteresis(double relativeLuminance, bool? previousIsDark) {
            if (Double.IsNaN(relativeLuminance) || Double.IsInfinity(relativeLuminance)) {
                return previousIsDark ?? true;
            }
            if (previousIsDark.HasValue) {
                return previousIsDark.Value
                    ? relativeLuminance < DarkToLightThreshold
                    : relativeLuminance < LightToDarkThreshold;
            }
            return relativeLuminance < DarkLuminanceThreshold;
        }

        internal static Color DecodeDwmAccentAbgr(uint abgr) {
            int r = (int)(abgr & 0xFF);
            int g = (int)((abgr >> 8) & 0xFF);
            int b = (int)((abgr >> 16) & 0xFF);
            return Color.FromArgb(255, r, g, b);
        }

        internal static Color DecodeDwmColorizationArgb(uint argb) {
            int r = (int)((argb >> 16) & 0xFF);
            int g = (int)((argb >> 8) & 0xFF);
            int b = (int)(argb & 0xFF);
            return Color.FromArgb(255, r, g, b);
        }

        internal static readonly string[] SurfaceModeKeys = { "auto_blend", "transparent", "card" };
        internal static readonly string[] SurfaceModeNames = { "自动融合", "全透明", "纯平卡片" };

        static readonly object cacheGate = new object();
        static BackdropSample cachedTaskbarSample;
        static DateTime cachedTaskbarSampleAtUtc = DateTime.MinValue;

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DeleteDC(IntPtr hDC);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr CreateCompatibleBitmap(IntPtr hDC, int nWidth, int nHeight);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SelectObject(IntPtr hDC, IntPtr hgdiobj);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines, byte[] lpvBits, ref BITMAPINFO lpbi, uint uUsage);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        const uint GA_ROOT = 2;
        const int SRCCOPY = 0x00CC0020;

        [StructLayout(LayoutKind.Sequential)]
        struct POINT {
            internal int X;
            internal int Y;
        }

        // Test hook for deterministic occlusion verification without moving desktop windows.
        internal static Func<Rectangle, bool> StripOwnerCheckOverride;

        internal static bool IsTaskbarOrShellClassName(string className) {
            return DesktopDisplayWatch.IsTaskbarClassName(className)
                || DesktopDisplayWatch.IsShellClassName(className);
        }

        internal static bool IsStripCoveredByTaskbar(Rectangle strip) {
            if (strip.Width <= 0 || strip.Height <= 0) return false;
            var hook = StripOwnerCheckOverride;
            if (hook != null) return hook(strip);
            int y = strip.Top + strip.Height / 2;
            int[] xs = {
                strip.Left + Math.Min(2, Math.Max(0, strip.Width - 1)),
                strip.Left + strip.Width / 2,
                strip.Right - Math.Min(3, Math.Max(1, strip.Width))
            };
            var sb = new StringBuilder(128);
            for (int i = 0; i < xs.Length; i++) {
                IntPtr hit = WindowFromPoint(new POINT { X = xs[i], Y = y });
                if (hit == IntPtr.Zero) return false;
                IntPtr root = GetAncestor(hit, GA_ROOT);
                if (root == IntPtr.Zero) root = hit;
                sb.Length = 0;
                int len = GetClassName(root, sb, sb.Capacity);
                if (len <= 0) return false;
                if (!IsTaskbarOrShellClassName(sb.ToString())) return false;
            }
            return true;
        }

        // Defers a sudden polarity flip away from the OS taskbar theme when neither the system
        // theme nor DWM accent mode changed, preventing transient popup/fade frames from sticking.
        internal static bool ShouldDeferPolarityFlip(BackdropSample previous, BackdropSample candidate, bool systemTaskbarDark, bool lastSystemTaskbarDark) {
            if (previous == null || candidate == null || !candidate.FromScreenSample) return false;
            if (previous.IsDarkBackdrop == candidate.IsDarkBackdrop) return false;
            if (systemTaskbarDark != lastSystemTaskbarDark) return false;
            if (previous.AccentColorized != candidate.AccentColorized) return false;
            return candidate.IsDarkBackdrop != systemTaskbarDark;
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

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFO {
            internal BITMAPINFOHEADER bmiHeader;
            internal uint bmiColors;
        }

        internal static string NormalizeSurfaceMode(string raw) {
            if (String.Equals(raw, "transparent", StringComparison.OrdinalIgnoreCase)) return "transparent";
            if (String.Equals(raw, "card", StringComparison.OrdinalIgnoreCase)) return "card";
            return "auto_blend";
        }

        internal static string NormalizeHexColor(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim();
            if (s.StartsWith("#", StringComparison.Ordinal)) s = s.Substring(1);
            if (s.Length != 6) return null;
            for (int i = 0; i < 6; i++) {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return null;
            }
            return "#" + s.ToUpperInvariant();
        }

        internal static bool TryParseHexColor(string raw, out Color color) {
            color = Color.Empty;
            string norm = NormalizeHexColor(raw);
            if (norm == null) return false;
            int r = Convert.ToInt32(norm.Substring(1, 2), 16);
            int g = Convert.ToInt32(norm.Substring(3, 2), 16);
            int b = Convert.ToInt32(norm.Substring(5, 2), 16);
            color = Color.FromArgb(255, r, g, b);
            return true;
        }

        internal static double LinearizeChannel(byte channel) {
            double s = channel / 255.0;
            return s <= 0.03928 ? (s / 12.92) : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        // Exact WCAG 2.1 relative luminance L in [0, 1].
        internal static double ComputeRelativeLuminance(Color c) {
            return 0.2126 * LinearizeChannel(c.R)
                 + 0.7152 * LinearizeChannel(c.G)
                 + 0.0722 * LinearizeChannel(c.B);
        }

        internal static double ComputeContrastRatio(Color a, Color b) {
            double l1 = ComputeRelativeLuminance(a);
            double l2 = ComputeRelativeLuminance(b);
            double hi = Math.Max(l1, l2);
            double lo = Math.Min(l1, l2);
            return (hi + 0.05) / (lo + 0.05);
        }

        internal static BackdropSample AnalyzePixels(Color[] pixels, bool accentColorized = false, bool fromScreen = true, bool? previousIsDark = null) {
            if (pixels == null || pixels.Length == 0) {
                return FromSolidColor(Color.FromArgb(24, 25, 29), accentColorized, false, previousIsDark);
            }
            double sumR = 0, sumG = 0, sumB = 0;
            double sumL = 0, sumL2 = 0;
            int count = pixels.Length;
            for (int i = 0; i < count; i++) {
                Color c = pixels[i];
                sumR += c.R;
                sumG += c.G;
                sumB += c.B;
                double lum = ComputeRelativeLuminance(c);
                sumL += lum;
                sumL2 += lum * lum;
            }
            int avgR = Math.Max(0, Math.Min(255, (int)Math.Round(sumR / count)));
            int avgG = Math.Max(0, Math.Min(255, (int)Math.Round(sumG / count)));
            int avgB = Math.Max(0, Math.Min(255, (int)Math.Round(sumB / count)));
            double meanL = sumL / count;
            double variance = Math.Max(0.0, (sumL2 / count) - (meanL * meanL));
            double sigma = Math.Sqrt(variance);
            Color avg = Color.FromArgb(255, avgR, avgG, avgB);
            double avgL = ComputeRelativeLuminance(avg);
            return new BackdropSample {
                AverageColor = avg,
                RelativeLuminance = avgL,
                SpatialVariance = sigma,
                IsDarkBackdrop = ResolveIsDarkWithHysteresis(avgL, previousIsDark),
                IsHighVariance = sigma >= HighVarianceThreshold,
                FromScreenSample = fromScreen,
                AccentColorized = accentColorized
            };
        }

        internal static BackdropSample FromSolidColor(Color color, bool accentColorized = false, bool fromScreen = false, bool? previousIsDark = null) {
            double l = ComputeRelativeLuminance(color);
            return new BackdropSample {
                AverageColor = Color.FromArgb(255, color.R, color.G, color.B),
                RelativeLuminance = l,
                SpatialVariance = 0.0,
                IsDarkBackdrop = ResolveIsDarkWithHysteresis(l, previousIsDark),
                IsHighVariance = false,
                FromScreenSample = fromScreen,
                AccentColorized = accentColorized
            };
        }

        internal static SurfaceBlendColors ComputeBlendedPlate(BackdropSample sample, string surfaceMode, int cardOpacityPercent, bool highContrast) {
            return ComputeBlendedPlate(sample, surfaceMode, cardOpacityPercent, highContrast, null);
        }

        internal static SurfaceBlendColors ComputeBlendedPlate(BackdropSample sample, string surfaceMode, int cardOpacityPercent, bool highContrast, string customBgHex) {
            if (highContrast) {
                return new SurfaceBlendColors {
                    PlateFill = SystemColors.Window,
                    PlateBorder = SystemColors.WindowText,
                    TopRim = Color.Transparent,
                    DarkInk = ComputeRelativeLuminance(SystemColors.Window) >= DarkLuminanceThreshold,
                    NeedsTextScrim = false,
                    ScrimColor = Color.Transparent
                };
            }
            BackdropSample effective = sample ?? FromSolidColor(Color.FromArgb(24, 25, 29));
            string mode = NormalizeSurfaceMode(surfaceMode);
            int clampedOpacity = Math.Max(0, Math.Min(100, cardOpacityPercent));
            Color customBg;
            bool hasCustomBg = TryParseHexColor(customBgHex, out customBg);

            if (mode == "transparent") {
                bool darkInk = !effective.IsDarkBackdrop;
                // Ensure WCAG >= 4.5:1 between chosen ink and backdrop average
                Color lightText = Color.FromArgb(243, 244, 246);
                Color darkText = Color.FromArgb(20, 23, 31);
                double cLight = ComputeContrastRatio(lightText, effective.AverageColor);
                double cDark = ComputeContrastRatio(darkText, effective.AverageColor);
                darkInk = cDark > cLight;
                return new SurfaceBlendColors {
                    PlateFill = Color.Transparent,
                    PlateBorder = Color.Transparent,
                    TopRim = Color.Transparent,
                    DarkInk = darkInk,
                    NeedsTextScrim = effective.IsHighVariance || Math.Max(cLight, cDark) < 4.5,
                    ScrimColor = darkInk ? Color.FromArgb(148, 255, 255, 255) : Color.FromArgb(160, 10, 12, 16)
                };
            }

            if (mode == "card") {
                bool darkSurface = hasCustomBg
                    ? ComputeRelativeLuminance(customBg) < DarkLuminanceThreshold
                    : effective.IsDarkBackdrop;
                Color cardBase = hasCustomBg
                    ? customBg
                    : (darkSurface ? Color.FromArgb(35, 37, 43) : Color.FromArgb(255, 255, 255));
                if (clampedOpacity <= 0) {
                    return ComputeBlendedPlate(effective, "transparent", 0, false, null);
                }
                int alpha = (int)Math.Round(255.0 * clampedOpacity / 100.0);
                // Effective composite background color over the sampled backdrop
                double a = alpha / 255.0;
                Color composite = Color.FromArgb(255,
                    (int)Math.Round(cardBase.R * a + effective.AverageColor.R * (1.0 - a)),
                    (int)Math.Round(cardBase.G * a + effective.AverageColor.G * (1.0 - a)),
                    (int)Math.Round(cardBase.B * a + effective.AverageColor.B * (1.0 - a)));
                bool darkInk = ComputeContrastRatio(Color.FromArgb(20, 23, 31), composite) > ComputeContrastRatio(Color.FromArgb(243, 244, 246), composite);
                return new SurfaceBlendColors {
                    PlateFill = Color.FromArgb(alpha, cardBase),
                    PlateBorder = darkSurface
                        ? Color.FromArgb((int)Math.Round(34.0 * a), 255, 255, 255)
                        : Color.FromArgb((int)Math.Round(32.0 * a), 15, 23, 42),
                    TopRim = darkSurface
                        ? Color.FromArgb((int)Math.Round(24.0 * a), 255, 255, 255)
                        : Color.FromArgb((int)Math.Round(215.0 * a), 255, 255, 255),
                    DarkInk = darkInk,
                    NeedsTextScrim = clampedOpacity <= 45 && effective.IsHighVariance,
                    ScrimColor = darkInk ? Color.FromArgb(130, 255, 255, 255) : Color.FromArgb(145, 10, 12, 16)
                };
            }

            // Default: auto_blend — harmonious translucent plate slightly elevated from sampled backdrop
            if (clampedOpacity <= 0) {
                return ComputeBlendedPlate(effective, "transparent", 0, false, null);
            }
            Color avg = effective.AverageColor;
            Color tintTarget = hasCustomBg
                ? customBg
                : (effective.IsDarkBackdrop
                    ? Color.FromArgb(255, Math.Min(255, avg.R + 24), Math.Min(255, avg.G + 26), Math.Min(255, avg.B + 32))
                    : Color.FromArgb(255, Math.Min(255, avg.R + 18), Math.Min(255, avg.G + 18), Math.Min(255, avg.B + 20)));
            int baseBlendAlpha = hasCustomBg
                ? (effective.IsHighVariance ? 204 : 184)
                : (effective.IsHighVariance ? 148 : (effective.IsDarkBackdrop ? 124 : 132));
            double opFactor = clampedOpacity / 100.0;
            int blendAlpha = Math.Max(1, Math.Min(255, (int)Math.Round(baseBlendAlpha * opFactor)));
            double ba = blendAlpha / 255.0;
            Color comp = Color.FromArgb(255,
                (int)Math.Round(tintTarget.R * ba + avg.R * (1.0 - ba)),
                (int)Math.Round(tintTarget.G * ba + avg.G * (1.0 - ba)),
                (int)Math.Round(tintTarget.B * ba + avg.B * (1.0 - ba)));
            bool autoDarkInk = ComputeContrastRatio(Color.FromArgb(20, 23, 31), comp) > ComputeContrastRatio(Color.FromArgb(243, 244, 246), comp);
            return new SurfaceBlendColors {
                PlateFill = Color.FromArgb(blendAlpha, tintTarget),
                PlateBorder = autoDarkInk
                    ? Color.FromArgb((int)Math.Round(36.0 * opFactor), 15, 23, 42)
                    : Color.FromArgb((int)Math.Round(40.0 * opFactor), 255, 255, 255),
                TopRim = autoDarkInk
                    ? Color.FromArgb((int)Math.Round(165.0 * opFactor), 255, 255, 255)
                    : Color.FromArgb((int)Math.Round(26.0 * opFactor), 255, 255, 255),
                DarkInk = autoDarkInk,
                NeedsTextScrim = !hasCustomBg && (effective.IsHighVariance || clampedOpacity <= 45),
                ScrimColor = autoDarkInk ? Color.FromArgb(128, 255, 255, 255) : Color.FromArgb(140, 10, 12, 16)
            };
        }

        internal static bool ReadDwmTaskbarAccent(out Color accentColor) {
            accentColor = Color.Empty;
            try {
                using (var personalize = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) {
                    object prevObj = personalize != null ? personalize.GetValue("ColorPrevalence") : null;
                    if (!(prevObj is int) || (int)prevObj == 0) return false;
                }
                using (var dwm = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM")) {
                    if (dwm == null) return false;
                    object accentObj = dwm.GetValue("AccentColor");
                    if (accentObj is int) {
                        accentColor = DecodeDwmAccentAbgr(unchecked((uint)(int)accentObj));
                        return true;
                    }
                    object colorizationObj = dwm.GetValue("ColorizationColor");
                    if (colorizationObj is int) {
                        accentColor = DecodeDwmColorizationArgb(unchecked((uint)(int)colorizationObj));
                        return true;
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("backdrop_sampler", "dwm_accent_read_failed:" + ex.GetType().Name);
                return false;
            }
            return false;
        }

        internal static BackdropSample ReadSystemBackdropFallback(bool taskbarDark, bool? previousIsDark = null) {
            Color accent;
            if (!VisualDesign.HighContrast && ReadDwmTaskbarAccent(out accent)) {
                return FromSolidColor(accent, true, false, previousIsDark);
            }
            Color fallback = taskbarDark ? Color.FromArgb(24, 25, 29) : Color.FromArgb(246, 247, 249);
            return FromSolidColor(fallback, false, false, previousIsDark);
        }

        static bool TryMakeStripRect(long x, long y, int w, int h, long bLeft, long bTop, long bRight, long bBottom, out Rectangle rect) {
            rect = Rectangle.Empty;
            if (x < bLeft || x + w > bRight || y < bTop || y + h > bBottom) return false;
            if (x < Int32.MinValue || x > Int32.MaxValue - w || y < Int32.MinValue || y > Int32.MaxValue - h) return false;
            rect = new Rectangle((int)x, (int)y, w, h);
            return true;
        }

        // Computes a tiny adjacent clear strip strictly outside targetPhysicalRect so no window hiding is ever needed.
        internal static Rectangle ComputeAdjacentStripRect(Rectangle targetPhysicalRect, Rectangle bounds, bool taskbarMode) {
            int stripW = 16;
            int stripH = taskbarMode ? 8 : 16;
            int margin = 4;
            if (targetPhysicalRect.Width <= 0 || targetPhysicalRect.Height <= 0) return Rectangle.Empty;
            if (bounds.Width < stripW || bounds.Height < stripH) return Rectangle.Empty;

            long bLeft = bounds.Left;
            long bTop = bounds.Top;
            long bRight = (long)bounds.Left + bounds.Width;
            long bBottom = (long)bounds.Top + bounds.Height;
            long tLeft = targetPhysicalRect.Left;
            long tTop = targetPhysicalRect.Top;
            long tRight = (long)targetPhysicalRect.Left + targetPhysicalRect.Width;
            long tBottom = (long)targetPhysicalRect.Top + targetPhysicalRect.Height;

            Rectangle rect;
            // Try left of target first (ideal for bottom/top taskbar overlay sitting to left of tray)
            long leftX = tLeft - margin - stripW;
            long centerY = tTop + Math.Max(0L, ((long)targetPhysicalRect.Height - stripH) / 2L);
            if (TryMakeStripRect(leftX, centerY, stripW, stripH, bLeft, bTop, bRight, bBottom, out rect)) return rect;
            // Try above target (vertical taskbar or bottom-docked widget)
            long topY = tTop - margin - stripH;
            long centerX = tLeft + Math.Max(0L, ((long)targetPhysicalRect.Width - stripW) / 2L);
            if (TryMakeStripRect(centerX, topY, stripW, stripH, bLeft, bTop, bRight, bBottom, out rect)) return rect;
            // Try below target (top-docked widget)
            long botY = tBottom + margin;
            if (TryMakeStripRect(centerX, botY, stripW, stripH, bLeft, bTop, bRight, bBottom, out rect)) return rect;
            // Try right of target (left-docked widget)
            long rightX = tRight + margin;
            if (TryMakeStripRect(rightX, centerY, stripW, stripH, bLeft, bTop, bRight, bBottom, out rect)) return rect;
            return Rectangle.Empty;
        }

        internal static bool TrySampleAdjacentStrip(Rectangle targetPhysicalRect, Rectangle bounds, bool taskbarMode, bool taskbarDark, bool? previousIsDark, out BackdropSample sample, out bool occluded) {
            occluded = false;
            if (VisualDesign.HighContrast || System.Windows.Forms.SystemInformation.TerminalServerSession) {
                sample = ReadSystemBackdropFallback(taskbarDark, previousIsDark);
                return true;
            }
            Rectangle strip = ComputeAdjacentStripRect(targetPhysicalRect, bounds, taskbarMode);
            if (strip.Width <= 0 || strip.Height <= 0) {
                sample = ReadSystemBackdropFallback(taskbarDark, previousIsDark);
                return true;
            }
            if (taskbarMode && !IsStripCoveredByTaskbar(strip)) {
                sample = null;
                occluded = true;
                return false;
            }
            Color accent;
            bool colorized = ReadDwmTaskbarAccent(out accent);
            Color[] pixels = CaptureDesktopRect(strip);
            if (pixels == null || pixels.Length == 0) {
                sample = ReadSystemBackdropFallback(taskbarDark, previousIsDark);
                return true;
            }
            sample = AnalyzePixels(pixels, colorized, true, previousIsDark);
            return true;
        }

        internal static BackdropSample SampleAdjacentStrip(Rectangle targetPhysicalRect, Rectangle bounds, bool taskbarMode, bool taskbarDark, bool? previousIsDark = null) {
            BackdropSample sample;
            bool occluded;
            if (!TrySampleAdjacentStrip(targetPhysicalRect, bounds, taskbarMode, taskbarDark, previousIsDark, out sample, out occluded) || sample == null) {
                return ReadSystemBackdropFallback(taskbarDark, previousIsDark);
            }
            return sample;
        }

        static Color[] CaptureDesktopRect(Rectangle rect) {
            if (rect.Width <= 0 || rect.Height <= 0 || rect.Width > 64 || rect.Height > 64) return null;
            IntPtr screenDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr bmp = IntPtr.Zero;
            IntPtr oldBmp = IntPtr.Zero;
            try {
                screenDc = GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) return null;
                memDc = CreateCompatibleDC(screenDc);
                if (memDc == IntPtr.Zero) return null;
                bmp = CreateCompatibleBitmap(screenDc, rect.Width, rect.Height);
                if (bmp == IntPtr.Zero) return null;
                oldBmp = SelectObject(memDc, bmp);
                if (oldBmp == IntPtr.Zero || oldBmp == new IntPtr(-1)) {
                    oldBmp = IntPtr.Zero;
                    return null;
                }
                bool copied = BitBlt(memDc, 0, 0, rect.Width, rect.Height, screenDc, rect.X, rect.Y, SRCCOPY);
                // MSDN requires the HBITMAP passed to GetDIBits NOT to be selected into a DC.
                if (oldBmp != IntPtr.Zero) {
                    SelectObject(memDc, oldBmp);
                    oldBmp = IntPtr.Zero;
                }
                if (!copied) return null;

                var bi = new BITMAPINFO();
                bi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                bi.bmiHeader.biWidth = rect.Width;
                bi.bmiHeader.biHeight = -rect.Height; // top-down
                bi.bmiHeader.biPlanes = 1;
                bi.bmiHeader.biBitCount = 32;
                bi.bmiHeader.biCompression = 0; // BI_RGB

                byte[] buf = new byte[rect.Width * rect.Height * 4];
                int lines = GetDIBits(memDc, bmp, 0, (uint)rect.Height, buf, ref bi, 0);
                if (lines != rect.Height) return null;

                var result = new Color[rect.Width * rect.Height];
                for (int i = 0; i < result.Length; i++) {
                    int off = i * 4;
                    result[i] = Color.FromArgb(255, buf[off + 2], buf[off + 1], buf[off]);
                }
                return result;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("backdrop_sampler", "strip_capture_failed:" + ex.GetType().Name);
                return null;
            } finally {
                if (oldBmp != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldBmp);
                if (bmp != IntPtr.Zero) DeleteObject(bmp);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        internal static void InvalidateTaskbarCache() {
            lock (cacheGate) {
                cachedTaskbarSample = null;
                cachedTaskbarSampleAtUtc = DateTime.MinValue;
            }
        }

        internal static void PublishTaskbarSample(BackdropSample sample) {
            PublishTaskbarSample(sample, DateTime.UtcNow);
        }

        internal static void PublishTaskbarSample(BackdropSample sample, DateTime nowUtc) {
            if (sample == null) return;
            lock (cacheGate) {
                cachedTaskbarSample = sample;
                cachedTaskbarSampleAtUtc = nowUtc;
            }
        }

        // Feeds real sampled taskbar luminance L into TrayGlyph (minimal/device/device_number) so
        // light wallpaper under TranslucentTB / colored taskbar gets crisp high-contrast ink.
        internal static bool ResolveTaskbarDarkForTray(bool fallbackTaskbarDark) {
            return ResolveTaskbarDarkForTray(fallbackTaskbarDark, DateTime.UtcNow);
        }

        internal static bool ResolveTaskbarDarkForTray(bool fallbackTaskbarDark, DateTime nowUtc) {
            if (VisualDesign.HighContrast) return fallbackTaskbarDark;
            lock (cacheGate) {
                if (cachedTaskbarSample != null) {
                    TimeSpan age = nowUtc - cachedTaskbarSampleAtUtc;
                    if (age >= TimeSpan.FromSeconds(-5) && age.TotalMinutes < 10) {
                        return cachedTaskbarSample.IsDarkBackdrop;
                    }
                }
            }
            BackdropSample fallback = ReadSystemBackdropFallback(fallbackTaskbarDark);
            return fallback.AccentColorized ? fallback.IsDarkBackdrop : fallbackTaskbarDark;
        }
    }
}
