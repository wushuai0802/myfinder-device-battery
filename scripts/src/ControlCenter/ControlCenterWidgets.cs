using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using AtkBattery;
using MyFinder.SharedUi;

namespace AtkBatteryTray {
    public enum ControlCenterPage { Devices, Scenes, Studio, Appearance, Placement, DesktopPlugins, Reminders, Diagnostics, Settings, Taskbar }

    internal enum DeviceBatteryCapability { Supported, NoBatteryPlaceholder }

    internal static class ControlCenterTokens {
        internal const float RadiusCard = 10f;
        internal const float RadiusControl = 6f;
        internal const float RadiusBadge = 10f;
        internal const int SidebarWidth = 188;
        internal const int ButtonHeight = 30;
        internal const int InputHeight = 30;
        internal const int DividerInset = 20;

        internal static float ScaleFor(Control control, float fallback = 1f) {
            float safeFallback = (Single.IsNaN(fallback) || Single.IsInfinity(fallback) || fallback < 1f) ? 1f : Math.Min(5f, fallback);
            float s = control != null ? DialogDpi.Scale(control) : safeFallback;
            if (Single.IsNaN(s) || Single.IsInfinity(s) || s < 1f) s = safeFallback;
            return Math.Min(5f, s);
        }
        static bool HasUnsafeUrlChar(char c) {
            if (Char.IsControl(c) || Char.IsWhiteSpace(c) || c == '\\') return true;
            if (c == '\u061C' || c == '\u200E' || c == '\u200F' || c == '\u2028' || c == '\u2029') return true;
            if (c >= '\u202A' && c <= '\u202E') return true;
            if (c >= '\u2066' && c <= '\u2069') return true;
            return false;
        }
        internal static bool TryParseSafeWebUrl(string url, out Uri uri) {
            uri = null;
            if (String.IsNullOrWhiteSpace(url)) return false;
            string trimmed = url.Trim();
            for (int i = 0; i < trimmed.Length; i++) {
                if (HasUnsafeUrlChar(trimmed[i])) return false;
            }
            Uri parsed;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out parsed)) return false;
            if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
            if (!String.IsNullOrEmpty(parsed.UserInfo) || String.IsNullOrEmpty(parsed.Host)) return false;
            uri = parsed;
            return true;
        }
        internal static bool IsSafeWebUrl(string url) {
            Uri uri;
            return TryParseSafeWebUrl(url, out uri);
        }
        internal static void SafeOpenWebUrl(string url) {
            Uri uri;
            if (!TryParseSafeWebUrl(url, out uri)) {
                SafeDiagnostic.Transition("control_center", "blocked_unsafe_url");
                return;
            }
            try {
                using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })) { }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "open_url_err:" + ex.GetType().Name);
            }
        }
        internal static void SafeCopyToClipboard(string text) {
            if (String.IsNullOrEmpty(text)) return;
            try {
                Clipboard.SetText(text);
            } catch (ExternalException ex) {
                SafeDiagnostic.Transition("control_center", "clipboard_err:" + ex.GetType().Name);
            } catch (System.Threading.ThreadStateException ex) {
                SafeDiagnostic.Transition("control_center", "clipboard_err:" + ex.GetType().Name);
            }
        }
        internal static int Px(int logical, float scale) { return (int)Math.Round(logical * scale); }
        internal static float Pxf(float logical, float scale) { return logical * scale; }
        internal static Size Sz(int w, int h, float scale) { return new Size(Px(w, scale), Px(h, scale)); }
        internal static Padding Pad(int all, float scale) { int v = Px(all, scale); return new Padding(v); }
        internal static Padding Pad(int l, int t, int r, int b, float scale) { return new Padding(Px(l, scale), Px(t, scale), Px(r, scale), Px(b, scale)); }

        static double Luma(Color c) {
            Func<int, double> f = delegate(int v) { double x = v / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); };
            return 0.2126 * f(c.R) + 0.7152 * f(c.G) + 0.0722 * f(c.B);
        }

        internal static double Contrast(Color a, Color b) {
            double x = Luma(a), y = Luma(b);
            if (x < y) { double t = x; x = y; y = t; }
            return (x + 0.05) / (y + 0.05);
        }

        // Secondary (caption) text: slightly lifted in dark mode and guaranteed >= 4.5:1 (WCAG AA) on every control-center surface.
        internal static Color SecondaryText(ThemePalette p, bool dark) {
            if (VisualDesign.HighContrast) return p.Muted;
            Color c = dark ? ThemePalette.Blend(p.Muted, p.Foreground, 38) : p.Muted;
            for (int i = 0; i < 14; i++) {
                if (Contrast(c, p.Card) >= 4.6 && Contrast(c, p.WindowBackground) >= 4.6 && Contrast(c, p.RaisedSurface) >= 4.6) break;
                c = ThemePalette.Blend(c, dark ? Color.White : Color.Black, 22);
            }
            return c;
        }

        internal static string SymbolForKind(string kind) {
            if (kind == "mouse" || kind == "headset" || kind == "speaker" || kind == "keyboard" || kind == "gamepad" || kind == "earbuds" || kind == "phone" || kind == "mic" ||
                kind == "monitor" || kind == "gpu" || kind == "cpu" || kind == "pc_case" || kind == "mousepad" || kind == "lightbar" || kind == "dock" || kind == "audio_interface" || kind == "chair") return kind;
            return "power";
        }

        internal static void DrawDeviceIcon(Graphics g, string key, string kind, RectangleF rect, Color color, bool dimmed, bool taskbar = false) {
            // Preserve photo preferences, paired-device overrides and the existing custom icon path.
            var pref = DeviceSettings.Current;
            if (pref != null && !String.IsNullOrEmpty(key)) kind = pref.ResolveDisplayKind(key, kind);
            string id = VectorIconRegistry.ForDeviceKind(kind) ?? kind.Replace('_', '-');
            if (VectorIconRegistry.Contains(id) && !CustomDeviceCardImageStore.HasCustomCardImage(key)
                && String.IsNullOrEmpty(pref.CustomIconForDevice(key))
                && String.IsNullOrEmpty(pref.CustomIconForDevice(DeviceMergeHelper.PartnerId(pref, key)))) {
                VectorIconRegistry.Draw(g, id, rect, color, dimmed || VisualDesign.HighContrast ? IconRenderMode.Outline : IconRenderMode.Duotone);
                return;
            }
            CompactRenderer.DrawDeviceIcon(g, key, kind, rect, color, dimmed, taskbar);
        }

        // Resolve the nearest opaque ancestor surface color so g.Clear() on rounded WinForms controls never paints black corners when a wrapper panel is Transparent.
        internal static Color OpaqueHostColor(Control control, Color fallback) {
            for (var p = control != null ? control.Parent : null; p != null; p = p.Parent) {
                var host = p as SurfacePanel;
                if (host != null && host.SurfaceColor.HasValue && host.SurfaceColor.Value.A == 255) return host.SurfaceColor.Value;
                if (p.BackColor.A == 255) return p.BackColor;
            }
            if (control != null && control.BackColor.A == 255) return control.BackColor;
            return fallback.A == 255 ? fallback : SystemColors.Control;
        }
    }

    internal static class ControlCenterIconLoader {
        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DestroyIcon(IntPtr hIcon);

        internal static Icon LoadWindowIcon(out bool ownsIcon) {
            ownsIcon = false;
            try {
                string exe = Application.ExecutablePath;
                if (!String.IsNullOrEmpty(exe) && File.Exists(exe)) {
                    string baseName = Path.GetFileName(exe);
                    if (String.Equals(baseName, "AtkMouseBattery.exe", StringComparison.OrdinalIgnoreCase)) {
                        var extracted = Icon.ExtractAssociatedIcon(exe);
                        if (extracted != null) { ownsIcon = true; return extracted; }
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "exe_icon_err:" + ex.GetType().Name);
            }

            try {
                string dir = AppDomain.CurrentDomain.BaseDirectory;
                for (int i = 0; i < 4 && !String.IsNullOrEmpty(dir); i++) {
                    string candidate = Path.Combine(dir, @"assets\app-icon.ico");
                    if (File.Exists(candidate)) {
                        ownsIcon = true;
                        return new Icon(candidate, new Size(32, 32));
                    }
                    dir = Path.GetDirectoryName(dir);
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "ico_file_err:" + ex.GetType().Name);
            }

            // Crisp vector fallback matching assets/app-icon.ico when running inside standalone test EXEs
            ownsIcon = true;
            return RenderBrandIcon(32);
        }

        internal static Icon RenderBrandIcon(int size) {
            using (var bmp = new Bitmap(size, size)) {
                using (var g = Graphics.FromImage(bmp)) {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    DrawBrandGlyph(g, new RectangleF(1, 1, size - 2, size - 2), true);
                }
                IntPtr hIcon = bmp.GetHicon();
                try {
                    using (var temp = Icon.FromHandle(hIcon)) return (Icon)temp.Clone();
                } finally {
                    DestroyIcon(hIcon);
                }
            }
        }

        internal static void DrawBrandGlyph(Graphics g, RectangleF r, bool darkSurface) {
            float rad = Math.Max(4f, r.Width * 0.24f);
            Color bg = darkSurface ? Color.FromArgb(28, 33, 41) : Color.FromArgb(24, 30, 38);
            CompactRenderer.Fill(g, r, bg, rad);
            using (var borderPath = VisualDesign.RoundRect(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f, rad))
            using (var borderPen = new Pen(Color.FromArgb(90, 255, 255, 255), 1f)) {
                g.DrawPath(borderPen, borderPath);
            }
            float pad = r.Width * 0.22f;
            var ring = new RectangleF(r.X + pad, r.Y + pad, r.Width - pad * 2f, r.Height - pad * 2f);
            float stroke = Math.Max(2f, r.Width * 0.11f);
            using (var trackPen = new Pen(Color.FromArgb(70, 255, 255, 255), stroke)) g.DrawEllipse(trackPen, ring);
            using (var arcPen = new Pen(Color.FromArgb(74, 214, 146), stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                g.DrawArc(arcPen, ring, -90f, 285f);
            }
            float dot = Math.Max(2.5f, r.Width * 0.14f);
            using (var dotBrush = new SolidBrush(Color.FromArgb(238, 244, 248))) {
                g.FillEllipse(dotBrush, r.X + (r.Width - dot) / 2f, r.Y + (r.Height - dot) / 2f, dot, dot);
            }
        }
    }

    internal sealed class ControlCenterDeviceItem {
        internal string Key;
        internal string Name;
        internal string Kind;
        internal string Transport;
        internal string StateText;
        internal string VerificationText;
        internal string NoBatteryReason;
        internal DeviceBatteryCapability Capability;
        internal BatteryView Battery;
        internal WirelessCard Card;
        internal UnadaptedDevice Unadapted;
        internal string NoBatteryHideKey;
        internal bool HiddenFromNoBatteryList;
        internal bool CanRename;
        internal bool CanHide;
        internal bool Hidden;
        internal bool CanPinTray;
        internal bool PinnedTray;
        internal bool CanStopFamily;
        internal bool HasWritableDpi;
        internal bool CanEditDpiValue;
        internal int DpiMin = 100;
        internal int DpiMax = 20000;
        internal int DpiStep = 50;
        internal int[] DpiStages;
        internal int[] HardwareDpiStages;
        internal bool HasCustomDpiStages;
        internal int ActiveDpiIndex;
        internal int? CurrentDpi;
        internal string DpiTargetToken;
        internal WirelessBudsInfo Buds;
        internal bool IsNativeMouse;
        internal bool IsNativeHeadset;
        internal bool IsAudioOnly;
        internal bool IsShowcase;
        internal ShowcaseDeviceEntry ShowcaseEntry;
        internal string AudioRole;
        internal string AudioOutputEndpointId;
        internal string AudioInputEndpointId;
        internal bool AudioOutputAvailable;
        internal bool AudioInputAvailable;
        internal bool AudioIsDefaultOutput;
        internal bool AudioIsDefaultInput;
        internal bool? AudioMicMuted;
        internal DateTime LastReadingUtc;
    }

    internal sealed class ControlCenterSearchSettingItem {
        internal string Title;
        internal string Subtitle;
        internal string Keywords;
        internal ControlCenterPage Page;
        internal bool OpenFeedback;
        internal string ActionId;
    }

    internal static class ControlCenterSearchIndex {
        struct SearchEntrySpec {
            internal readonly string KeyPrefix;
            internal readonly ControlCenterPage Page;
            internal readonly bool OpenFeedback;
            internal readonly string ActionId;

            internal SearchEntrySpec(string keyPrefix, ControlCenterPage page, bool openFeedback = false, string actionId = null) {
                KeyPrefix = keyPrefix;
                Page = page;
                OpenFeedback = openFeedback;
                ActionId = actionId;
            }
        }

        static readonly SearchEntrySpec[] Specs = new[] {
            new SearchEntrySpec("cc.search.cmd_poster", ControlCenterPage.Studio, false, "action:poster"),
            new SearchEntrySpec("cc.search.cmd_health", ControlCenterPage.Studio, false, "action:health"),
            new SearchEntrySpec("cc.search.cmd_match_images", ControlCenterPage.Devices, false, "action:match_images"),
            new SearchEntrySpec("cc.search.cmd_backup", ControlCenterPage.Studio, false, "action:backup"),
            new SearchEntrySpec("cc.search.cmd_refresh", ControlCenterPage.Devices, false, "action:refresh"),
            new SearchEntrySpec("cc.search.cmd_scene_gaming", ControlCenterPage.Scenes, false, "action:scene_gaming"),
            new SearchEntrySpec("cc.search.cmd_scene_meeting", ControlCenterPage.Scenes, false, "action:scene_meeting"),
            new SearchEntrySpec("cc.search.cmd_scene_daily", ControlCenterPage.Scenes, false, "action:scene_daily"),
            new SearchEntrySpec("cc.search.scenes", ControlCenterPage.Scenes),
            new SearchEntrySpec("cc.search.poster", ControlCenterPage.Studio),
            new SearchEntrySpec("cc.search.health", ControlCenterPage.Studio),
            new SearchEntrySpec("cc.search.backup", ControlCenterPage.Studio),
            new SearchEntrySpec("cc.search.webhook", ControlCenterPage.Reminders),
            new SearchEntrySpec("cc.search.card_icon", ControlCenterPage.Appearance),
            new SearchEntrySpec("cc.search.autostart", ControlCenterPage.Settings),
            new SearchEntrySpec("cc.search.theme", ControlCenterPage.Appearance),
            new SearchEntrySpec("cc.search.motion", ControlCenterPage.Appearance),
            new SearchEntrySpec("cc.search.semantic_color", ControlCenterPage.Appearance),
            new SearchEntrySpec("cc.search.taskbar", ControlCenterPage.Taskbar),
            new SearchEntrySpec("cc.search.widget", ControlCenterPage.Placement),
            new SearchEntrySpec("cc.search.tray_groups", ControlCenterPage.Placement),
            new SearchEntrySpec("cc.search.skin_plugin", ControlCenterPage.DesktopPlugins),
            new SearchEntrySpec("cc.search.skin_autostart", ControlCenterPage.DesktopPlugins),
            new SearchEntrySpec("cc.search.local_api", ControlCenterPage.DesktopPlugins),
            new SearchEntrySpec("cc.search.low_battery", ControlCenterPage.Reminders),
            new SearchEntrySpec("cc.search.fullscreen", ControlCenterPage.Reminders),
            new SearchEntrySpec("cc.search.audio_hotkey", ControlCenterPage.Settings),
            new SearchEntrySpec("cc.search.app_route", ControlCenterPage.Settings),
            new SearchEntrySpec("cc.search.audio_input", ControlCenterPage.Settings),
            new SearchEntrySpec("cc.search.inline_mixer", ControlCenterPage.Settings),
            new SearchEntrySpec("cc.search.dpi_stages", ControlCenterPage.Settings),
            new SearchEntrySpec("cc.search.cache_interval", ControlCenterPage.Settings),
            new SearchEntrySpec("cc.search.updates", ControlCenterPage.Settings),
            new SearchEntrySpec("cc.search.popup_layout", ControlCenterPage.Appearance),
            new SearchEntrySpec("cc.search.devices_overview", ControlCenterPage.Devices),
            new SearchEntrySpec("cc.search.diagnostics", ControlCenterPage.Diagnostics),
            new SearchEntrySpec("cc.search.feedback", ControlCenterPage.Diagnostics, true)
        };

        static ControlCenterSearchSettingItem ResolveItem(SearchEntrySpec spec) {
            return new ControlCenterSearchSettingItem {
                Title = Localization.T(spec.KeyPrefix + ".title"),
                Subtitle = Localization.T(spec.KeyPrefix + ".subtitle"),
                Keywords = Localization.T(spec.KeyPrefix + ".keywords"),
                Page = spec.Page,
                OpenFeedback = spec.OpenFeedback,
                ActionId = spec.ActionId
            };
        }

        internal static List<ControlCenterSearchSettingItem> Search(string query, int maxResults = 6) {
            var results = new List<ControlCenterSearchSettingItem>();
            string trimmed = (query ?? "").Trim();
            if (trimmed.Length == 0) {
                int take = Math.Min(maxResults, 5);
                for (int i = 0; i < take && i < Specs.Length; i++) results.Add(ResolveItem(Specs[i]));
                return results;
            }
            string lower = trimmed.ToLowerInvariant();
            string[] tokens = lower.Split(new[] { ' ', '\t', '　' }, StringSplitOptions.RemoveEmptyEntries);
            var scored = new List<KeyValuePair<int, ControlCenterSearchSettingItem>>();
            for (int i = 0; i < Specs.Length; i++) {
                var item = ResolveItem(Specs[i]);
                string t = (item.Title ?? "").ToLowerInvariant();
                string s = (item.Subtitle ?? "").ToLowerInvariant();
                string k = (item.Keywords ?? "").ToLowerInvariant();
                string combined = t + " " + s + " " + k;
                int total = 0;
                bool allMatch = true;
                for (int j = 0; j < tokens.Length; j++) {
                    string tok = tokens[j];
                    int score = ScoreToken(tok, t, s, k, combined);
                    if (score <= 0) { allMatch = false; break; }
                    total += score;
                }
                if (allMatch && total > 0) scored.Add(new KeyValuePair<int, ControlCenterSearchSettingItem>(total, item));
            }
            scored.Sort(delegate(KeyValuePair<int, ControlCenterSearchSettingItem> a, KeyValuePair<int, ControlCenterSearchSettingItem> b) {
                return b.Key.CompareTo(a.Key);
            });
            for (int i = 0; i < scored.Count && results.Count < maxResults; i++) results.Add(scored[i].Value);
            return results;
        }

        static int ScoreToken(string tok, string title, string subtitle, string keywords, string combined) {
            if (title.StartsWith(tok, StringComparison.Ordinal)) return 120;
            if (title.IndexOf(tok, StringComparison.Ordinal) >= 0) return 90;
            if (keywords.IndexOf(tok, StringComparison.Ordinal) >= 0) return 70;
            if (subtitle.IndexOf(tok, StringComparison.Ordinal) >= 0) return 55;
            if (tok.Length >= 2 && IsSubsequence(tok, title)) return 45;
            if (tok.Length >= 2 && IsSubsequence(tok, combined)) return 25;
            return 0;
        }

        static bool IsSubsequence(string needle, string haystack) {
            int ni = 0;
            for (int hi = 0; hi < haystack.Length && ni < needle.Length; hi++) {
                if (haystack[hi] == needle[ni]) ni++;
            }
            return ni == needle.Length;
        }
    }

    internal sealed class ControlCenterController : IDisposable {
        readonly TrayContext owner;
        readonly Action<string> copyText;
        readonly Action<string> openLink;
        ControlCenterForm active;
        bool disposed;

        internal ControlCenterController(TrayContext owner, Action<string> copyText = null, Action<string> openLink = null) {
            this.owner = owner;
            this.copyText = copyText ?? ControlCenterTokens.SafeCopyToClipboard;
            this.openLink = openLink ?? ControlCenterTokens.SafeOpenWebUrl;
        }

        internal bool IsOpen { get { return !disposed && active != null && !active.IsDisposed; } }
        internal ControlCenterForm ActiveForm { get { return IsOpen ? active : null; } }

        internal void Show(ControlCenterPage page = ControlCenterPage.Devices) {
            if (disposed) return;
            if (active != null && !active.IsDisposed) {
                active.SelectPage(page);
                DialogVisibility.RestoreAndActivate(active);
                return;
            }
            var form = new ControlCenterForm(owner, page, copyText, openLink);
            form.FormClosed += delegate {
                if (active == form) active = null;
            };
            active = form;
            form.Show();
            DialogVisibility.RestoreAndActivate(form);
        }

        internal void Activate() {
            if (IsOpen) DialogVisibility.RestoreAndActivate(active);
        }

        internal void NotifyDataChanged() {
            if (IsOpen) active.RefreshData();
        }

        internal void NotifyThemeChanged() {
            if (IsOpen) active.RefreshTheme();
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

    // Coordinates are logical pixels. The supplied bounds include the shadow budget.
    internal static class ThemeSurfaceRenderer {
        internal static bool Mica(ThemePalette p) {
            return !VisualDesign.HighContrast && p.ThemeKey == ThemeTokens6.Mica;
        }

        internal static void PaintHost(Graphics g, Control control, ThemePalette p) {
            Color host = control.Parent == null && control is ControlCenterCard
                ? p.WindowBackground : ControlCenterTokens.OpaqueHostColor(control, p.WindowBackground);
            g.Clear(VisualDesign.HighContrast ? SystemColors.Window : host);
            if (VisualDesign.HighContrast || !p.Elevated) return;
            if (Mica(p) && host == p.WindowBackground) {
                var form = control.FindForm() as ControlCenterForm;
                if (form != null) form.DrawMicaBackdrop(g, control);
                return;
            }
            if (host != p.Card) return;
            var gradient = p.Tokens.GradientOf(ThemeColor.CardBackground);
            if (gradient == null) return;
            // Continue the same gradient under setting rows and their controls. Keep
            // WinForms BackColor opaque for native controls and hover overrides.
            int x = 0, y = 0;
            for (var child = control; child.Parent != null; child = child.Parent) {
                x += child.Left;
                y += child.Top;
                var card = child.Parent as ControlCenterCard;
                if (card == null) continue;
                var face = card.PaintedFace;
                if (face.IsEmpty) return;
                face.Offset(-x, -y);
                if (Mica(p)) {
                    var form = card.FindForm() as ControlCenterForm;
                    if (form != null) form.DrawMicaBackdrop(g, control);
                }
                using (var brush = Gradient(face, gradient, Color.Empty)) g.FillRectangle(brush, control.ClientRectangle);
                return;
            }
        }

        // CSS starts at twelve o'clock; GDI+ starts at three o'clock.
        static LinearGradientBrush Gradient(RectangleF rect, ThemeGradient gradient, Color background) {
            Color a = gradient.Start, b = gradient.End;
            if (!background.IsEmpty) {
                a = ThemeTokens6.Composite(a, background);
                b = ThemeTokens6.Composite(b, background);
            }
            return new LinearGradientBrush(rect, a, b, gradient.AngleDegrees - 90f, false);
        }

        internal static void DrawCanvas(Graphics g, RectangleF rect, ThemePalette p) {
            if (rect.Width < 1f || rect.Height < 1f) return;
            if (!Mica(p)) {
                using (var brush = new SolidBrush(p.WindowBackground)) g.FillRectangle(brush, rect);
                return;
            }
            bool dark = p.Tokens.IsNight;
            var gradient = p.Tokens.GradientOf(ThemeColor.WindowBackground);
            using (var brush = Gradient(rect, gradient, Color.Empty)) {
                brush.InterpolationColors = new ColorBlend {
                    Positions = new[] { 0f, 0.52f, 1f },
                    Colors = new[] { gradient.Start, dark ? Color.FromArgb(18, 26, 38) : Color.FromArgb(230, 238, 247), gradient.End }
                };
                g.FillRectangle(brush, rect);
            }
            // Paint the three S1 radial layers back to front, clipped to this canvas.
            var state = g.Save();
            try {
                g.SetClip(rect, CombineMode.Intersect);
                Radial(g, rect, dark ? .50f : .52f, dark ? .44f : .48f, dark ? .44f : .42f,
                    dark ? Color.FromArgb(32, 40, 71) : Color.FromArgb(217, 221, 245));
                Radial(g, rect, .86f, .82f, .46f, dark ? Color.FromArgb(19, 62, 59) : Color.FromArgb(179, 227, 219));
                Radial(g, rect, dark ? .16f : .14f, dark ? .14f : .12f, .44f,
                    dark ? Color.FromArgb(26, 58, 92) : Color.FromArgb(181, 213, 245));
            } finally { g.Restore(state); }
        }

        static void Radial(Graphics g, RectangleF rect, float x, float y, float stop, Color color) {
            float dx = rect.Width * Math.Max(x, 1f - x), dy = rect.Height * Math.Max(y, 1f - y);
            float radius = stop * (float)Math.Sqrt(dx * dx + dy * dy);
            using (var path = new GraphicsPath()) {
                path.AddEllipse(rect.X + x * rect.Width - radius, rect.Y + y * rect.Height - radius, 2f * radius, 2f * radius);
                using (var brush = new PathGradientBrush(path)) {
                    brush.CenterColor = color;
                    brush.SurroundColors = new[] { Color.FromArgb(0, color) };
                    g.FillPath(brush, path);
                }
            }
        }

        internal static float CardRadius(ThemePalette p) {
            return VisualDesign.HighContrast ? 6f : p.CardRadius;
        }

        internal static RectangleF DrawCard(Graphics g, RectangleF bounds, ThemePalette p, bool layered = false,
            bool prominent = false, bool selected = false, Color? accent = null, Color? tint = null) {
            var slot = selected ? ThemeColor.CardSelectedBackground : ThemeColor.CardBackground;
            Color border = Color.Transparent;
            if (p.HasCardBorder) border = accent ?? p.Tokens[selected ? ThemeColor.CardSelectedBorder : ThemeColor.CardBorder];
            return Draw(g, bounds, p, slot, CardRadius(p), border, null, tint, layered, prominent, accent);
        }

        internal static RectangleF DrawButton(Graphics g, RectangleF bounds, ThemePalette p, Color? fill = null,
            Color? border = null, Color? tint = null) {
            return Draw(g, bounds, p, ThemeColor.ButtonBackground, p.ButtonRadius,
                border ?? p.Tokens[ThemeColor.ButtonBorder], fill, tint);
        }

        internal static float SearchRadius(ThemePalette p) {
            return VisualDesign.HighContrast ? 4f : p.Tokens.Metric(ThemeMetric.SearchRadius);
        }

        // Native TextBox children require the same opaque fill as their painted surround.
        internal static Color SearchFill(ThemePalette p) {
            return VisualDesign.HighContrast ? SystemColors.Window
                : ThemeTokens6.Composite(p.Tokens[ThemeColor.SearchBackground], p.WindowBackground);
        }

        internal static RectangleF DrawSearch(Graphics g, RectangleF bounds, ThemePalette p,
            bool hovered = false, float focus = 0f, bool dropdown = false) {
            Color border = p.Tokens[ThemeColor.SearchBorder];
            if (hovered) border = SharedMotionDriver.LerpColor(border, p.Muted, .55f);
            if (focus > 0f) border = SharedMotionDriver.LerpColor(border, p.Accent, focus);
            float radius = SearchRadius(p);
            var face = Draw(g, bounds, p, ThemeColor.SearchBackground, radius, border, dropdown ? p.Card : SearchFill(p));
            if (!face.IsEmpty && focus > .04f) {
                bool hc = VisualDesign.HighContrast;
                float grow = hc ? 0f : 1f;
                var ring = RectangleF.Inflate(face, grow, grow);
                using (var path = VisualDesign.RoundRect(ring.X, ring.Y, ring.Width, ring.Height, radius + grow))
                using (var pen = new Pen(hc ? SystemColors.Highlight : Color.FromArgb((int)(48 * focus), p.Accent), 2f))
                    g.DrawPath(pen, path);
            }
            return face;
        }

        internal static void DrawWell(Graphics g, RectangleF bounds, ThemePalette p) {
            Draw(g, bounds, p, ThemeColor.WellBackground, p.SegmentRadius, p.Tokens[ThemeColor.WellBorder]);
        }

        internal static void DrawSegment(Graphics g, RectangleF bounds, ThemePalette p, bool enabled) {
            Draw(g, bounds, p, ThemeColor.SegmentActiveBackground, p.SegmentButtonRadius,
                p.Tokens[ThemeColor.SegmentActiveBorder], null, enabled ? (Color?)null : Color.FromArgb(100, p.RaisedSurface));
        }

        internal static void DrawRailItem(Graphics g, RectangleF bounds, ThemePalette p) {
            Draw(g, bounds, p, ThemeColor.RailActiveBackground, p.RailItemRadius, p.Tokens[ThemeColor.RailActiveBorder]);
        }

        static RectangleF Draw(Graphics g, RectangleF bounds, ThemePalette p, ThemeColor slot, float radius,
            Color border, Color? fill = null, Color? tint = null, bool layered = false, bool prominent = false, Color? accent = null) {
            if (bounds.Width < 1f || bounds.Height < 1f) return RectangleF.Empty;
            bool selected = slot == ThemeColor.CardSelectedBackground;
            bool card = selected || slot == ThemeColor.CardBackground;
            bool well = slot == ThemeColor.WellBackground;
            bool active = slot == ThemeColor.SegmentActiveBackground || slot == ThemeColor.RailActiveBackground;
            bool hc = VisualDesign.HighContrast;
            bool dark = p.Tokens.IsNight;
            bool raised = !hc && p.Elevated && !well;
            bool retro = raised && p.ThemeKey == ThemeTokens6.Retro;
            bool neo = raised && p.ThemeKey == ThemeTokens6.Neumorphic;
            bool mica = raised && p.ThemeKey == ThemeTokens6.Mica;
            float width = card ? (selected ? p.Tokens[ThemeMetric.CardSelectedBorderWidth] : p.CardBorderWidth)
                : slot == ThemeColor.SegmentActiveBackground ? p.Tokens[ThemeMetric.SegmentActiveBorderWidth] : 1f;
            if (hc) {
                radius = card ? 6f : 4f;
                border = SystemColors.WindowText;
                bool highlighted = active || (slot == ThemeColor.ButtonBackground && fill == SystemColors.Highlight);
                fill = highlighted ? SystemColors.Highlight : SystemColors.Window;
                width = 1f;
            }
            var face = bounds;
            float lip = retro ? (card ? 3f : 2f) : 0f;
            float depth = card ? (layered || bounds.Height < 52f ? 3f : 7f) : active ? 2f : 3f;
            depth = Math.Min(depth, Math.Max(0f, (Math.Min(bounds.Width, bounds.Height) - 4f) / 2f));
            if (neo) face.Inflate(-depth, -depth);
            if (mica) {
                face.Inflate(-depth * .5f, 0f);
                face.Height -= depth;
            }
            face.Height -= lip;
            if (face.Height < 1f || face.Width < 1f) return RectangleF.Empty;
            var state = g.Save();
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                if (layered) g.CompositingMode = CompositingMode.SourceOver;
                using (var path = VisualDesign.RoundRect(face.X, face.Y, face.Width, face.Height, radius)) {
                    if (retro) {
                        Color edge = dark ? (card ? Color.FromArgb(16, 19, 22) : Color.FromArgb(17, 20, 23)) : border;
                        if (selected) edge = dark ? Color.FromArgb(28, 112, 90) : p.Accent;
                        // Include the outer half of the face stroke in the displaced silhouette.
                        var bottom = RectangleF.Inflate(face, .5f, .5f);
                        bottom.Offset(0, lip);
                        CompactRenderer.Fill(g, bottom, edge, radius + .5f);
                    } else if (neo) {
                        SoftShadow(g, face, radius, depth, -1, dark ? Color.FromArgb(39, 46, 59) : Color.White);
                        SoftShadow(g, face, radius, depth, 1, dark ? Color.FromArgb(19, 23, 30) : Color.FromArgb(200, 210, 224));
                    } else if (mica) {
                        // Keep the shadow out of the translucent glass.
                        var saved = g.Save();
                        try {
                            g.SetClip(path, CombineMode.Exclude);
                            SoftShadow(g, face, radius, depth, 0, dark ? Color.FromArgb(71, Color.Black) : Color.FromArgb(20, 20, 42, 72));
                        } finally { g.Restore(saved); }
                    }
                    var gradient = hc || fill.HasValue ? null : p.Tokens.GradientOf(slot);
                    if (gradient != null) {
                        // A layered popup has no opaque parent to composite glass against.
                        using (var brush = Gradient(face, gradient, layered ? p.WindowBackground : Color.Empty)) g.FillPath(brush, path);
                    } else {
                        using (var brush = new SolidBrush(fill ?? p.Tokens[slot])) g.FillPath(brush, path);
                    }
                    if (!hc && tint.HasValue) using (var brush = new SolidBrush(tint.Value)) g.FillPath(brush, path);
                    if (!hc && well && p.Elevated) Inset(g, face, radius, p);
                    if (raised && !neo && face.Width > 2f * radius) {
                        int alpha = mica ? (dark ? 51 : 245) : dark ? 21 : 255;
                        float y = face.Top + (border.A > 0 ? 1f : .5f);
                        using (var pen = new Pen(Color.FromArgb(alpha, Color.White), 1f))
                            g.DrawLine(pen, face.Left + radius, y, face.Right - radius, y);
                    }
                    if (border.A > 0 && width > 0f) {
                        using (var pen = new Pen(border, width)) g.DrawPath(pen, path);
                    }
                    if (!hc && card) {
                        if (!p.HasCardBorder && (selected || accent.HasValue)) {
                            // Selection and charging stay visible without outlining a borderless card.
                            CompactRenderer.Fill(g, new RectangleF(face.Left + 2f, face.Top + face.Height * .3f, 2f, face.Height * .4f), accent ?? p.Accent, 1f);
                        }
                        if (selected || prominent) MarkCard(g, face, p);
                    }
                }
            } finally { g.Restore(state); }
            return face;
        }

        // Overlapping, progressively smaller silhouettes approximate a short CSS blur.
        // One side remains flush with the face, so the two lights never muddy each other.
        static void SoftShadow(Graphics g, RectangleF face, float radius, float depth, int direction, Color color) {
            int steps = (int)Math.Ceiling(depth);
            for (int i = steps; i > 0; i--) {
                float offset = depth * i / steps;
                float spread = offset * .5f;
                var rect = RectangleF.Inflate(face, spread, spread);
                rect.Offset(direction * spread, direction < 0 ? -spread : spread);
                float weight = (steps + 1f - i) * 2f / (steps * (steps + 1f));
                int alpha = (int)Math.Ceiling(weight * color.A * (direction == 0 ? 1f : 1.45f));
                CompactRenderer.Fill(g, rect, Color.FromArgb(Math.Min(255, alpha), color), radius + spread);
            }
        }

        static void Inset(Graphics g, RectangleF face, float radius, ThemePalette p) {
            bool dark = p.Tokens.IsNight;
            if (p.ThemeKey == ThemeTokens6.Neumorphic) {
                Color shade = dark ? Color.FromArgb(16, 19, 25) : Color.FromArgb(196, 206, 220);
                Color light = dark ? Color.FromArgb(36, 43, 54) : Color.White;
                for (int i = 0; i < 4; i++) {
                    float d = .5f + i;
                    if (Math.Min(face.Width, face.Height) <= 2f * d) break;
                    int alpha = 195 - 47 * i;
                    using (var path = VisualDesign.RoundRect(face.X + d, face.Y + d, face.Width - 2f * d, face.Height - 2f * d, radius - d))
                    using (var brush = new LinearGradientBrush(face, Color.FromArgb(alpha, shade), Color.FromArgb(alpha, light), 45f, true))
                    using (var pen = new Pen(brush, 1f)) g.DrawPath(pen, path);
                }
            } else if (face.Width > 2f * radius) {
                bool glass = p.ThemeKey == ThemeTokens6.Mica;
                Color edge = glass ? Color.FromArgb(dark ? 23 : 158, Color.White) : Color.FromArgb(dark ? 90 : 20, Color.Black);
                using (var pen = new Pen(edge, glass ? 1f : 2f))
                    g.DrawLine(pen, face.Left + radius, face.Top + 1f, face.Right - radius, face.Top + 1f);
            }
        }

        static void MarkCard(Graphics g, RectangleF face, ThemePalette p) {
            if (face.Width < 12f || face.Height < 12f) return;
            bool mini = face.Height < 42f || face.Width < 52f;
            if (p.ThemeKey == ThemeTokens6.Leica) {
                float h = Math.Min(18f, face.Height * .44f);
                CompactRenderer.Fill(g, new RectangleF(face.X + 2f, face.Y + (face.Height - h) / 2f, mini ? 1.5f : 2.5f, h), p.Accent, 1f);
            } else if (p.ThemeKey == ThemeTokens6.Nothing) {
                // S1 ch-mark is a 6px right angle, mirrored at each corner.
                float inset = mini ? 2.5f : 4.5f, arm = mini ? 2.5f : 5.5f;
                using (var pen = new Pen(Color.FromArgb(165, p.Foreground), mini ? 1f : 1.5f)) {
                    for (int i = 0; i < 4; i++) {
                        bool left = (i & 1) == 0, top = (i & 2) == 0;
                        float x = left ? face.Left + inset : face.Right - inset;
                        float y = top ? face.Top + inset : face.Bottom - inset;
                        g.DrawLine(pen, x, y, x + (left ? arm : -arm), y);
                        g.DrawLine(pen, x, y, x, y + (top ? arm : -arm));
                    }
                }
                float dotX = face.Left + Math.Min(face.Width * .24f, 20f);
                float r = mini ? 1.5f : 2f;
                using (var dot = new SolidBrush(p.Accent)) g.FillEllipse(dot, dotX - r, face.Top + inset, 2f * r, 2f * r);
            }
        }
    }

    internal sealed class ControlCenterCard : Panel {
        readonly ThemePalette palette;
        readonly float dpi;
        bool syncingCardLayout;
        internal Color? AccentBorderColor { get; set; }
        internal RectangleF PaintedFace { get; private set; }

        internal ControlCenterCard(ThemePalette palette, bool dark, Padding padding, float dpi = 1f) {
            this.palette = palette;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            int rim = ControlCenterTokens.Px(2, this.dpi);
            int clearance = !VisualDesign.HighContrast && (palette.ThemeKey == ThemeTokens6.Neumorphic || palette.ThemeKey == ThemeTokens6.Mica)
                ? ControlCenterTokens.Px(9, this.dpi) : rim;
            Padding = new Padding(Math.Max(clearance, padding.Left + rim), Math.Max(clearance, padding.Top + rim),
                Math.Max(clearance, padding.Right + rim), Math.Max(clearance, padding.Bottom + rim));
            BackColor = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;
            ForeColor = palette.Foreground;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnLayout(LayoutEventArgs levent) {
            base.OnLayout(levent);
            if (syncingCardLayout || !AutoSize || AutoSizeMode != AutoSizeMode.GrowAndShrink || IsDisposed || Disposing || Controls.Count == 0) return;
            syncingCardLayout = true;
            try {
                // Re-stack docked rows if a child shrank during WinForms' re-entrant layout pass
                // (e.g. a setting row wrapping at 200px before widening to ~800px).
                bool needsRestack = false;
                int cursorTop = Padding.Top;
                for (int i = Controls.Count - 1; i >= 0; i--) {
                    var c = Controls[i];
                    if (c == null || !c.Visible || c.Dock != DockStyle.Top) continue;
                    int expectedTop = cursorTop + c.Margin.Top;
                    if (Math.Abs(c.Top - expectedTop) > 1) {
                        needsRestack = true;
                        break;
                    }
                    cursorTop = expectedTop + c.Height + c.Margin.Bottom;
                }
                if (needsRestack) {
                    base.OnLayout(levent);
                }
                int maxBottom = Padding.Top;
                for (int i = 0; i < Controls.Count; i++) {
                    var c = Controls[i];
                    if (c == null || !c.Visible) continue;
                    int b = c.Bottom + c.Margin.Bottom;
                    if (b > maxBottom) maxBottom = b;
                }
                int exactH = Math.Max(Padding.Vertical + 4, maxBottom + Padding.Bottom);
                if (Math.Abs(Height - exactH) >= 1) Height = exactH;
            } finally {
                syncingCardLayout = false;
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e) {
            // Paint entire background cleanly inside OnPaint using g.Clear() first to avoid GDI+ AntiAlias edge bleed.
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            ThemeSurfaceRenderer.PaintHost(g, this, palette);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            try {
                g.ScaleTransform(scale, scale);
                var bounds = new RectangleF(1.5f, 1.5f, Width / scale - 3f, Height / scale - 3f);
                var face = ThemeSurfaceRenderer.DrawCard(g, bounds, palette, prominent: AccentBorderColor.HasValue, accent: AccentBorderColor);
                PaintedFace = new RectangleF(face.X * scale, face.Y * scale, face.Width * scale, face.Height * scale);
            } finally { g.Restore(st); }
        }
    }

    internal enum ControlCenterButtonVariant { Secondary, Primary, Danger, Quiet, Segment }

    internal sealed class ControlCenterButton : Control {
        readonly ThemePalette palette;
        readonly bool dark;
        ControlCenterButtonVariant variant;
        readonly string symbolName;
        Font labelFont;
        float dpi;
        readonly SpringChannel hoverT = new SpringChannel(0f, SpringParams.Gentle);
        readonly SpringChannel pressT = new SpringChannel(0f, SpringParams.Snappy);
        object motionHandle;
        bool hovered, pressed;
        // Segment variant: the button paints its slice of a shared connected frame (see CreateTaskbarOffsetStepper).
        internal Control FrameOwner;
        internal bool SegmentLast;
        internal bool StaticText;

        internal void MakeStatic() {
            StaticText = true;
            TabStop = false;
            Cursor = Cursors.Default;
            AccessibleRole = AccessibleRole.StaticText;
        }

        internal ControlCenterButton(string text, ThemePalette palette, bool dark, Font font, ControlCenterButtonVariant variant = ControlCenterButtonVariant.Secondary, string symbolName = null, float dpi = 1f) {
            Text = text ?? "";
            this.palette = palette;
            this.dark = dark;
            this.variant = variant;
            this.symbolName = symbolName;
            this.labelFont = font;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            TabStop = true;
            Cursor = NativeCursors.Hand;
            AccessibleName = Text;
            AccessibleRole = AccessibleRole.PushButton;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor | ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, false);
            BackColor = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;

            var measured = TextRenderer.MeasureText(Text, font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            int iconSpace = String.IsNullOrEmpty(symbolName) ? 0 : ControlCenterTokens.Px(23, this.dpi);
            Size = new Size(Math.Max(ControlCenterTokens.Px(68, this.dpi), measured.Width + iconSpace + ControlCenterTokens.Px(24, this.dpi)), ControlCenterTokens.Px(ControlCenterTokens.ButtonHeight, this.dpi));
        }

        internal void SetVariant(ControlCenterButtonVariant next) {
            if (variant == next) return;
            variant = next;
            Invalidate();
        }

        internal void SetFontAndScale(Font font, float nextDpi) {
            if (font != null) this.labelFont = font;
            this.dpi = ControlCenterTokens.ScaleFor(null, nextDpi);
            Invalidate();
        }

        void Trigger() {
            if (!Enabled || StaticText || IsDisposed || Disposing) return;
            OnClick(EventArgs.Empty);
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool active = hoverT.Step(dt) | pressT.Step(dt);
                Invalidate();
                if (!active) motionHandle = null;
                return active;
            });
        }

        protected override void OnMouseEnter(EventArgs e) {
            hovered = !StaticText;
            hoverT.SetTarget(hovered ? 1f : 0f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            if (!hoverT.Settled) EnsureMotion();
            Invalidate();
            base.OnMouseEnter(e);
        }
        protected override void OnMouseLeave(EventArgs e) {
            hovered = false; pressed = false;
            bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            hoverT.SetTarget(0f, anim);
            pressT.SetTarget(0f, anim);
            if (!hoverT.Settled || !pressT.Settled) EnsureMotion();
            Invalidate();
            base.OnMouseLeave(e);
        }
        protected override void OnMouseDown(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left && Enabled && !StaticText) {
                pressed = true;
                pressT.SetTarget(1f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
                if (!pressT.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseDown(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) {
            bool fire = e.Button == MouseButtons.Left && pressed && Enabled && ClientRectangle.Contains(e.Location);
            if (e.Button == MouseButtons.Left) {
                pressed = false;
                pressT.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
                if (!pressT.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseUp(e);
            if (fire) Trigger();
        }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { pressed = false; pressT.Snap(0f); Invalidate(); base.OnLostFocus(e); }
        protected override void Dispose(bool disposing) {
            if (disposing && motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
            base.Dispose(disposing);
        }
        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { e.Handled = true; Trigger(); }
            base.OnKeyDown(e);
        }

        float LabelLogicalPx(float scale) {
            if (labelFont.Unit == GraphicsUnit.Pixel) return labelFont.Size / scale;
            return labelFont.SizeInPoints * 1.33f;
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            ThemeSurfaceRenderer.PaintHost(g, this, palette);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                using (CompactRenderer.BeginControlTextSurface(g)) {
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 4f || lh <= 4f) return;
                float labelPx = LabelLogicalPx(scale);

                if (variant == ControlCenterButtonVariant.Segment) { PaintSegment(g, scale, lw, lh, labelPx); return; }
                if (variant == ControlCenterButtonVariant.Quiet) { PaintQuiet(g, lw, lh, labelPx); return; }
                var rect = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                float ptVal = Math.Max(0f, Math.Min(1f, pressT.Value));
                if (ptVal > 0.005f && Enabled && !StaticText && SharedMotionDriver.MotionEnabled) {
                    float sc = 1f - 0.024f * ptVal;
                    g.TranslateTransform(lw / 2f, lh / 2f);
                    g.ScaleTransform(sc, sc);
                    g.TranslateTransform(-lw / 2f, -lh / 2f);
                }
                float ht = pressed ? 1f : Math.Max(0f, Math.Min(1f, hoverT.Value));
                Color fg;
                Color? fill = null, border = null, tint = null;
                if (VisualDesign.HighContrast) {
                    fill = pressed || hovered ? SystemColors.Highlight : SystemColors.Window;
                    fg = !Enabled ? SystemColors.GrayText : (pressed || hovered ? SystemColors.HighlightText : SystemColors.WindowText);
                } else if (!Enabled) {
                    fill = variant == ControlCenterButtonVariant.Primary ? palette.Track : palette.Card;
                    fg = palette.Muted;
                } else if (variant == ControlCenterButtonVariant.Danger) {
                    fg = ThemePalette.LevelColor(10, dark);
                    border = Color.FromArgb(dark ? 95 : 85, fg);
                    tint = Color.FromArgb(pressed ? (dark ? 42 : 28) : (int)Math.Round((dark ? 28 : 18) * ht), fg);
                } else {
                    bool primary = variant == ControlCenterButtonVariant.Primary;
                    if (primary) fill = palette.Selected;
                    fg = primary ? palette.SelectedForeground : palette.Foreground;
                    if (ht > .01f) {
                        var ov = palette.Interaction(pressed);
                        tint = Color.FromArgb((int)Math.Round(ov.A * ht), ov);
                    }
                }

                rect = ThemeSurfaceRenderer.DrawButton(g, rect, palette, fill, border, tint);
                if (rect.IsEmpty) return;
                float centerY = rect.Top + rect.Height / 2f;
                float textY = centerY - lh / 2f;
                if (!String.IsNullOrEmpty(symbolName)) {
                    var textSize = TextRenderer.MeasureText(Text, labelFont, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                    float totalW = 23f + textSize.Width / scale;
                    float sx = Math.Max(8f, (lw - totalW) / 2f);
                    var icon = new RectangleF(sx, centerY - 10f, 20f, 20f);
                    if (Array.IndexOf(SupporterBadgeVerifier.AllStyles, symbolName) >= 0) {
                        SupporterBadgeVerifier.DrawBadge(g, symbolName, RectangleF.Inflate(icon, -1f, -1f), fg, false);
                    } else if (!VectorIconRegistry.Draw(g, symbolName, icon, fg, IconRenderMode.Outline)) {
                        CompactRenderer.DrawSymbol(g, symbolName, RectangleF.Inflate(icon, -2f, -2f), fg);
                    }
                    CompactRenderer.DrawLabel(g, Text, new RectangleF(sx + 23f, textY, Math.Max(20f, lw - sx - 29f), lh), labelPx, variant == ControlCenterButtonVariant.Primary, fg, StringAlignment.Near);
                } else {
                    CompactRenderer.DrawLabel(g, Text, new RectangleF(6, textY, lw - 12, lh), labelPx, variant == ControlCenterButtonVariant.Primary, fg, StringAlignment.Center);
                }

                if (Focused && ShowFocusCues) {
                    // An accent ring disappears on the accent-filled primary button, so draw it inside in the text colour.
                    if (variant == ControlCenterButtonVariant.Primary) CompactRenderer.Outline(g, RectangleF.Inflate(rect, -2f, -2f), fg, 1.2f);
                    else CompactRenderer.Outline(g, rect, palette.Accent, 1f);
                }
                }
            } finally { g.Restore(st); }
        }

        void PaintSegment(Graphics g, float scale, float lw, float lh, float labelPx) {
            Control frame = FrameOwner ?? Parent;
            Color outer = ControlCenterTokens.OpaqueHostColor(frame ?? this, BackColor);
            g.Clear(outer);
            bool hc = VisualDesign.HighContrast;
            bool active = Enabled && !StaticText && (hovered || pressed);
            Color fill = hc ? SystemColors.Window : palette.RaisedSurface;
            var shape = new RectangleF(-Left / scale + 0.5f, -Top / scale + 0.5f, (frame == null ? Width : frame.Width) / scale - 1f, (frame == null ? Height : frame.Height) / scale - 1f);
            if (shape.Width <= 2f || shape.Height <= 2f) return;
            ThemeSurfaceRenderer.DrawWell(g, shape, palette);
            if (active) {
                using (var path = VisualDesign.RoundRect(shape.X, shape.Y, shape.Width, shape.Height, hc ? 4f : palette.SegmentRadius)) {
                    var state = g.Save();
                    g.SetClip(path, CombineMode.Intersect);
                    Color ov = hc ? SystemColors.Highlight : ThemePalette.Blend(fill, palette.Interaction(pressed), palette.Interaction(pressed).A);
                    using (var b = new SolidBrush(ov)) g.FillRectangle(b, 0, 0, lw, lh);
                    g.Restore(state);
                }
            }
            if (!SegmentLast) {
                using (var pen = new Pen(hc ? SystemColors.WindowText : Color.FromArgb(150, palette.Border), 1f)) g.DrawLine(pen, lw - 0.5f, 6f, lw - 0.5f, lh - 6f);
            }
            Color fg = hc ? (!Enabled ? SystemColors.GrayText : (active ? SystemColors.HighlightText : SystemColors.WindowText))
                : (!Enabled ? Color.FromArgb(125, palette.Muted) : palette.Foreground);
            CompactRenderer.DrawLabel(g, Text, new RectangleF(4, 0, Math.Max(10f, lw - 8f), lh), labelPx, false, fg, StringAlignment.Center);
            if (Focused && ShowFocusCues && !StaticText) CompactRenderer.Outline(g, new RectangleF(2.5f, 2.5f, lw - 5f, lh - 5f), hc ? SystemColors.Highlight : palette.Accent, 1f);
        }

        void PaintQuiet(Graphics g, float lw, float lh, float labelPx) {
            if (lw <= 6f || lh <= 8f) return;
            bool hc = VisualDesign.HighContrast;
            bool active = Enabled && (hovered || pressed);
            var rect = new RectangleF(1f, 3f, lw - 2f, lh - 6f);
            if (active) {
                CompactRenderer.Fill(g, rect, hc ? SystemColors.Highlight : palette.Interaction(pressed), hc ? 4f : palette.ButtonRadius);
            }
            Color fg = hc ? (!Enabled ? SystemColors.GrayText : (active ? SystemColors.HighlightText : SystemColors.WindowText))
                : (!Enabled ? Color.FromArgb(125, palette.Muted) : palette.Foreground);
            CompactRenderer.DrawLabel(g, Text, new RectangleF(4, 0, Math.Max(10f, lw - 8f), lh), labelPx, false, fg, StringAlignment.Center);
            if (Focused && ShowFocusCues) CompactRenderer.Outline(g, rect, hc ? SystemColors.Highlight : palette.Accent, 1f);
        }
    }

    internal enum ControlCenterBadgeTone { Muted, Positive, Accent }

    internal class BufferedPanel : Panel {
        internal BufferedPanel() {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        }
    }

    internal sealed class BufferedTableLayoutPanel : TableLayoutPanel {
        internal BufferedTableLayoutPanel() {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        }
    }

    internal sealed class BufferedFlowLayoutPanel : FlowLayoutPanel {
        internal BufferedFlowLayoutPanel() {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        }
    }

    internal sealed class SurfacePanel : BufferedPanel {
        internal Color? SurfaceColor { get; set; }
    }

    internal sealed class ControlCenterBadge : Control {
        readonly ThemePalette palette;
        readonly bool dark;
        readonly ControlCenterBadgeTone tone;
        readonly bool showDot;
        readonly bool plain;
        readonly float fontPx;
        readonly float measuredTextWidth;
        readonly float dpi;
        internal Color? SurfaceColor;

        internal ControlCenterBadge(string text, ThemePalette palette, bool dark, Font font, ControlCenterBadgeTone tone, bool showDot = false, bool plain = false, float dpi = 1f) {
            Text = text ?? "";
            this.palette = palette;
            this.dark = dark;
            this.tone = tone;
            this.plain = plain;
            this.showDot = showDot && !plain;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.fontPx = plain ? (VisualDesign.LargeFont ? 13f : 12f) : (VisualDesign.LargeFont ? 12f : 11f);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = palette.Card;

            bool bold = tone != ControlCenterBadgeTone.Muted;
            using (var bmp = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(bmp))
            using (var measureFont = new Font("Microsoft YaHei UI", fontPx, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces }) {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                measuredTextWidth = (float)Math.Ceiling(g.MeasureString(Text, measureFont, Int32.MaxValue, sf).Width) + 2f;
            }
            float dotBlock = this.showDot ? 11f : 0f;
            int padX = 11;
            int logicalH = VisualDesign.LargeFont ? 24 : 22;
            int logicalW = plain
                ? (int)Math.Ceiling(measuredTextWidth) + 2
                : Math.Max(52, (int)Math.Ceiling(measuredTextWidth + dotBlock) + padX * 2);
            Size = ControlCenterTokens.Sz(logicalW, logicalH, this.dpi);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color hostBg = SurfaceColor.HasValue && SurfaceColor.Value.A == 255 ? SurfaceColor.Value : ControlCenterTokens.OpaqueHostColor(this, palette.Card);
            g.Clear(hostBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 4f || lh <= 4f) return;

                var rect = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                Color fill, fg, dotColor;
                if (VisualDesign.HighContrast) {
                    fill = SystemColors.Window;
                    fg = SystemColors.WindowText;
                    dotColor = SystemColors.Highlight;
                } else if (tone == ControlCenterBadgeTone.Positive) {
                    dotColor = ThemePalette.LevelColor(90, dark);
                    fill = Color.FromArgb(dark ? 34 : 26, dotColor);
                    fg = dark ? Color.FromArgb(148, 232, 184) : Color.FromArgb(20, 118, 68);
                } else if (tone == ControlCenterBadgeTone.Accent) {
                    dotColor = ThemePalette.LevelColor(40, dark);
                    fill = Color.FromArgb(dark ? 32 : 24, dotColor);
                    fg = dark ? Color.FromArgb(245, 206, 128) : Color.FromArgb(148, 92, 12);
                } else {
                    dotColor = palette.Muted;
                    fill = palette.RaisedSurface;
                    fg = palette.Muted;
                }

                if (plain) {
                    // Pure typography: weight and colour carry the state, no pill and no dot.
                    if (!VisualDesign.HighContrast && tone == ControlCenterBadgeTone.Muted) fg = ControlCenterTokens.SecondaryText(palette, dark);
                    bool plainBold = tone != ControlCenterBadgeTone.Muted;
                    using (CompactRenderer.BeginControlTextSurface(g)) {
                        CompactRenderer.DrawLabel(g, Text, new RectangleF(0f, 0f, Math.Max(16f, lw), lh), fontPx, plainBold, fg, StringAlignment.Near, StringTrimming.None);
                    }
                    return;
                }
                CompactRenderer.Fill(g, rect, fill, rect.Height / 2f);
                if (VisualDesign.HighContrast) {
                    using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, rect.Height / 2f))
                    using (var pen = new Pen(SystemColors.WindowText, 1f)) g.DrawPath(pen, path);
                }

                bool bold = tone != ControlCenterBadgeTone.Muted;
                float dotSize = 6f;
                float gap = 5f;
                float contentW = (showDot ? dotSize + gap : 0f) + measuredTextWidth;
                float startX = Math.Max(6f, (lw - contentW) / 2f);
                if (showDot) {
                    using (var b = new SolidBrush(dotColor)) g.FillEllipse(b, startX, (lh - dotSize) / 2f, dotSize, dotSize);
                    startX += dotSize + gap;
                }
                using (CompactRenderer.BeginControlTextSurface(g)) {
                    CompactRenderer.DrawLabel(g, Text, new RectangleF(startX, 0f, Math.Max(16f, lw - startX - 4f), lh), fontPx, bold, fg, StringAlignment.Near, StringTrimming.None);
                }
            } finally { g.Restore(st); }
        }

        // Owner-drawn pill helper for cards whose background changes on hover/selection/rounded corners.
        // Never add ControlCenterBadge as a child HWND over a rounded or color-shifting owner-drawn surface.
        internal static void DrawPill(
            Graphics g,
            RectangleF rect,
            string text,
            Color fill,
            Color fg,
            float fontPx = 10.5f,
            bool bold = true,
            Color? borderColor = null,
            Color? dotColor = null) {
            if (g == null || rect.Width <= 4f || rect.Height <= 4f || String.IsNullOrEmpty(text)) return;
            float radius = rect.Height / 2f;
            if (VisualDesign.HighContrast) {
                CompactRenderer.Fill(g, rect, SystemColors.Window, radius);
                using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                using (var pen = new Pen(SystemColors.WindowText, 1f)) {
                    g.DrawPath(pen, path);
                }
                if (dotColor.HasValue) {
                    using (var dotB = new SolidBrush(SystemColors.Highlight)) {
                        g.FillEllipse(dotB, rect.X + 8f, rect.Y + (rect.Height - 5.5f) / 2f, 5.5f, 5.5f);
                    }
                    CompactRenderer.DrawLabel(g, text, new RectangleF(rect.X + 15f, rect.Y, Math.Max(8f, rect.Width - 19f), rect.Height), fontPx, bold, SystemColors.WindowText, StringAlignment.Center, StringTrimming.None);
                } else {
                    CompactRenderer.DrawLabel(g, text, rect, fontPx, bold, SystemColors.WindowText, StringAlignment.Center, StringTrimming.None);
                }
                return;
            }
            CompactRenderer.Fill(g, rect, fill, radius);
            if (borderColor.HasValue && borderColor.Value.A > 0) {
                using (var bp = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                using (var pen = new Pen(borderColor.Value, 0.9f)) {
                    g.DrawPath(pen, bp);
                }
            }
            if (dotColor.HasValue) {
                using (var dotB = new SolidBrush(dotColor.Value)) {
                    g.FillEllipse(dotB, rect.X + 8f, rect.Y + (rect.Height - 5.5f) / 2f, 5.5f, 5.5f);
                }
                CompactRenderer.DrawLabel(g, text, new RectangleF(rect.X + 15f, rect.Y, Math.Max(8f, rect.Width - 19f), rect.Height), fontPx, bold, fg, StringAlignment.Center, StringTrimming.None);
            } else {
                CompactRenderer.DrawLabel(g, text, rect, fontPx, bold, fg, StringAlignment.Center, StringTrimming.None);
            }
        }
    }

    internal static class InputPulseVisuals {
        internal const float FadeInSeconds = 0.16f;
        internal const float FadeOutSeconds = 0.24f;
        internal const float LeftBarWidthPx = 3f;
        internal const float CapsuleDotDiameterPx = 6f;
        internal const float MinTitleCapsuleGapPx = 4f;

        internal static string NormalizeKind(string kind) {
            return String.Equals(kind, "keyboard", StringComparison.OrdinalIgnoreCase) ? "keyboard" : "mouse";
        }

        internal static string LabelForKind(string kind) {
            return String.Equals(kind, "keyboard", StringComparison.OrdinalIgnoreCase)
                ? Localization.T("controls.highlight.keyboard", "正在输入")
                : Localization.T("controls.highlight.mouse", "当前活动");
        }

        internal static Color AccentColor(bool dark) {
            return AccentColor("mouse", dark);
        }

        internal static Color AccentColor(string kind, bool dark) {
            if (VisualDesign.HighContrast) return SystemColors.Highlight;
            if (String.Equals(kind, "keyboard", StringComparison.OrdinalIgnoreCase)) {
                return dark ? Color.FromArgb(0x7C, 0xC0, 0xFF) : Color.FromArgb(0x0B, 0x5E, 0xC0);
            }
            return dark ? Color.FromArgb(0x34, 0xD3, 0x99) : Color.FromArgb(0x0A, 0x68, 0x43);
        }

        internal static Color TextColor(bool dark) {
            return TextColor("mouse", dark);
        }

        internal static Color TextColor(string kind, bool dark) {
            if (VisualDesign.HighContrast) return SystemColors.Highlight;
            if (String.Equals(kind, "keyboard", StringComparison.OrdinalIgnoreCase)) {
                return dark ? Color.FromArgb(0x7C, 0xC0, 0xFF) : Color.FromArgb(0x0B, 0x5E, 0xC0);
            }
            return dark ? Color.FromArgb(0x6E, 0xE7, 0xB7) : Color.FromArgb(0x0A, 0x68, 0x43);
        }

        internal static Color SoftFillColor(string kind, bool dark) {
            if (VisualDesign.HighContrast) return SystemColors.Window;
            if (String.Equals(kind, "keyboard", StringComparison.OrdinalIgnoreCase)) {
                return dark ? Color.FromArgb(0x18, 0x2F, 0x4D) : Color.FromArgb(0xE6, 0xF0, 0xFC);
            }
            return dark ? Color.FromArgb(0x13, 0x31, 0x28) : Color.FromArgb(0xE3, 0xF5, 0xEC);
        }

        internal static RectangleF ComputeLeftSignalBarRect(RectangleF cardRect, float verticalInset = 8f) {
            float inset = Math.Max(0f, Math.Min(verticalInset, Math.Max(0f, cardRect.Height / 2f - 4f)));
            float h = Math.Max(8f, cardRect.Height - inset * 2f);
            return new RectangleF(cardRect.X, cardRect.Y + inset, LeftBarWidthPx, h);
        }

        internal static void DrawLeftSignalBar(Graphics g, RectangleF cardRect, Color c, float alpha, float verticalInset = 8f) {
            if (g == null || alpha <= 0.01f || cardRect.Height <= 4f) return;
            float a = Math.Max(0f, Math.Min(1f, alpha));
            RectangleF bar = ComputeLeftSignalBarRect(cardRect, verticalInset);
            Color fill = VisualDesign.HighContrast
                ? SystemColors.Highlight
                : Color.FromArgb((int)Math.Round(255f * a), c);
            if (fill.A <= 0) return;
            CompactRenderer.Fill(g, bar, fill, LeftBarWidthPx / 2f);
        }

        internal static float ComputeTitleOverlapPx(RectangleF titleRect, RectangleF indicatorRect) {
            if (titleRect.IsEmpty || indicatorRect.IsEmpty) return 0f;
            float overlapY = Math.Min(titleRect.Bottom, indicatorRect.Bottom) - Math.Max(titleRect.Top, indicatorRect.Top);
            if (overlapY <= 0.01f) return 0f;
            float overlapX = Math.Min(titleRect.Right, indicatorRect.Right) - Math.Max(titleRect.Left, indicatorRect.Left);
            return overlapX > 0f ? overlapX : 0f;
        }

        internal static RectangleF ComputeInlineCapsuleRect(RectangleF containerRect, RectangleF titleRect, float desiredWidth, float capsuleHeight = 19f, float rightPad = 10f) {
            float h = Math.Max(14f, Math.Min(capsuleHeight, Math.Max(14f, containerRect.Height - 2f)));
            float y = containerRect.Y + (containerRect.Height - h) / 2f;
            float rightEdge = containerRect.Right - Math.Max(0f, rightPad);
            bool sameRow = !titleRect.IsEmpty && (Math.Min(titleRect.Bottom, y + h) - Math.Max(titleRect.Top, y) > 0.01f);
            float minLeft = sameRow ? (titleRect.Right + MinTitleCapsuleGapPx) : (containerRect.Left + Math.Max(0f, rightPad));
            float availW = Math.Max(0f, rightEdge - minLeft);
            if (availW < 12f) return RectangleF.Empty;
            float w = Math.Min(Math.Max(16f, desiredWidth), availW);
            return new RectangleF(rightEdge - w, y, w, h);
        }

        internal static void DrawInlineSignalCapsule(Graphics g, RectangleF capsuleRect, string kind, Color accent, float alpha, bool dark) {
            if (g == null || capsuleRect.IsEmpty || capsuleRect.Width < 12f || capsuleRect.Height < 12f || alpha <= 0.01f) return;
            float a = Math.Max(0f, Math.Min(1f, alpha));
            string normKind = NormalizeKind(kind);
            string label = LabelForKind(normKind);
            float radius = capsuleRect.Height / 2f;
            Color bg = VisualDesign.HighContrast
                ? SystemColors.Window
                : Color.FromArgb((int)Math.Round(235f * a), SoftFillColor(normKind, dark));
            Color border = VisualDesign.HighContrast
                ? SystemColors.Highlight
                : Color.FromArgb((int)Math.Round((dark ? 190f : 165f) * a), accent);
            Color dotCol = VisualDesign.HighContrast
                ? SystemColors.Highlight
                : Color.FromArgb((int)Math.Round(255f * a), accent);
            Color txtCol = VisualDesign.HighContrast
                ? SystemColors.Highlight
                : Color.FromArgb((int)Math.Round(255f * a), TextColor(normKind, dark));

            CompactRenderer.Fill(g, capsuleRect, bg, radius);
            if (border.A > 0) {
                using (var p = VisualDesign.RoundRect(capsuleRect.X, capsuleRect.Y, capsuleRect.Width, capsuleRect.Height, radius))
                using (var pen = new Pen(border, 1f)) {
                    g.DrawPath(pen, p);
                }
            }
            float dotD = CapsuleDotDiameterPx;
            float dotX = capsuleRect.X + 7f;
            float dotY = capsuleRect.Y + (capsuleRect.Height - dotD) / 2f;
            if (dotCol.A > 0) {
                using (var br = new SolidBrush(dotCol)) {
                    g.FillEllipse(br, dotX, dotY, dotD, dotD);
                }
            }
            float textX = dotX + dotD + 4.5f;
            float textW = capsuleRect.Right - textX - 5f;
            if (textW > 6f && txtCol.A > 4) {
                var prevHint = g.TextRenderingHint;
                try {
                    if (a < 0.99f && !VisualDesign.HighContrast) {
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        using (CompactRenderer.BeginOffscreenAlphaText()) {
                            CompactRenderer.DrawLabel(g, label, new RectangleF(textX, capsuleRect.Y, textW, capsuleRect.Height), 10.5f, true, txtCol, StringAlignment.Near, StringTrimming.EllipsisCharacter);
                        }
                    } else {
                        CompactRenderer.DrawLabel(g, label, new RectangleF(textX, capsuleRect.Y, textW, capsuleRect.Height), 10.5f, true, txtCol, StringAlignment.Near, StringTrimming.EllipsisCharacter);
                    }
                } finally {
                    g.TextRenderingHint = prevHint;
                }
            }
        }

        // Crisp 6px solid signal dot (legacy r*3.4 fuzzy neon halo and dark socket removed per D3-B).
        internal static void DrawJewel(Graphics g, float cx, float cy, float r, Color c, float alpha, bool dark) {
            if (g == null || alpha <= 0.01f || r <= 0.5f) return;
            float a = Math.Max(0f, Math.Min(1f, alpha));
            float dotR = Math.Min(CapsuleDotDiameterPx / 2f, Math.Max(1.5f, r));
            if (VisualDesign.HighContrast) {
                using (var ringB = new SolidBrush(SystemColors.Window)) g.FillEllipse(ringB, cx - dotR - 1f, cy - dotR - 1f, (dotR + 1f) * 2f, (dotR + 1f) * 2f);
                using (var coreB = new SolidBrush(SystemColors.Highlight)) g.FillEllipse(coreB, cx - dotR, cy - dotR, dotR * 2f, dotR * 2f);
                return;
            }
            int dotA = (int)Math.Round(255f * a);
            if (dotA > 0) {
                using (var dotB = new SolidBrush(Color.FromArgb(dotA, c))) {
                    g.FillEllipse(dotB, cx - dotR, cy - dotR, dotR * 2f, dotR * 2f);
                }
            }
        }
    }

    internal sealed class DeviceListRow : Panel {
        bool pulseActive;
        DateTime pulseUntilUtc;
        string pulseKind = "mouse";
        float pulseAlpha;
        object pulseMotionHandle;

        internal DeviceListRow() {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        internal bool HasActiveInputPulse {
            get { return pulseActive && DateTime.UtcNow < pulseUntilUtc; }
        }

        internal string ActiveInputPulseKind {
            get { return HasActiveInputPulse ? pulseKind : null; }
        }

        internal float EffectivePulseAlpha() {
            if (pulseActive && DateTime.UtcNow >= pulseUntilUtc) {
                ClearInputPulse();
            }
            if (VisualDesign.HighContrast) return pulseActive ? 1f : 0f;
            return Math.Max(0f, Math.Min(1f, pulseAlpha));
        }

        internal string CurrentPulseKind { get { return pulseKind; } }

        bool ShouldAnimatePulse() {
            return SharedMotionDriver.MotionEnabled && !PopupPages.Reduced && !VisualDesign.HighContrast && IsHandleCreated && Visible;
        }

        internal void SetInputPulse(DateTime untilUtc, string kind = "mouse") {
            if (IsDisposed || Disposing) return;
            if (untilUtc <= DateTime.UtcNow) {
                ClearInputPulse();
                return;
            }
            pulseKind = InputPulseVisuals.NormalizeKind(kind);
            pulseUntilUtc = untilUtc;
            pulseActive = true;
            if (!ShouldAnimatePulse()) {
                pulseAlpha = 1f;
                StopPulseMotion();
                Invalidate();
                return;
            }
            EnsurePulseMotion();
            Invalidate();
        }

        internal bool ExpireInputPulse(DateTime nowUtc) {
            if (!pulseActive) return false;
            if (nowUtc < pulseUntilUtc) return true;
            ClearInputPulse();
            return false;
        }

        internal void ClearInputPulse() {
            if (!pulseActive && pulseAlpha <= 0.001f) return;
            pulseActive = false;
            if (!ShouldAnimatePulse()) {
                pulseAlpha = 0f;
                StopPulseMotion();
                Invalidate();
                return;
            }
            EnsurePulseMotion();
            Invalidate();
        }

        void EnsurePulseMotion() {
            if (pulseMotionHandle != null || IsDisposed || Disposing) return;
            pulseMotionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { pulseMotionHandle = null; return false; }
                if (pulseActive && DateTime.UtcNow >= pulseUntilUtc) pulseActive = false;
                float clamped = Math.Min(0.05f, Math.Max(0.001f, dt));
                float target = pulseActive ? 1f : 0f;
                if (Math.Abs(pulseAlpha - target) <= 0.004f) {
                    pulseAlpha = target;
                    pulseMotionHandle = null;
                    Invalidate();
                    return false;
                }
                if (target > pulseAlpha) {
                    pulseAlpha = Math.Min(1f, pulseAlpha + clamped / InputPulseVisuals.FadeInSeconds);
                } else {
                    pulseAlpha = Math.Max(0f, pulseAlpha - clamped / InputPulseVisuals.FadeOutSeconds);
                }
                Invalidate();
                if (Math.Abs(pulseAlpha - target) <= 0.004f) {
                    pulseAlpha = target;
                    pulseMotionHandle = null;
                    return false;
                }
                return true;
            });
        }

        void StopPulseMotion() {
            if (pulseMotionHandle != null) {
                SharedMotionDriver.Unsubscribe(pulseMotionHandle);
                pulseMotionHandle = null;
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing) StopPulseMotion();
            base.Dispose(disposing);
        }
    }

    // Hybrid Fluent owner-drawn rounded TextBox container wrapping a borderless native TextBox for full IME/accessibility.
    internal sealed class ControlCenterTextBox : Panel {
        readonly ThemePalette palette;
        readonly TextBox inner;
        float dpi;
        bool hovered, focused;

        internal event EventHandler Committed;

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        const int WM_LBUTTONDOWN = 0x0201;
        const int MK_LBUTTON = 0x0001;

        bool committingOnEnter;

        internal ControlCenterTextBox(string initialText, ThemePalette palette, bool dark, Font font, int width = 196, float dpi = 1f) {
            this.palette = palette;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            Size = ControlCenterTokens.Sz(width, 32, this.dpi);
            BackColor = palette.Card;
            Cursor = Cursors.IBeam;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            inner = new TextBox {
                BorderStyle = BorderStyle.None,
                Text = initialText ?? "",
                Font = font,
                ShortcutsEnabled = true,
                BackColor = ThemeSurfaceRenderer.SearchFill(palette),
                ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : palette.Foreground,
                Location = new Point(ControlCenterTokens.Px(10, this.dpi), ControlCenterTokens.Px(7, this.dpi)),
                Width = Math.Max(ControlCenterTokens.Px(40, this.dpi), Width - ControlCenterTokens.Px(20, this.dpi))
            };
            inner.GotFocus += delegate {
                if (IsDisposed || Disposing || inner.IsDisposed || inner.Disposing) return;
                focused = true; Invalidate();
            };
            inner.LostFocus += delegate {
                focused = false;
                if (IsDisposed || Disposing || inner.IsDisposed || inner.Disposing) return;
                Invalidate();
                if (!committingOnEnter && Committed != null) Committed(this, EventArgs.Empty);
            };
            inner.MouseEnter += delegate { hovered = true; Invalidate(); };
            inner.MouseLeave += delegate { hovered = false; Invalidate(); };
            inner.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Control && e.KeyCode == Keys.A) {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    inner.SelectAll();
                    return;
                }
                if (e.KeyCode == Keys.Enter) {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    if (IsDisposed || Disposing || inner.IsDisposed || inner.Disposing) return;
                    if (Committed != null) {
                        committingOnEnter = true;
                        try { Committed(this, EventArgs.Empty); }
                        finally { committingOnEnter = false; }
                    }
                }
            };
            Controls.Add(inner);
            Resize += delegate { PositionInner(); };
            MouseEnter += delegate { hovered = true; Invalidate(); };
            MouseLeave += delegate { hovered = false; Invalidate(); };
            PositionInner();
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            base.OnMouseDown(e);
            if (!IsDisposed && !Disposing && !inner.IsDisposed && !inner.Disposing) {
                inner.Focus();
                if (!IsDisposed && !Disposing && !inner.IsDisposed && !inner.Disposing && e.Button == MouseButtons.Left && inner.IsHandleCreated) {
                    int ix = Math.Max(0, Math.Min(Math.Max(0, inner.ClientSize.Width - 1), e.X - inner.Left));
                    int iy = Math.Max(0, Math.Min(Math.Max(0, inner.ClientSize.Height - 1), e.Y - inner.Top));
                    IntPtr lParam = (IntPtr)((iy << 16) | (ix & 0xFFFF));
                    SendMessage(inner.Handle, WM_LBUTTONDOWN, (IntPtr)MK_LBUTTON, lParam);
                }
            }
        }

        internal string ValueText { get { return inner.Text; } }
        internal void SetFontAndScale(Font font, int logicalWidth, float nextDpi) {
            dpi = ControlCenterTokens.ScaleFor(null, nextDpi);
            Size = ControlCenterTokens.Sz(logicalWidth, 32, dpi);
            if (inner != null && !inner.IsDisposed) {
                if (font != null) inner.Font = font;
                int padX = ControlCenterTokens.Px(10, dpi);
                int padY = Math.Max(2, (Height - inner.PreferredHeight) / 2);
                inner.SetBounds(padX, padY, Math.Max(ControlCenterTokens.Px(40, dpi), Width - padX * 2), inner.PreferredHeight);
            }
            Invalidate();
        }

        internal TextBox InnerBox { get { return inner; } }

        void PositionInner() {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            int padX = ControlCenterTokens.Px(11, scale);
            int ih = Math.Max(ControlCenterTokens.Px(14, scale), inner.PreferredHeight);
            int y = Math.Max(ControlCenterTokens.Px(4, scale), (Height - ih) / 2);
            inner.SetBounds(padX, y, Math.Max(ControlCenterTokens.Px(40, scale), Width - padX * 2), ih);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            ThemeSurfaceRenderer.PaintHost(g, this, palette);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 4f || lh <= 4f) return;

                var rect = ThemeSurfaceRenderer.DrawSearch(g, new RectangleF(1f, 1f, lw - 2f, lh - 2f),
                    palette, hovered, focused ? 1f : 0f);

                // Fluent bottom accent bar when focused
                float pad = ThemeSurfaceRenderer.SearchRadius(palette);
                if (focused && !VisualDesign.HighContrast && rect.Width > 2f * pad) {
                    using (var accentPen = new Pen(palette.Selected, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        g.DrawLine(accentPen, rect.Left + pad, rect.Bottom - 0.5f, rect.Right - pad, rect.Bottom - 0.5f);
                    }
                }
            } finally { g.Restore(st); }
        }
    }

    internal sealed class ControlCenterToggle : Control {
        bool isChecked, hovered, pressed;
        ThemePalette palette;
        bool dark;
        readonly float dpi;
        readonly SpringChannel knobPos = new SpringChannel(0f, SpringParams.AppleSwitch);
        readonly SpringChannel knobSquish = new SpringChannel(0f, SpringParams.AppleSwitch);
        object motionHandle;

        internal event EventHandler Toggled;

        internal bool IsAnimating { get { return motionHandle != null; } }
        internal float KnobStretchPixels { get { return Math.Max(0f, Math.Min(5.2f, knobSquish.Value * 5.2f)); } }

        internal void SimulatePressStateForTest(bool isDown) {
            pressed = isDown;
            bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            knobSquish.SetTarget(isDown ? 1f : 0f, anim);
            if (!knobSquish.Settled) EnsureMotion();
            Invalidate();
        }

        internal ControlCenterToggle(ThemePalette palette, bool dark, float dpi = 1f) {
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            TabStop = true;
            Cursor = NativeCursors.Hand;
            AccessibleRole = AccessibleRole.CheckButton;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor | ControlStyles.StandardDoubleClick, false);
            Size = ControlCenterTokens.Sz(40, 22, this.dpi);
            BackColor = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool a1 = knobPos.Step(dt);
                bool a2 = knobSquish.Step(dt);
                Invalidate();
                bool keep = a1 || a2;
                if (!keep) motionHandle = null;
                return keep;
            });
        }

        internal bool Checked {
            get { return isChecked; }
            set {
                if (isChecked == value) return;
                isChecked = value;
                bool animate = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
                knobPos.SetTarget(isChecked ? 1f : 0f, animate);
                if (!knobPos.Settled) EnsureMotion();
                Invalidate();
            }
        }

        internal void ApplyTheme(ThemePalette next, bool isDark, Color surface) {
            palette = next;
            dark = isDark;
            BackColor = VisualDesign.HighContrast ? SystemColors.Window : surface;
            Invalidate();
        }

        void Flip() {
            if (!Enabled) return;
            isChecked = !isChecked;
            bool animate = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            knobPos.SetTarget(isChecked ? 1f : 0f, animate);
            knobSquish.SetTarget(0f, animate);
            if (!knobPos.Settled || !knobSquish.Settled) EnsureMotion();
            TactileMicroSoundEngine.TryPlay(TactileSoundId.Click);
            Invalidate();
            if (Toggled != null) Toggled(this, EventArgs.Empty);
        }

        protected override void OnClick(EventArgs e) { base.OnClick(e); Flip(); }
        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) {
            hovered = false; pressed = false;
            knobSquish.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            if (!knobSquish.Settled) EnsureMotion();
            Invalidate(); base.OnMouseLeave(e);
        }
        protected override void OnMouseDown(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left && Enabled) {
                pressed = true;
                knobSquish.SetTarget(1f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
                if (!knobSquish.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseDown(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) {
            pressed = false;
            knobSquish.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            if (!knobSquish.Settled) EnsureMotion();
            Invalidate(); base.OnMouseUp(e);
        }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { pressed = false; knobSquish.Snap(0f); Invalidate(); base.OnLostFocus(e); }
        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { e.Handled = true; Flip(); }
            base.OnKeyDown(e);
        }
        protected override void Dispose(bool disposing) {
            if (disposing && motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            ThemeSurfaceRenderer.PaintHost(g, this, palette);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 4f || lh <= 4f) return;
                var rect = new RectangleF(1, 1, Math.Max(12, lw - 2), Math.Max(12, lh - 2));
                float radius = rect.Height / 2f;
                float rawT = knobPos.Value;
                float colorT = Math.Max(0f, Math.Min(1f, rawT));
                Color track = !Enabled
                    ? palette.Track
                    : (VisualDesign.HighContrast ? (isChecked ? palette.Selected : palette.Track) : SharedMotionDriver.LerpColor(palette.Track, palette.Selected, colorT));
                if (Enabled && (hovered || pressed) && !VisualDesign.HighContrast) {
                    var overlay = palette.Interaction(pressed);
                    track = ThemePalette.Blend(track, overlay, overlay.A);
                }
                CompactRenderer.Fill(g, rect, track, radius);
                if (!VisualDesign.HighContrast && colorT < 0.85f) {
                    int borderAlpha = (int)Math.Round((1f - colorT) * (dark ? 70f : 135f));
                    if (borderAlpha > 4) {
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                        using (var pen = new Pen(Color.FromArgb(borderAlpha, palette.Muted), 1f)) {
                            g.DrawPath(pen, path);
                        }
                    }
                }
                if (VisualDesign.HighContrast) {
                    using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                    using (var pen = new Pen(palette.Foreground, 1)) g.DrawPath(pen, path);
                }
                float inset = 3f;
                float knobSize = Math.Max(6f, rect.Height - inset * 2f);
                // 26-switch-apple: press micro-stretch anchored toward active edge, elastic rebound on release
                float stretch = Math.Max(0f, Math.Min(5.2f, knobSquish.Value * 5.2f));
                float knobW = knobSize + stretch;
                float travel = Math.Max(0f, (rect.Width - inset * 2f) - knobW);
                float clampedPos = Math.Max(-0.04f, Math.Min(1.04f, rawT));
                float knobX = Math.Max(rect.X + 1.5f, Math.Min(rect.Right - knobW - 1.5f, rect.X + inset + travel * clampedPos));
                var knob = new RectangleF(knobX, rect.Y + inset, knobW, knobSize);
                Color offKnob = VisualDesign.HighContrast ? palette.Foreground : dark ? palette.Muted : Color.White;
                Color knobColor = !Enabled ? palette.Muted : (VisualDesign.HighContrast ? (isChecked ? palette.SelectedForeground : offKnob) : SharedMotionDriver.LerpColor(offKnob, palette.SelectedForeground, colorT));
                CompactRenderer.Fill(g, knob, knobColor, knobSize / 2f);
                if (Enabled && colorT < 0.5f && !dark && !VisualDesign.HighContrast) {
                    using (var kp = VisualDesign.RoundRect(knob.X, knob.Y, knob.Width, knob.Height, knobSize / 2f))
                    using (var pen = new Pen(Color.FromArgb((int)Math.Round(255 * (1f - colorT * 2f)), palette.Border), 1)) g.DrawPath(pen, kp);
                }
                if (Focused && ShowFocusCues) {
                    var focusRect = new RectangleF(0.5f, 0.5f, Math.Max(2f, lw - 1f), Math.Max(2f, lh - 1f));
                    CompactRenderer.Outline(g, focusRect, palette.Accent, 1);
                }
            } finally { g.Restore(st); }
        }
    }

    // Semantic Fluent/Linear navigation sidebar (188px wide, collapses to 64px icon rail on narrow viewports).
    internal sealed class ControlCenterRail : Control {
        internal const int CollapsedSidebarWidth = 64;

        sealed class RailItem {
            internal ControlCenterPage Page;
            internal string Label;
            internal string Icon;
            internal int Group;
            internal bool Bottom;
            internal Rectangle Bounds;
        }

        readonly List<RailItem> items = new List<RailItem>();
        readonly ToolTip railTip;
        ThemePalette palette;
        bool dark;
        float dpi = 1f;
        bool compactMode;
        string lastTipText;
        ControlCenterPage selected = ControlCenterPage.Devices;
        int hovered = -1;
        readonly SpringChannel indicatorY = new SpringChannel(0f, SpringParams.Snappy);
        readonly SpringChannel hoverPillY = new SpringChannel(0f, new SpringParams(420f, 0.92f, 0.25f, 0.5f));
        readonly SpringChannel hoverPillAlpha = new SpringChannel(0f, new SpringParams(360f, 0.95f, 0.005f, 0.01f));
        readonly SpringChannel badgeHoverT = new SpringChannel(0f, SpringParams.Gentle);
        bool indicatorSeeded;
        bool hoverPillSeeded;
        bool badgeHovered;
        bool badgeShimmerActive;
        float badgeShimmerT;
        RectangleF supporterBadgeRect;
        object motionHandle;
        SupporterBadgeInfo activeSupporterBadge;
        string activeSupporterCardTheme;

        internal event EventHandler SupporterBadgeClicked;

        internal SupporterBadgeInfo ActiveSupporterBadge {
            get { return activeSupporterBadge; }
            set {
                bool same = (activeSupporterBadge == null && value == null)
                    || (activeSupporterBadge != null && value != null
                        && activeSupporterBadge.Nickname == value.Nickname
                        && activeSupporterBadge.BadgeStyle == value.BadgeStyle
                        && activeSupporterBadge.TierCode == value.TierCode);
                if (same) return;
                activeSupporterBadge = value;
                Invalidate();
            }
        }

        internal string ActiveSupporterCardTheme {
            get { return activeSupporterCardTheme; }
            set {
                string clean = SupporterBadgeVerifier.NormalizeCardTheme(value);
                if (String.Equals(activeSupporterCardTheme ?? "", clean, StringComparison.OrdinalIgnoreCase)) return;
                activeSupporterCardTheme = String.IsNullOrEmpty(clean) ? null : clean;
                Invalidate();
            }
        }

        internal event EventHandler<ControlCenterPage> PageSelected;

        internal ControlCenterRail(ThemePalette palette, bool dark, float dpi = 1f) {
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            TabStop = true;
            Width = ControlCenterTokens.Px(ControlCenterTokens.SidebarWidth, this.dpi);
            Dock = DockStyle.Left;
            AccessibleName = "控制中心导航";
            AccessibleRole = AccessibleRole.List;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            items.Add(new RailItem { Page = ControlCenterPage.Devices, Label = Localization.T("nav.devices", "设备"), Icon = "devices", Group = 0, Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.Scenes, Label = Localization.T("nav.scenes", "场景联动"), Icon = "scenes", Group = 0, Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.Studio, Label = Localization.T("nav.studio", "桌搭与报告"), Icon = "studio", Group = 0, Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.Appearance, Label = Localization.T("nav.appearance", "外观"), Icon = "look", Group = 1, Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.Placement, Label = Localization.T("nav.placement", "显示位置"), Icon = "place", Group = 1, Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.Taskbar, Label = Localization.T("nav.taskbar", "任务栏"), Icon = "taskbar", Group = 1, Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.DesktopPlugins, Label = Localization.T("nav.plugins", "桌面插件"), Icon = "plugins", Group = 1, Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.Reminders, Label = Localization.T("nav.alerts", "提醒"), Icon = "remind", Group = 1, Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.Diagnostics, Label = Localization.T("nav.diagnostics", "诊断与反馈"), Icon = "diag", Group = 2, Bottom = true });
            items.Add(new RailItem { Page = ControlCenterPage.Settings, Label = Localization.T("nav.settings", "设置"), Icon = "settings", Group = 2, Bottom = true });
            BackColor = palette.RailBackground;
            railTip = new ToolTip {
                InitialDelay = 180,
                ReshowDelay = 80,
                AutoPopDelay = 3000,
                ShowAlways = true,
                OwnerDraw = true
            };
            railTip.Popup += HandleRailTipPopup;
            railTip.Draw += HandleRailTipDraw;
        }

        internal bool CompactMode {
            get { return compactMode; }
            set {
                if (compactMode == value) return;
                compactMode = value;
                int logicalW = compactMode ? CollapsedSidebarWidth : ControlCenterTokens.SidebarWidth;
                Width = ControlCenterTokens.Px(logicalW, dpi);
                if (!compactMode) ClearCompactTooltip();
                SyncIndicatorTarget(false);
                Invalidate();
            }
        }

        void HandleRailTipPopup(object sender, PopupEventArgs e) {
            string txt = lastTipText ?? "";
            float px = (float)Math.Round(12f * ControlCenterTokens.ScaleFor(this, dpi));
            using (var font = new Font("Microsoft YaHei UI", Math.Max(11f, px), FontStyle.Regular, GraphicsUnit.Pixel)) {
                Size measured = TextRenderer.MeasureText(txt, font, new Size(260, 40), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                int padX = ControlCenterTokens.Px(10, dpi);
                int padY = ControlCenterTokens.Px(5, dpi);
                e.ToolTipSize = new Size(Math.Max(ControlCenterTokens.Px(44, dpi), measured.Width + padX * 2), Math.Max(ControlCenterTokens.Px(24, dpi), measured.Height + padY * 2));
            }
        }

        void HandleRailTipDraw(object sender, DrawToolTipEventArgs e) {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            Color bg = VisualDesign.HighContrast ? SystemColors.Info : palette.Card;
            Color fg = VisualDesign.HighContrast ? SystemColors.InfoText : palette.Foreground;
            Color bd = VisualDesign.HighContrast ? SystemColors.WindowText : palette.Border;
            using (var bgBrush = new SolidBrush(bg)) g.FillRectangle(bgBrush, e.Bounds);
            using (var borderPen = new Pen(bd, 1f)) g.DrawRectangle(borderPen, e.Bounds.X, e.Bounds.Y, Math.Max(1, e.Bounds.Width - 1), Math.Max(1, e.Bounds.Height - 1));
            float px = (float)Math.Round(12f * ControlCenterTokens.ScaleFor(this, dpi));
            using (var font = new Font("Microsoft YaHei UI", Math.Max(11f, px), FontStyle.Regular, GraphicsUnit.Pixel)) {
                TextRenderer.DrawText(g, e.ToolTipText ?? "", font, e.Bounds, fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
        }

        void UpdateCompactTooltip(string text) {
            if (!compactMode || String.IsNullOrEmpty(text) || IsDisposed || !IsHandleCreated || !Visible) {
                ClearCompactTooltip();
                return;
            }
            if (String.Equals(lastTipText, text, StringComparison.Ordinal)) return;
            lastTipText = text;
            try { railTip.SetToolTip(this, text); } catch (Exception) { lastTipText = null; }
        }

        void ClearCompactTooltip() {
            if (lastTipText == null) return;
            lastTipText = null;
            if (IsDisposed) return;
            try {
                if (IsHandleCreated) railTip.Hide(this);
                railTip.SetToolTip(this, null);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "rail_tip_clear:" + ex.GetType().Name);
            }
        }

        internal void RefreshLocalizedLabels() {
            for (int i = 0; i < items.Count; i++) {
                var it = items[i];
                if (it.Page == ControlCenterPage.Devices) it.Label = Localization.T("nav.devices", "设备");
                else if (it.Page == ControlCenterPage.Scenes) it.Label = Localization.T("nav.scenes", "场景联动");
                else if (it.Page == ControlCenterPage.Studio) it.Label = Localization.T("nav.studio", "桌搭与报告");
                else if (it.Page == ControlCenterPage.Appearance) it.Label = Localization.T("nav.appearance", "外观");
                else if (it.Page == ControlCenterPage.Placement) it.Label = Localization.T("nav.placement", "显示位置");
                else if (it.Page == ControlCenterPage.Taskbar) it.Label = Localization.T("nav.taskbar", "任务栏");
                else if (it.Page == ControlCenterPage.DesktopPlugins) it.Label = Localization.T("nav.plugins", "桌面插件");
                else if (it.Page == ControlCenterPage.Reminders) it.Label = Localization.T("nav.alerts", "提醒");
                else if (it.Page == ControlCenterPage.Diagnostics) it.Label = Localization.T("nav.diagnostics", "诊断与反馈");
                else if (it.Page == ControlCenterPage.Settings) it.Label = Localization.T("nav.settings", "设置");
            }
            Invalidate();
        }

        internal void ApplyDpi(float scale) {
            dpi = ControlCenterTokens.ScaleFor(null, scale);
            int logicalW = compactMode ? CollapsedSidebarWidth : ControlCenterTokens.SidebarWidth;
            Width = ControlCenterTokens.Px(logicalW, dpi);
            Invalidate();
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool active = indicatorY.Step(dt) | hoverPillY.Step(dt) | hoverPillAlpha.Step(dt) | badgeHoverT.Step(dt);
                if (badgeShimmerActive) {
                    badgeShimmerT += Math.Min(0.05f, Math.Max(0.001f, dt)) / 0.56f;
                    if (badgeShimmerT >= 1f) { badgeShimmerT = 1f; badgeShimmerActive = false; }
                    else active = true;
                }
                Invalidate();
                if (!active) motionHandle = null;
                return active;
            });
        }

        void SyncIndicatorTarget(bool allowMotion) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            LayoutItems(scale);
            int idx = items.FindIndex(delegate(RailItem it) { return it.Page == selected; });
            if (idx < 0) return;
            float targetCenterY = items[idx].Bounds.Y + items[idx].Bounds.Height / 2f;
            if (!indicatorSeeded || !allowMotion) {
                indicatorY.Snap(targetCenterY);
                indicatorSeeded = true;
            } else {
                indicatorY.SetTarget(targetCenterY, true);
                if (!indicatorY.Settled) EnsureMotion();
            }
        }

        internal ControlCenterPage SelectedPage {
            get { return selected; }
            set {
                if (selected == value) return;
                selected = value;
                SyncIndicatorTarget(SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
                Invalidate();
            }
        }

        internal void ApplyTheme(ThemePalette next, bool isDark) {
            palette = next;
            dark = isDark;
            BackColor = palette.RailBackground;
            Invalidate();
        }

        void LayoutItems(float scale) {
            int lw = Math.Max(CollapsedSidebarWidth, (int)Math.Round(Width / scale));
            int lh = Math.Max(80, (int)Math.Round(Height / scale));
            int padX = compactMode ? 10 : 12;
            int itemW = Math.Max(40, lw - padX * 2);
            int itemH = 34;
            int gap = 3;
            int groupGap = 12;
            int yTop = 74;
            int lastGroup = -1;
            // Short windows (small screen at high DPI): tighten the spacing so the bottom entries stay visible.
            if (yTop + items.Count * (itemH + gap) + groupGap + 34 > lh) {
                itemH = 30;
                gap = 2;
                groupGap = 6;
            }
            for (int i = 0; i < items.Count; i++) {
                if (!items[i].Bottom) {
                    if (lastGroup >= 0 && items[i].Group != lastGroup) yTop += groupGap;
                    items[i].Bounds = new Rectangle(padX, yTop, itemW, itemH);
                    yTop += itemH + gap;
                    lastGroup = items[i].Group;
                }
            }
            int bottomCount = 0;
            for (int i = 0; i < items.Count; i++) if (items[i].Bottom) bottomCount++;
            int yBot = Math.Max(yTop + 20, lh - 14 - bottomCount * itemH - Math.Max(0, bottomCount - 1) * gap);
            for (int i = 0; i < items.Count; i++) {
                if (items[i].Bottom) {
                    items[i].Bounds = new Rectangle(padX, yBot, itemW, itemH);
                    yBot += itemH + gap;
                }
            }
        }

        int HitIndex(Point p) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            LayoutItems(scale);
            var logical = new Point((int)Math.Round(p.X / scale), (int)Math.Round(p.Y / scale));
            for (int i = 0; i < items.Count; i++) if (items[i].Bounds.Contains(logical)) return i;
            return -1;
        }

        void SelectIndex(int index) {
            if (index < 0 || index >= items.Count) return;
            var next = items[index].Page;
            if (selected == next) return;
            selected = next;
            SyncIndicatorTarget(SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            Invalidate();
            if (PageSelected != null) PageSelected(this, next);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                if (motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
                if (railTip != null) railTip.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override bool IsInputKey(Keys keyData) {
            if (keyData == Keys.Up || keyData == Keys.Down || keyData == Keys.Home || keyData == Keys.End) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            int current = items.FindIndex(delegate(RailItem item) { return item.Page == selected; });
            if (e.KeyCode == Keys.Down) { e.Handled = true; SelectIndex((current + 1) % items.Count); }
            else if (e.KeyCode == Keys.Up) { e.Handled = true; SelectIndex((current - 1 + items.Count) % items.Count); }
            else if (e.KeyCode == Keys.Home) { e.Handled = true; SelectIndex(0); }
            else if (e.KeyCode == Keys.End) { e.Handled = true; SelectIndex(items.Count - 1); }
            base.OnKeyDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var logical = new PointF(e.X / scale, e.Y / scale);
            bool hitBadge = activeSupporterBadge != null && !supporterBadgeRect.IsEmpty && supporterBadgeRect.Contains(logical);
            int next = hitBadge ? -1 : HitIndex(e.Location);
            if (hitBadge != badgeHovered) {
                badgeHovered = hitBadge;
                bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
                badgeHoverT.SetTarget(badgeHovered ? 1f : 0f, anim);
                if (badgeHovered && anim) {
                    badgeShimmerT = 0f;
                    badgeShimmerActive = true;
                }
                if (!badgeHoverT.Settled || badgeShimmerActive) EnsureMotion();
                Cursor = (hitBadge || next >= 0) ? NativeCursors.Hand : Cursors.Default;
                Invalidate();
            }
            if (next != hovered) {
                hovered = next;
                bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
                if (hovered >= 0 && hovered < items.Count) {
                    float hy = items[hovered].Bounds.Y;
                    if (!hoverPillSeeded || hoverPillAlpha.Value < 0.04f || !anim) {
                        hoverPillY.Snap(hy);
                        hoverPillSeeded = true;
                    } else {
                        hoverPillY.SetTarget(hy, true);
                    }
                    hoverPillAlpha.SetTarget(items[hovered].Page == selected ? 0f : 1f, anim);
                } else {
                    hoverPillAlpha.SetTarget(0f, anim);
                }
                if (!hoverPillY.Settled || !hoverPillAlpha.Settled) EnsureMotion();
                Cursor = (hitBadge || hovered >= 0) ? NativeCursors.Hand : Cursors.Default;
                Invalidate();
            }
            if (compactMode) {
                if (hitBadge && activeSupporterBadge != null) UpdateCompactTooltip(activeSupporterBadge.TierLabel + " · " + activeSupporterBadge.Nickname);
                else if (hovered >= 0 && hovered < items.Count) UpdateCompactTooltip(items[hovered].Label);
                else ClearCompactTooltip();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) {
            hovered = -1;
            ClearCompactTooltip();
            bool leaveAnim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            hoverPillAlpha.SetTarget(0f, leaveAnim);
            if (!hoverPillAlpha.Settled) EnsureMotion();
            if (badgeHovered) {
                badgeHovered = false;
                badgeHoverT.SetTarget(0f, leaveAnim);
                if (!badgeHoverT.Settled) EnsureMotion();
            }
            Cursor = Cursors.Default;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left) {
                Focus();
                float scale = ControlCenterTokens.ScaleFor(this, dpi);
                var logical = new PointF(e.X / scale, e.Y / scale);
                if (activeSupporterBadge != null && !supporterBadgeRect.IsEmpty && supporterBadgeRect.Contains(logical)) {
                    if (SupporterBadgeClicked != null) SupporterBadgeClicked(this, EventArgs.Empty);
                    base.OnMouseDown(e);
                    return;
                }
                int idx = HitIndex(e.Location);
                if (idx >= 0) SelectIndex(idx);
            }
            base.OnMouseDown(e);
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnPaint(PaintEventArgs e) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            LayoutItems(scale);
            var g = e.Graphics;
            g.Clear(palette.RailBackground);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                using (CompactRenderer.BeginControlTextSurface(g)) {
                float lw = Width / scale, lh = Height / scale;

                // Subtle inset hairline divider (avoids harsh full-bleed seam against fused Win11 titlebar)
                Color seamColor = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(dark ? 22 : 16, palette.Foreground);
                using (var pen = new Pen(seamColor, 1f)) g.DrawLine(pen, lw - 1, 14, lw - 1, Math.Max(14, lh - 14));

                // Brand header (full logo+title when wide; centered glyph when collapsed to 64px)
                if (compactMode) {
                    ControlCenterIconLoader.DrawBrandGlyph(g, new RectangleF((lw - 28f) / 2f, 18f, 28f, 28f), dark);
                    using (var div = new Pen(VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 28 : 22, palette.Foreground), 1)) {
                        g.DrawLine(div, 12f, 60f, lw - 12f, 60f);
                    }
                } else {
                    ControlCenterIconLoader.DrawBrandGlyph(g, new RectangleF(16, 18, 28, 28), dark);
                    CompactRenderer.DrawLabel(g, "MyFinder", new RectangleF(52, 16, lw - 64, 18), 14f, true, palette.Foreground, StringAlignment.Near);
                    string ver = AppRuntime.Version ?? "1.4";
                    if (ver.Length > 14) ver = ver.Substring(0, 14);
                    CompactRenderer.DrawLabel(g, "v" + ver, new RectangleF(52, 34, lw - 64, 14), 10.5f, false, palette.Muted, StringAlignment.Near);
                    using (var div = new Pen(VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 28 : 22, palette.Foreground), 1)) {
                        g.DrawLine(div, 16, 60, lw - 16, 60);
                    }
                }

                // Divider between top core/efficiency group and appearance/notification group
                int prevGroup = -1;
                int prevGroupBottom = -1;
                for (int i = 0; i < items.Count; i++) {
                    if (items[i].Bottom) continue;
                    if (prevGroup >= 0 && items[i].Group != prevGroup) {
                        float dy = (prevGroupBottom + items[i].Bounds.Top) / 2f;
                        float gPad = compactMode ? 12f : 20f;
                        using (var gDiv = new Pen(VisualDesign.HighContrast ? palette.Border : Color.FromArgb(dark ? 22 : 18, palette.Foreground), 1f)) {
                            g.DrawLine(gDiv, gPad, dy, lw - gPad, dy);
                        }
                    }
                    prevGroup = items[i].Group;
                    prevGroupBottom = items[i].Bounds.Bottom;
                }

                // Divider before bottom group
                int lastTopBottom = 74;
                int firstBottomY = -1;
                for (int i = 0; i < items.Count; i++) {
                    if (!items[i].Bottom && items[i].Bounds.Bottom > lastTopBottom) lastTopBottom = items[i].Bounds.Bottom;
                    if (items[i].Bottom && firstBottomY < 0) { firstBottomY = items[i].Bounds.Top - 10; }
                }
                supporterBadgeRect = RectangleF.Empty;
                int availBadgeH = firstBottomY - lastTopBottom;
                if (activeSupporterBadge != null && availBadgeH >= 40) {
                    bool spacious = !compactMode && availBadgeH >= 52;
                    float bh = compactMode ? 32f : (spacious ? 38f : 26f);
                    float bht = Math.Max(0f, Math.Min(1f, badgeHoverT.Value));
                    var badgeRect = compactMode
                        ? new RectangleF((lw - 36f) / 2f, firstBottomY - bh - 8f - bht * 1.2f, 36f, bh)
                        : new RectangleF(12f, firstBottomY - bh - 8f - bht * 1.2f, Math.Max(40f, lw - 24f), bh);
                    supporterBadgeRect = badgeRect;
                    Color accent = VisualDesign.HighContrast ? palette.SelectedForeground : activeSupporterBadge.AccentColor(dark);
                    bool isFounder = activeSupporterBadge.IsFounder;
                    string effTheme = SupporterBadgeVerifier.EffectiveCardTheme(activeSupporterCardTheme, activeSupporterBadge);
                    bool darkBadge = dark || effTheme == "obsidian" || effTheme == "cyber";
                    Color thA, thB, thC, tone, thFg, thSub;
                    if (VisualDesign.HighContrast) {
                        thA = palette.Selected; thB = palette.Selected; thC = palette.Selected;
                        tone = palette.SelectedForeground; thFg = palette.SelectedForeground; thSub = palette.SelectedForeground;
                    } else {
                        SupporterBadgeVerifier.ResolveCardThemeColors(activeSupporterCardTheme, dark, activeSupporterBadge, accent,
                            out thA, out thB, out thC, out tone, out thFg, out thSub);
                    }
                    Color borderA = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(Math.Min(255, (isFounder ? (darkBadge ? 205 : 165) : (darkBadge ? 155 : 120)) + (int)(45 * bht)), tone);
                    Color borderB = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(darkBadge ? 92 : 76, effTheme == "cyber" ? Color.FromArgb(192, 132, 252) : tone);
                    using (var bp = VisualDesign.RoundRect(badgeRect.X, badgeRect.Y, badgeRect.Width, badgeRect.Height, spacious ? 10f : 8f)) {
                        var bClip = g.Save();
                        g.SetClip(bp, CombineMode.Intersect);
                        if (VisualDesign.HighContrast) {
                            g.FillRectangle(SystemBrushes.Highlight, badgeRect);
                        } else using (var bg = new LinearGradientBrush(badgeRect, thA, thC, 135f)) {
                            var cb = new ColorBlend(3);
                            cb.Colors = new[] { thA, thB, thC };
                            cb.Positions = new[] { 0f, 0.52f, 1f };
                            bg.InterpolationColors = cb;
                            g.FillRectangle(bg, badgeRect);
                        }
                        if (!VisualDesign.HighContrast && effTheme == "obsidian") {
                            using (var wPen = new Pen(Color.FromArgb(16, 255, 255, 255), 1f)) {
                                for (float wx = badgeRect.X - 40f; wx < badgeRect.Right + 40f; wx += 9f) {
                                    g.DrawLine(wPen, wx, badgeRect.Top, wx + badgeRect.Height, badgeRect.Bottom);
                                }
                            }
                        } else if (!VisualDesign.HighContrast && effTheme == "cyber") {
                            using (var cPen = new Pen(Color.FromArgb(24, 56, 189, 248), 1f)) {
                                g.DrawLine(cPen, badgeRect.Left, badgeRect.Top + badgeRect.Height * 0.5f, badgeRect.Right, badgeRect.Top + badgeRect.Height * 0.5f);
                            }
                        }
                        if (!VisualDesign.HighContrast && badgeShimmerActive && badgeShimmerT > 0f && badgeShimmerT < 1f) {
                            float sx = badgeRect.X - 50f + (badgeRect.Width + 100f) * badgeShimmerT;
                            var sPts = new[] { new PointF(sx, badgeRect.Top), new PointF(sx + 36f, badgeRect.Top), new PointF(sx + 10f, badgeRect.Bottom), new PointF(sx - 26f, badgeRect.Bottom) };
                            using (var sg = new LinearGradientBrush(new RectangleF(sx - 26f, badgeRect.Top, 62f, badgeRect.Height),
                                Color.FromArgb(0, 255, 255, 255), Color.FromArgb(darkBadge ? 62 : 92, 255, 255, 255), 0f)) {
                                sg.SetBlendTriangularShape(0.5f);
                                g.FillPolygon(sg, sPts);
                            }
                        }
                        g.Restore(bClip);
                        if (!VisualDesign.HighContrast) {
                            using (var rimPen = new Pen(Color.FromArgb(darkBadge ? 64 : 115, Color.White), 0.9f)) {
                                g.DrawLine(rimPen, badgeRect.Left + 8f, badgeRect.Top + 1f, badgeRect.Right - 8f, badgeRect.Top + 1f);
                            }
                        }
                        if (VisualDesign.HighContrast) {
                            g.DrawPath(SystemPens.WindowText, bp);
                        } else using (var bGrad = new LinearGradientBrush(badgeRect, borderA, borderB, LinearGradientMode.Vertical))
                        using (var bpen = new Pen(bGrad, isFounder || effTheme == "cyber" || effTheme == "obsidian" ? 1.25f : 1f)) {
                            g.DrawPath(bpen, bp);
                        }
                    }
                    string bSym = (activeSupporterBadge.BadgeStyle == "star" && isFounder) ? "crown" : activeSupporterBadge.BadgeStyle;
                    float badgeX = compactMode ? (badgeRect.Width - 22f) / 2f : spacious ? 9f : 3f;
                    var iconRect = new RectangleF(badgeRect.X + badgeX, badgeRect.Y + (badgeRect.Height - 22f) / 2f, 22f, 22f);
                    Color badgeInk = VisualDesign.HighContrast ? SystemColors.HighlightText : darkBadge ? Color.FromArgb(255, 244, 212) : tone;
                    SupporterBadgeVerifier.DrawBadge(g, bSym, iconRect, badgeInk, false);
                    if (spacious) {
                        float tx = iconRect.Right + 8f;
                        float tw = Math.Max(20f, badgeRect.Right - tx - 16f);
                        CompactRenderer.DrawLabel(g, activeSupporterBadge.TierLabel, new RectangleF(tx, badgeRect.Y + 4f, tw, 13f), 10f, false, thSub, StringAlignment.Near);
                        CompactRenderer.DrawLabel(g, activeSupporterBadge.Nickname, new RectangleF(tx, badgeRect.Y + 17f, tw, 16f), 12f, true, thFg, StringAlignment.Near);
                        CompactRenderer.DrawSymbol(g, "chevron", new RectangleF(badgeRect.Right - 14f, badgeRect.Y + (badgeRect.Height - 10f) / 2f, 10f, 10f), VisualDesign.HighContrast ? palette.SelectedForeground : Color.FromArgb(145 + (int)(85 * bht), tone));
                    } else if (!compactMode) {
                        CompactRenderer.DrawLabel(g, activeSupporterBadge.RailText, new RectangleF(iconRect.Right + 4f, badgeRect.Y, Math.Max(20f, badgeRect.Width - 34f), badgeRect.Height), 11f, true, thFg, StringAlignment.Near);
                    }
                }
                if (firstBottomY > 0) {
                    using (var div = new Pen(VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 28 : 22, palette.Foreground), 1)) {
                        g.DrawLine(div, 16, firstBottomY, lw - 16, firstBottomY);
                    }
                }

                int selIdx = -1;
                for (int i = 0; i < items.Count; i++) {
                    if (items[i].Page == selected) { selIdx = i; break; }
                }

                // Sliding active background pill synced to indicatorY so switching pages flows cohesively
                if (selIdx >= 0) {
                    var selBounds = items[selIdx].Bounds;
                    float targetCy = selBounds.Y + selBounds.Height / 2f;
                    if (!indicatorSeeded) { indicatorY.Snap(targetCy); indicatorSeeded = true; }
                    else if (indicatorY.Settled && Math.Abs(indicatorY.Target - targetCy) > 0.5f) { indicatorY.Snap(targetCy); }
                    var activePill = new RectangleF(selBounds.X, indicatorY.Value - selBounds.Height / 2f, selBounds.Width, selBounds.Height);
                    ThemeSurfaceRenderer.DrawRailItem(g, activePill, palette);
                    if (Focused && ShowFocusCues) {
                        CompactRenderer.Outline(g, activePill, palette.Accent, 1f);
                    }
                }

                // Smoothly gliding hover pill for non-selected items
                float hpa = Math.Max(0f, Math.Min(1f, hoverPillAlpha.Value));
                if (hpa > 0.02f && hoverPillSeeded && items.Count > 0) {
                    var sample = items[0].Bounds;
                    var hovRect = new RectangleF(sample.X, hoverPillY.Value, sample.Width, sample.Height);
                    Color hovFill = VisualDesign.HighContrast
                        ? SystemColors.Highlight
                        : Color.FromArgb((int)Math.Round((dark ? 18 : 14) * hpa), palette.Foreground);
                    CompactRenderer.Fill(g, hovRect, hovFill, VisualDesign.HighContrast ? 4f : palette.RailItemRadius);
                }

                for (int i = 0; i < items.Count; i++) {
                    var item = items[i];
                    bool isSel = item.Page == selected;
                    bool isHov = i == hovered;
                    var rect = new RectangleF(item.Bounds.X, item.Bounds.Y, item.Bounds.Width, item.Bounds.Height);
                    Color fg = isSel
                        ? (VisualDesign.HighContrast ? palette.SelectedForeground : palette.Foreground)
                        : (isHov ? (VisualDesign.HighContrast ? SystemColors.HighlightText : palette.Foreground) : palette.Muted);
                    var railIcon = new RectangleF(rect.X + (compactMode ? (rect.Width - 20f) / 2f : 10f),
                        rect.Y + (rect.Height - 20f) / 2f, 20f, 20f);
                    VectorIconRegistry.Draw(g, item.Icon == "diag" ? "rail-diagnostics" : "rail-" + item.Icon,
                        railIcon, fg, isSel && !VisualDesign.HighContrast ? IconRenderMode.Duotone : IconRenderMode.Outline);
                    if (!compactMode)
                        CompactRenderer.DrawLabel(g, item.Label, new RectangleF(rect.X + 36f, rect.Y, rect.Width - 44f, rect.Height), 13f, isSel, fg, StringAlignment.Near);
                }

                // WinUI 3 elastic sliding selection bar with subtle velocity-coupled vertical stretch
                if (selIdx >= 0) {
                    var selBounds = items[selIdx].Bounds;
                    float cy = indicatorY.Value;
                    float stretch = SharedMotionDriver.MotionEnabled ? Math.Min(12f, Math.Abs(indicatorY.Velocity) * 0.011f) : 0f;
                    float barH = 16f + stretch;
                    float barW = !VisualDesign.HighContrast && palette.ThemeKey == ThemeTokens6.Leica ? 2.5f : 3f;
                    var bar = new RectangleF(selBounds.X, cy - barH / 2f, barW, barH);
                    float barRadius = !VisualDesign.HighContrast && palette.ThemeKey == ThemeTokens6.Nothing ? 0f : 1.5f;
                    CompactRenderer.Fill(g, bar, VisualDesign.HighContrast ? palette.SelectedForeground : palette.Accent, barRadius);
                }
                }
            } finally { g.Restore(st); }
        }

    }

    internal sealed class ControlCenterHeroRing : Control {
        ThemePalette palette;
        bool dark;
        int? percent;
        bool fresh;
        bool charging;
        int warningThreshold = 20;
        readonly float dpi;

        internal ControlCenterHeroRing(ThemePalette palette, bool dark, float dpi = 1f) {
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            Size = ControlCenterTokens.Sz(96, 96, this.dpi);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = palette.Card;
        }

        internal void UpdateValue(ThemePalette next, bool isDark, int? pct, bool isFresh, bool isCharging = false, int threshold = 20) {
            palette = next;
            dark = isDark;
            percent = pct;
            fresh = isFresh;
            charging = isCharging && isFresh;
            warningThreshold = Math.Max(5, Math.Min(50, threshold));
            BackColor = palette.Card;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color hostBg = ControlCenterTokens.OpaqueHostColor(this, palette.Card);
            DialogPaint.Background(this, e, hostBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Default;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.TextContrast = 2;
                float lw = Width / scale, lh = Height / scale;
                float pad = 7.5f;
                var ring = new RectangleF(pad, pad, Math.Max(20, lw - pad * 2), Math.Max(20, lh - pad * 2));
                using (var trackPen = new Pen(VisualDesign.HighContrast ? palette.Foreground : palette.Track, VisualDesign.HighContrast ? 2f : 6f)) {
                    g.DrawEllipse(trackPen, ring);
                }
                // Static low-battery threshold tick mark on the track (only when device has a battery reading).
                if (!VisualDesign.HighContrast && percent.HasValue && warningThreshold > 0 && warningThreshold < 100) {
                    double rad = (-90.0 + 360.0 * warningThreshold / 100.0) * Math.PI / 180.0;
                    float rcx = ring.X + ring.Width / 2f, rcy = ring.Y + ring.Height / 2f, radR = ring.Width / 2f;
                    float cos = (float)Math.Cos(rad), sin = (float)Math.Sin(rad);
                    Color tickCol = Color.FromArgb(dark ? 150 : 140, ThemePalette.LevelColor(10, dark));
                    using (var tickPen = new Pen(tickCol, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        g.DrawLine(tickPen, rcx + cos * (radR - 4.2f), rcy + sin * (radR - 4.2f), rcx + cos * (radR + 4.2f), rcy + sin * (radR + 4.2f));
                    }
                }
                Color accent = percent.HasValue && fresh
                    ? (charging ? ThemePalette.LevelColor(100, dark) : ThemePalette.LevelColor(percent, dark))
                    : palette.Muted;
                if (percent.HasValue) {
                    float sweep = 360f * Math.Max(0, Math.Min(100, percent.Value)) / 100f;
                    if (sweep > 0.5f) {
                        using (var arcPen = new Pen(accent, 7f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                            g.DrawArc(arcPen, ring, -90f, sweep);
                        }
                    }
                }
                string text = percent.HasValue ? percent.Value.ToString() : "—";
                float digitSize = percent.HasValue ? (charging ? (VisualDesign.LargeFont ? 22f : 20.5f) : (VisualDesign.LargeFont ? 25f : 23f)) : 18f;
                using (var font = new Font("Segoe UI", digitSize, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var pctFont = new Font("Segoe UI", Math.Max(10.5f, digitSize * 0.48f), FontStyle.Regular, GraphicsUnit.Pixel))
                using (var brush = new SolidBrush(percent.HasValue ? (fresh ? accent : palette.Muted) : palette.Muted))
                using (var mutedBrush = new SolidBrush(charging ? accent : palette.Muted))
                using (var fmt = StringFormat.GenericTypographic) {
                    var numSize = g.MeasureString(text, font, 200, fmt);
                    if (percent.HasValue) {
                        var unitSize = g.MeasureString("%", pctFont, 60, fmt);
                        float boltW = charging ? 11f : 0f;
                        float totalW = boltW + numSize.Width + 1.5f + unitSize.Width;
                        float x = (lw - totalW) / 2f;
                        float y = (lh - numSize.Height) / 2f;
                        if (charging) {
                            CompactRenderer.DrawSymbol(g, "bolt", new RectangleF(x - 1f, (lh - 12f) / 2f, 11f, 12f), accent);
                            x += boltW;
                        }
                        // Baseline-align "%" with main digits using exact FontFamily ascent metrics.
                        float numAscent = font.Size * font.FontFamily.GetCellAscent(font.Style) / font.FontFamily.GetEmHeight(font.Style);
                        float pctAscent = pctFont.Size * pctFont.FontFamily.GetCellAscent(pctFont.Style) / pctFont.FontFamily.GetEmHeight(pctFont.Style);
                        g.DrawString(text, font, brush, x, y, fmt);
                        g.DrawString("%", pctFont, mutedBrush, x + numSize.Width + 1.5f, y + (numAscent - pctAscent), fmt);
                    } else {
                        g.DrawString(text, font, brush, (lw - numSize.Width) / 2f, (lh - numSize.Height) / 2f, fmt);
                    }
                }
            } finally { g.Restore(st); }
        }
    }

    // Interactive GDI+ 24h / 7d battery trend sparkline chart with charging bands, threshold reference, gap breaks & hover tooltip.
    internal sealed class ControlCenterHistoryChart : Control {
        readonly ThemePalette palette;
        readonly bool dark;
        readonly float dpi;
        List<BatteryHistoryPoint> points;
        long windowMs;
        long nowMs;
        Color lineColor;
        int warningThreshold;
        int hoverIndex = -1;

        internal int PointCount { get { return points.Count; } }
        internal int WindowHours { get { return windowMs > 30L * 3600 * 1000 ? 168 : 24; } }

        internal ControlCenterHistoryChart(ThemePalette palette, bool dark, Color secondary, float dpi = 1f)
            : this(palette, dark, dpi, new List<BatteryHistoryPoint>(), 24L * 3600 * 1000, DateTime.UtcNow, palette.Accent, 20) {
        }

        internal static List<BatteryHistoryPoint> FilterValidPoints(IList<BatteryHistoryPoint> src) {
            var clean = new List<BatteryHistoryPoint>();
            if (src == null) return clean;
            bool gap = false;
            for (int i = 0; i < src.Count; i++) {
                var point = src[i];
                if (point == null) {
                    gap = true;
                    continue;
                }
                if (gap && clean.Count > 0) {
                    point = point.Clone();
                    point.IsSegmentStart = true;
                }
                clean.Add(point);
                gap = false;
            }
            return clean;
        }

        internal ControlCenterHistoryChart(ThemePalette palette, bool dark, float dpi, List<BatteryHistoryPoint> points, long windowMs, DateTime nowUtc, Color lineColor, int warningThreshold = 20) {
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.points = FilterValidPoints(points);
            this.windowMs = Math.Max(3600000L, windowMs);
            this.nowMs = BatteryHistoryStore.ToUnixMs(nowUtc);
            this.lineColor = lineColor;
            this.warningThreshold = Math.Max(5, Math.Min(50, warningThreshold));
            Height = ControlCenterTokens.Px(128, this.dpi);
            BackColor = palette.Card;
            Name = "DeviceBatteryHistoryChart";
            Cursor = Cursors.Cross;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        internal void SetData(List<BatteryHistoryPoint> nextPoints, int nextWindowHours, DateTime nextNowUtc, int? nextCurrentPercent, bool nextCharging, int nextWarningThreshold = 20) {
            points = FilterValidPoints(nextPoints);
            windowMs = (nextWindowHours > 24 ? 168L : 24L) * 3600L * 1000L;
            nowMs = BatteryHistoryStore.ToUnixMs(nextNowUtc);
            lineColor = nextCharging
                ? ThemePalette.LevelColor(100, dark)
                : (nextCurrentPercent.HasValue ? ThemePalette.LevelColor(nextCurrentPercent, dark) : palette.Accent);
            warningThreshold = Math.Max(5, Math.Min(50, nextWarningThreshold));
            hoverIndex = -1;
            Invalidate();
        }

        internal void SetHoverSampleIndexForTest(int index) {
            hoverIndex = (index >= 0 && index < points.Count) ? index : -1;
            Invalidate();
        }

        RectangleF PlotRect(float lw, float lh) {
            return new RectangleF(38f, 12f, Math.Max(40f, lw - 50f), Math.Max(36f, lh - 34f));
        }

        internal static List<List<int>> SplitSegmentIndices(IList<BatteryHistoryPoint> src, long gapBreakMs) {
            var segments = new List<List<int>>();
            if (src == null || src.Count == 0) return segments;
            List<int> curSeg = null;
            int prevIdx = -1;
            for (int i = 0; i < src.Count; i++) {
                var pt = src[i];
                if (pt == null) {
                    if (curSeg != null && curSeg.Count > 0) {
                        segments.Add(curSeg);
                        curSeg = null;
                    }
                    prevIdx = -1;
                    continue;
                }
                bool breakHere = curSeg == null || prevIdx < 0
                    || pt.IsSegmentStart
                    || (pt.TimestampMs - src[prevIdx].TimestampMs) > gapBreakMs;
                if (breakHere) {
                    if (curSeg != null && curSeg.Count > 0) segments.Add(curSeg);
                    curSeg = new List<int> { i };
                } else {
                    curSeg.Add(i);
                }
                prevIdx = i;
            }
            if (curSeg != null && curSeg.Count > 0) segments.Add(curSeg);
            return segments;
        }

        internal static List<int[]> ComputeChargingRuns(IList<BatteryHistoryPoint> src, long gapBreakMs) {
            var runs = new List<int[]>();
            if (src == null || src.Count == 0) return runs;
            int runStart = -1;
            int prevIdx = -1;
            for (int i = 0; i < src.Count; i++) {
                var pt = src[i];
                if (pt == null) {
                    if (runStart >= 0 && prevIdx >= runStart) {
                        runs.Add(new[] { runStart, prevIdx });
                        runStart = -1;
                    }
                    prevIdx = -1;
                    continue;
                }
                bool hasBreak = prevIdx >= 0 && (pt.IsSegmentStart || (pt.TimestampMs - src[prevIdx].TimestampMs) > gapBreakMs);
                if (hasBreak && runStart >= 0) {
                    runs.Add(new[] { runStart, prevIdx });
                    runStart = -1;
                }
                if (pt.Charging) {
                    if (runStart < 0) runStart = i;
                } else if (runStart >= 0) {
                    runs.Add(new[] { runStart, prevIdx });
                    runStart = -1;
                }
                prevIdx = i;
            }
            if (runStart >= 0 && prevIdx >= runStart) {
                runs.Add(new[] { runStart, prevIdx });
            }
            return runs;
        }

        PointF[] ComputePlotPoints(RectangleF plot) {
            int n = points.Count;
            if (n == 0) return new PointF[0];
            long startMs = nowMs - windowMs;
            if (n >= 2 && points[0].TimestampMs > startMs) {
                long span = Math.Max(60000L, points[n - 1].TimestampMs - points[0].TimestampMs);
                if (span < windowMs / 3) startMs = points[0].TimestampMs;
            }
            long endMs = Math.Max(nowMs, points[n - 1].TimestampMs);
            long denom = Math.Max(60000L, endMs - startMs);
            var coords = new PointF[n];
            for (int i = 0; i < n; i++) {
                float fx = Math.Max(0f, Math.Min(1f, (float)((points[i].TimestampMs - startMs) / (double)denom)));
                float fy = 1f - Math.Max(0, Math.Min(100, points[i].Percent)) / 100f;
                coords[i] = new PointF(plot.Left + fx * plot.Width, plot.Top + fy * plot.Height);
            }
            return coords;
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            if (points.Count >= 2) {
                float scale = ControlCenterTokens.ScaleFor(this, dpi);
                float lx = e.X / scale;
                var plot = PlotRect(Width / scale, Height / scale);
                var coords = ComputePlotPoints(plot);
                int best = -1;
                float bestDist = 26f;
                for (int i = 0; i < coords.Length; i++) {
                    float d = Math.Abs(coords[i].X - lx);
                    if (d < bestDist) { bestDist = d; best = i; }
                }
                if (best != hoverIndex) { hoverIndex = best; Invalidate(); }
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) {
            if (hoverIndex != -1) { hoverIndex = -1; Invalidate(); }
            base.OnMouseLeave(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color hostBg = ControlCenterTokens.OpaqueHostColor(this, palette.Card);
            DialogPaint.Background(this, e, hostBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                using (CompactRenderer.BeginControlTextSurface(g)) {
                float lw = Width / scale, lh = Height / scale;
                if (lw < 48f || lh < 40f) return;
                var plot = PlotRect(lw, lh);
                if (plot.Width < 8f || plot.Height < 8f) return;
                Color muted = ControlCenterTokens.SecondaryText(palette, dark);

                // Subtle rounded plot background + horizontal reference gridlines (100 / 50 / 0%)
                Color plotBg = VisualDesign.HighContrast ? SystemColors.Window : Color.FromArgb(dark ? 16 : 10, palette.Foreground);
                CompactRenderer.Fill(g, new RectangleF(plot.Left - 2f, plot.Top - 4f, plot.Width + 4f, plot.Height + 8f), plotBg, 7f);

                using (var gridPen = new Pen(VisualDesign.HighContrast ? palette.Border : Color.FromArgb(dark ? 34 : 30, palette.Foreground), 1f)) {
                    gridPen.DashStyle = DashStyle.Dot;
                    int[] marks = { 100, 50, 0 };
                    for (int i = 0; i < marks.Length; i++) {
                        float gy = plot.Top + (1f - marks[i] / 100f) * plot.Height;
                        g.DrawLine(gridPen, plot.Left, gy, plot.Right, gy);
                        CompactRenderer.DrawLabel(g, marks[i] + "%", new RectangleF(0, gy - 7f, plot.Left - 5f, 14f), 9.5f, false, muted, StringAlignment.Far);
                    }
                }

                if (points.Count < 2) {
                    CompactRenderer.DrawLabel(g, "正在记录电量曲线，使用一段时间后自动展示趋势与续航估算", new RectangleF(plot.Left + 6f, plot.Top, plot.Width - 12f, plot.Height), 11.5f, false, muted, StringAlignment.Center);
                    return;
                }

                var coords = ComputePlotPoints(plot);
                Color stroke = VisualDesign.HighContrast ? palette.Foreground : lineColor;
                Color chargeCol = ThemePalette.LevelColor(100, dark);
                long gapBreakMs = windowMs > 30L * 3600 * 1000 ? 8L * 3600 * 1000 : 4L * 3600 * 1000;

                // 1. Translucent emerald vertical bands for charging intervals
                if (!VisualDesign.HighContrast) {
                    var chargingRuns = ComputeChargingRuns(points, gapBreakMs);
                    using (var bandBrush = new SolidBrush(Color.FromArgb(dark ? 24 : 18, chargeCol))) {
                        for (int r = 0; r < chargingRuns.Count; r++) {
                            int runStart = chargingRuns[r][0];
                            int runEnd = chargingRuns[r][1];
                            float bx = Math.Max(plot.Left, coords[runStart].X - 2f);
                            float bw = Math.Max(4f, coords[runEnd].X - coords[runStart].X + 4f);
                            g.FillRectangle(bandBrush, bx, plot.Top, Math.Min(bw, plot.Right - bx), plot.Height);
                        }
                    }
                }

                // 2. Low-battery warning threshold horizontal reference line + tag
                if (warningThreshold > 0 && warningThreshold < 100) {
                    float ty = plot.Top + (1f - warningThreshold / 100f) * plot.Height;
                    Color warnCol = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(dark ? 145 : 155, ThemePalette.LevelColor(10, dark));
                    using (var warnPen = new Pen(warnCol, 1f) { DashStyle = DashStyle.Dash }) {
                        g.DrawLine(warnPen, plot.Left, ty, plot.Right, ty);
                    }
                    CompactRenderer.DrawLabel(g, warningThreshold + "%", new RectangleF(plot.Right - 30f, ty - 13f, 28f, 12f), 8.5f, true, warnCol, StringAlignment.Far);
                }

                // 3. Contract C: split polyline strictly at IsSegmentStart (START) flags or offline gaps.
                // Visually hint continuity across offline gaps with a subtle 1px dashed gray line without altering segment splits or drain stats.
                var segIndices = SplitSegmentIndices(points, gapBreakMs);

                if (segIndices.Count > 1) {
                    Color gapBridgeCol = VisualDesign.HighContrast
                        ? palette.Border
                        : Color.FromArgb(dark ? 82 : 70, muted);
                    using (var gapPen = new Pen(gapBridgeCol, 1f) { DashStyle = DashStyle.Dash }) {
                        for (int s = 0; s + 1 < segIndices.Count; s++) {
                            var prevSeg = segIndices[s];
                            var nextSeg = segIndices[s + 1];
                            if (prevSeg.Count == 0 || nextSeg.Count == 0) continue;
                            var pEnd = coords[prevSeg[prevSeg.Count - 1]];
                            var pStart = coords[nextSeg[0]];
                            g.DrawLine(gapPen, pEnd, pStart);
                        }
                    }
                }

                using (var linePen = new Pen(stroke, 2f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                using (var startRingPen = new Pen(stroke, 1.5f))
                using (var cardFill = new SolidBrush(palette.Card)) {
                    for (int s = 0; s < segIndices.Count; s++) {
                        var idxs = segIndices[s];
                        if (idxs.Count >= 2) {
                            var arr = new PointF[idxs.Count];
                            for (int k = 0; k < idxs.Count; k++) arr[k] = coords[idxs[k]];
                            if (!VisualDesign.HighContrast) {
                                using (var area = new GraphicsPath()) {
                                    area.AddLines(arr);
                                    area.AddLine(arr[arr.Length - 1].X, plot.Bottom, arr[0].X, plot.Bottom);
                                    area.CloseFigure();
                                    using (var grad = new LinearGradientBrush(new RectangleF(plot.Left, plot.Top, plot.Width, Math.Max(4f, plot.Height + 2f)),
                                        Color.FromArgb(dark ? 66 : 48, stroke), Color.FromArgb(0, stroke), LinearGradientMode.Vertical)) {
                                        g.FillPath(grad, area);
                                    }
                                }
                            }
                            g.DrawLines(linePen, arr);
                            if (s > 0 && points[idxs[0]].IsSegmentStart) {
                                var sp = arr[0];
                                g.FillEllipse(cardFill, sp.X - 2.6f, sp.Y - 2.6f, 5.2f, 5.2f);
                                g.DrawEllipse(startRingPen, sp.X - 2.6f, sp.Y - 2.6f, 5.2f, 5.2f);
                            }
                        } else if (idxs.Count == 1) {
                            var sp = coords[idxs[0]];
                            using (var dot = new SolidBrush(stroke)) g.FillEllipse(dot, sp.X - 2.5f, sp.Y - 2.5f, 5f, 5f);
                        }
                    }
                }

                // Highlight charging points with small emerald dots
                using (var cb = new SolidBrush(chargeCol)) {
                    int step = Math.Max(1, coords.Length / 28);
                    for (int i = 0; i < coords.Length; i += step) {
                        if (points[i].Charging) g.FillEllipse(cb, coords[i].X - 2.3f, coords[i].Y - 2.3f, 4.6f, 4.6f);
                    }
                }

                // X-axis edge time labels
                DateTime firstLocal = BatteryHistoryStore.FromUnixMs(points[0].TimestampMs).ToLocalTime();
                DateTime lastLocal = BatteryHistoryStore.FromUnixMs(points[points.Count - 1].TimestampMs).ToLocalTime();
                string fmt = windowMs > 30L * 3600 * 1000 ? "MM/dd HH:mm" : "HH:mm";
                CompactRenderer.DrawLabel(g, firstLocal.ToString(fmt), new RectangleF(plot.Left, plot.Bottom + 5f, 90f, 14f), 9.5f, false, muted, StringAlignment.Near);
                CompactRenderer.DrawLabel(g, lastLocal.ToString(fmt), new RectangleF(plot.Right - 90f, plot.Bottom + 5f, 90f, 14f), 9.5f, false, muted, StringAlignment.Far);

                // High-contrast crosshair (vertical + horizontal) + Y-axis value readout pill + tooltip pill
                if (hoverIndex >= 0 && hoverIndex < coords.Length) {
                    var hp = coords[hoverIndex];
                    var hpt = points[hoverIndex];
                    Color crossCol = VisualDesign.HighContrast
                        ? palette.Foreground
                        : Color.FromArgb(dark ? 155 : 130, palette.Foreground);
                    using (var crossPen = new Pen(crossCol, 1f) { DashStyle = DashStyle.Dash }) {
                        g.DrawLine(crossPen, hp.X, plot.Top, hp.X, plot.Bottom);
                        g.DrawLine(crossPen, plot.Left, hp.Y, plot.Right, hp.Y);
                    }
                    Color dotCol = hpt.Charging ? chargeCol : stroke;
                    if (!VisualDesign.HighContrast) {
                        using (var halo = new SolidBrush(Color.FromArgb(dark ? 74 : 52, dotCol))) {
                            g.FillEllipse(halo, hp.X - 7.5f, hp.Y - 7.5f, 15f, 15f);
                        }
                    }
                    using (var outer = new SolidBrush(palette.Card))
                    using (var inner = new SolidBrush(dotCol)) {
                        g.FillEllipse(outer, hp.X - 4.8f, hp.Y - 4.8f, 9.6f, 9.6f);
                        g.FillEllipse(inner, hp.X - 3.2f, hp.Y - 3.2f, 6.4f, 6.4f);
                    }
                    // High-contrast Y-axis snapped percent badge
                    var yTagRect = new RectangleF(1f, Math.Max(plot.Top - 3f, Math.Min(plot.Bottom - 13f, hp.Y - 7.5f)), Math.Max(26f, plot.Left - 4f), 15f);
                    Color yTagBg = VisualDesign.HighContrast ? SystemColors.Highlight : (dark ? palette.Foreground : Color.FromArgb(24, 30, 40));
                    Color yTagFg = VisualDesign.HighContrast ? SystemColors.HighlightText : (dark ? Color.FromArgb(20, 24, 30) : Color.White);
                    CompactRenderer.Fill(g, yTagRect, yTagBg, 4f);
                    CompactRenderer.DrawTabularLabel(g, hpt.Percent + "%", yTagRect, 9.5f, true, yTagFg, StringAlignment.Center, StringTrimming.None);

                    string tip = BatteryHistoryStore.FromUnixMs(hpt.TimestampMs).ToLocalTime().ToString(fmt) + " · " + hpt.Percent + "%" + (hpt.Charging ? " 充电中" : "");
                    float tipW = Math.Min(plot.Width, Math.Max(86f, tip.Length * 7.2f + 16f));
                    float tipH = 21f;
                    float tipX = Math.Max(plot.Left, Math.Min(plot.Right - tipW, hp.X - tipW / 2f));
                    float tipY = hp.Y > plot.Top + 28f ? hp.Y - tipH - 8f : hp.Y + 9f;
                    var tipRect = new RectangleF(tipX, tipY, tipW, tipH);
                    Color tipBg = VisualDesign.HighContrast ? SystemColors.Highlight : (dark ? Color.FromArgb(240, 26, 30, 38) : Color.FromArgb(246, 255, 255, 255));
                    Color tipBorder = VisualDesign.HighContrast ? SystemColors.HighlightText : Color.FromArgb(dark ? 165 : 140, dotCol);
                    CompactRenderer.Fill(g, tipRect, tipBg, 6.5f);
                    using (var tp = VisualDesign.RoundRect(tipRect.X, tipRect.Y, tipRect.Width, tipRect.Height, 6.5f))
                    using (var border = new Pen(tipBorder, 1.1f)) g.DrawPath(border, tp);
                    CompactRenderer.DrawLabel(g, tip, tipRect, 11f, true, VisualDesign.HighContrast ? SystemColors.HighlightText : palette.Foreground, StringAlignment.Center);
                }
                }
            } finally { g.Restore(st); }
        }
    }

    // Multi-device overview grid card (MyFinder 5-theme native, Hero Ring + DPI chip + 24h mini sparkline + quick menu).
    internal sealed class ControlCenterOverviewCard : Control {
        readonly ControlCenterDeviceItem item;
        ThemePalette palette;
        bool dark;
        readonly float dpi;
        readonly int warningThreshold;
        readonly string etaText;
        readonly string muteLabel;
        readonly List<BatteryHistoryPoint> sparkPoints;
        readonly long nowMs;
        readonly Action<ControlCenterDeviceItem> onOpenDetail;
        readonly Action<ControlCenterDeviceItem, Control, Point> onContextMenu;
        readonly Action<ControlCenterDeviceItem> onToggleHidden;
        readonly Action<ControlCenterDeviceItem, string> onDropCardImage;
        readonly bool isSelected;
        readonly bool suppressInteractiveChrome;
        readonly bool animateHideExit;
        readonly Action<bool> onHideAnimStateChanged;
        readonly SpringChannel hoverT = new SpringChannel(0f, SpringParams.Gentle);
        readonly SpringChannel pressT = new SpringChannel(0f, SpringParams.Snappy);
        readonly SpringChannel eyeHoverT = new SpringChannel(0f, SpringParams.Snappy);
        readonly SpringChannel menuHoverT = new SpringChannel(0f, SpringParams.Snappy);
        const float HideExitDuration = 0.21f;
        object motionHandle;
        bool hovered, hoveredMenu, hoveredEye, hoveredAudioPri, hoveredAudioSec, eyeTipShown, dragOverImage;
        bool hideAnimating;
        bool dragSource;
        bool dragTriggered;
        Point dragStartClient;
        float hideAnimElapsed;
        float ambientPhase;
        object ambientMotionHandle;
        Bitmap previewCardBitmap;
        bool previewCardHasTransparency;
        string previewCardFitOverride;
        Bitmap hideExitCacheBmp;
        bool pulseActive;
        DateTime pulseUntilUtc;
        string pulseKind = "mouse";
        float pulseAlpha;
        ToolTip eyeTip;
        MouseButtons pressedButton;

        internal event EventHandler<MouseEventArgs> DragSortStarted;
        internal event Action<ControlCenterDeviceItem> AudioPrimaryClicked;
        internal event Action<ControlCenterDeviceItem> AudioSecondaryClicked;

        internal bool HasActiveInputPulse {
            get { return pulseActive && DateTime.UtcNow < pulseUntilUtc; }
        }

        internal string ActiveInputPulseKind {
            get { return HasActiveInputPulse ? pulseKind : null; }
        }

        bool ShouldAnimatePulse() {
            return SharedMotionDriver.MotionEnabled && !PopupPages.Reduced && !VisualDesign.HighContrast && IsHandleCreated && Visible;
        }

        internal void SetInputPulse(DateTime untilUtc, string kind = "mouse") {
            if (IsDisposed || Disposing) return;
            if (untilUtc <= DateTime.UtcNow) {
                ClearInputPulse();
                return;
            }
            pulseKind = InputPulseVisuals.NormalizeKind(kind);
            pulseUntilUtc = untilUtc;
            pulseActive = true;
            TriggerAmbientSweep(AmbientSweepDurationSeconds);
            if (!ShouldAnimatePulse()) {
                pulseAlpha = 1f;
                Invalidate();
                return;
            }
            EnsureMotion();
            Invalidate();
        }

        internal bool ExpireInputPulse(DateTime nowUtc) {
            if (!pulseActive) return false;
            if (nowUtc < pulseUntilUtc) return true;
            ClearInputPulse();
            return false;
        }

        internal void ClearInputPulse() {
            if (!pulseActive && pulseAlpha <= 0.001f) return;
            pulseActive = false;
            if (!ShouldAnimatePulse()) {
                pulseAlpha = 0f;
                Invalidate();
                return;
            }
            EnsureMotion();
            Invalidate();
        }

        float EffectivePulseAlpha() {
            if (pulseActive && DateTime.UtcNow >= pulseUntilUtc) {
                pulseActive = false;
                if (!ShouldAnimatePulse()) pulseAlpha = 0f;
                else EnsureMotion();
            }
            if (VisualDesign.HighContrast) return pulseActive ? 1f : 0f;
            return Math.Max(0f, Math.Min(1f, pulseAlpha));
        }

        void DisposeHideExitCache() {
            if (hideExitCacheBmp != null) {
                hideExitCacheBmp.Dispose();
                hideExitCacheBmp = null;
            }
        }

        internal bool IsDragSource {
            get { return dragSource; }
            set { if (dragSource != value) { dragSource = value; Invalidate(); } }
        }
        internal bool IsHideAnimating { get { return hideAnimating; } }
        internal float HideAnimProgress { get { return hideAnimating ? Math.Max(0f, Math.Min(1f, hideAnimElapsed / HideExitDuration)) : 0f; } }

        internal ControlCenterOverviewCard(
            ControlCenterDeviceItem item,
            ThemePalette palette,
            bool dark,
            float dpi,
            int warningThreshold,
            string etaText,
            string muteLabel,
            List<BatteryHistoryPoint> sparkPoints,
            DateTime nowUtc,
            Action<ControlCenterDeviceItem> onOpenDetail,
            Action<ControlCenterDeviceItem, Control, Point> onContextMenu,
            bool isSelected = false,
            Action<ControlCenterDeviceItem> onToggleHidden = null,
            Action<ControlCenterDeviceItem, string> onDropCardImage = null,
            Bitmap previewCardBitmap = null,
            bool previewCardHasTransparency = false,
            string previewCardFitOverride = null,
            bool suppressInteractiveChrome = false,
            bool animateHideExit = false,
            Action<bool> onHideAnimStateChanged = null) {
            this.item = item;
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.warningThreshold = Math.Max(5, Math.Min(50, warningThreshold));
            this.etaText = etaText;
            this.muteLabel = muteLabel;
            this.sparkPoints = ControlCenterHistoryChart.FilterValidPoints(sparkPoints);
            this.nowMs = BatteryHistoryStore.ToUnixMs(nowUtc);
            this.onOpenDetail = onOpenDetail;
            this.onContextMenu = onContextMenu;
            this.onToggleHidden = onToggleHidden;
            this.onDropCardImage = onDropCardImage;
            this.isSelected = isSelected;
            this.previewCardBitmap = previewCardBitmap;
            this.previewCardHasTransparency = previewCardHasTransparency;
            this.previewCardFitOverride = previewCardFitOverride;
            this.suppressInteractiveChrome = suppressInteractiveChrome;
            this.animateHideExit = animateHideExit;
            this.onHideAnimStateChanged = onHideAnimStateChanged;
            this.eyeTip = suppressInteractiveChrome ? null : new ToolTip { InitialDelay = 250, ReshowDelay = 120, AutoPopDelay = 3000 };
            Name = "OverviewCard-" + (item != null ? item.Key : "");
            TabStop = !suppressInteractiveChrome;
            AccessibleRole = AccessibleRole.PushButton;
            AccessibleName = item != null ? (item.Name ?? item.Key ?? "") : "";
            Size = ControlCenterTokens.Sz(216, 222, this.dpi);
            Margin = ControlCenterTokens.Pad(0, 0, 12, 12, this.dpi);
            Cursor = suppressInteractiveChrome ? Cursors.Default : NativeCursors.Hand;
            AllowDrop = onDropCardImage != null && !suppressInteractiveChrome;
            BackColor = palette.WindowBackground;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        internal void RefreshShowcaseAmbient(string ambientStyle) {
            if (item != null && item.Card != null && item.Card.Showcase != null) {
                item.Card.Showcase.AmbientStyle = ShowcaseDeviceEntry.NormalizeAmbientStyle(ambientStyle);
            }
            TriggerAmbientSweep(AmbientSweepDurationSeconds);
            Invalidate();
        }

        internal void SetPreviewCardImage(Bitmap bmp, bool hasTransparency, string fitOverride) {
            previewCardBitmap = bmp;
            previewCardHasTransparency = hasTransparency;
            previewCardFitOverride = fitOverride;
            Invalidate();
        }

        internal void SetPreviewTheme(ThemePalette nextPalette, bool nextDark) {
            if (nextPalette == null) return;
            palette = nextPalette;
            dark = nextDark;
            BackColor = palette.WindowBackground;
            Invalidate();
        }

        internal static string ExtractSupportedDroppedImagePath(IDataObject data) {
            if (data == null || !data.GetDataPresent(DataFormats.FileDrop)) return null;
            var files = data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length != 1) return null;
            string norm = CustomDeviceCardImageStore.NormalizeCardImagePath(files[0], true);
            if (norm == null) return null;
            try {
                return File.Exists(norm) ? norm : null;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "drop_stat_err:" + ex.GetType().Name);
                return null;
            }
        }

        protected override void OnDragEnter(DragEventArgs drgevent) {
            if (AllowDrop && item != null && ExtractSupportedDroppedImagePath(drgevent != null ? drgevent.Data : null) != null) {
                drgevent.Effect = DragDropEffects.Copy;
                if (!dragOverImage) { dragOverImage = true; Invalidate(); }
            } else if (drgevent != null) {
                drgevent.Effect = DragDropEffects.None;
            }
            base.OnDragEnter(drgevent);
        }

        protected override void OnDragLeave(EventArgs e) {
            if (dragOverImage) { dragOverImage = false; Invalidate(); }
            base.OnDragLeave(e);
        }

        protected override void OnDragDrop(DragEventArgs drgevent) {
            bool wasDrag = dragOverImage;
            dragOverImage = false;
            if (wasDrag) Invalidate();
            string path = AllowDrop && item != null ? ExtractSupportedDroppedImagePath(drgevent != null ? drgevent.Data : null) : null;
            if (path != null && onDropCardImage != null) {
                onDropCardImage(item, path);
            }
            base.OnDragDrop(drgevent);
        }

        internal RectangleF EyeButtonRect() {
            return new RectangleF(8f, 11f, 30f, 30f);
        }

        RectangleF MenuButtonRect(float lw) {
            return new RectangleF(lw - 38f, 11f, 30f, 30f);
        }

        bool ShowcaseHasAudioControls() {
            return item != null && !String.IsNullOrWhiteSpace(item.AudioRole)
                && (!String.IsNullOrWhiteSpace(item.AudioOutputEndpointId) || !String.IsNullOrWhiteSpace(item.AudioInputEndpointId));
        }

        bool ShowcaseHasMicButton() {
            if (!ShowcaseHasAudioControls()) return false;
            string role = ShowcaseDeviceEntry.NormalizeAudioRole(item.AudioRole);
            return role == "input" || (role == "combo" && !String.IsNullOrWhiteSpace(item.AudioInputEndpointId));
        }

        RectangleF ShowcasePrimaryButtonRect(float lw, float lh) {
            if (!ShowcaseHasAudioControls()) return RectangleF.Empty;
            float y = lh - 40f;
            float w = ShowcaseHasMicButton() ? Math.Max(40f, lw - 62f) : Math.Max(40f, lw - 24f);
            return new RectangleF(12f, y, w, 28f);
        }

        RectangleF ShowcaseMicButtonRect(float lw, float lh) {
            if (!ShowcaseHasMicButton()) return RectangleF.Empty;
            return new RectangleF(lw - 44f, lh - 40f, 32f, 28f);
        }

        bool CanPlayInteractiveExitAnimation() {
            if (!animateHideExit || suppressInteractiveChrome || item == null || item.Hidden) return false;
            if (!SharedMotionDriver.MotionEnabled || !IsHandleCreated || !Visible) return false;
            var hostForm = FindForm();
            return hostForm == null || hostForm.Opacity > 0.01;
        }

        void StartHideExitAnimation(bool invokeOnTimer) {
            if (hideAnimating || item == null || onToggleHidden == null) return;
            DisposeHideExitCache();
            hideAnimating = true;
            hideAnimElapsed = 0f;
            hovered = false;
            hoveredEye = false;
            hoveredMenu = false;
            UpdateEyeTooltip(false);
            int bw = Math.Max(1, Width), bh = Math.Max(1, Height);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            hideExitCacheBmp = new Bitmap(bw, bh, PixelFormat.Format32bppArgb);
            using (var bg = Graphics.FromImage(hideExitCacheBmp)) {
                bg.Clear(Color.Transparent);
                PaintCardSurface(bg, scale, true, true);
            }
            if (onHideAnimStateChanged != null) onHideAnimStateChanged(true);
            if (invokeOnTimer) EnsureMotion();
            Invalidate();
        }

        void FinishHideExitAnimation(bool synchronousCallback) {
            bool wasAnimating = hideAnimating;
            hideAnimating = false;
            hideAnimElapsed = HideExitDuration;
            DisposeHideExitCache();
            if (wasAnimating && onHideAnimStateChanged != null) onHideAnimStateChanged(false);
            var target = item;
            var cb = onToggleHidden;
            if (target == null || cb == null || IsDisposed) return;
            if (synchronousCallback || !IsHandleCreated) {
                cb(target);
            } else {
                try {
                    BeginInvoke((MethodInvoker)delegate {
                        if (!IsDisposed) cb(target);
                    });
                } catch (InvalidOperationException ex) {
                    SafeDiagnostic.Transition("control_center", "hide_anim_invoke:" + ex.GetType().Name);
                }
            }
        }

        internal bool StepHideExitForTest(float dt) {
            if (item == null || onToggleHidden == null) return false;
            if (!hideAnimating) StartHideExitAnimation(false);
            hideAnimElapsed += Math.Max(0.001f, Math.Min(0.08f, dt));
            if (hideAnimElapsed >= HideExitDuration) {
                FinishHideExitAnimation(true);
                return false;
            }
            Invalidate();
            return true;
        }

        void UpdateEyeTooltip(bool active) {
            if (eyeTip == null || IsDisposed) return;
            if (active && item != null && item.CanHide && IsHandleCreated && Visible && !hideAnimating) {
                if (!eyeTipShown) {
                    eyeTipShown = true;
                    eyeTip.SetToolTip(this, item.Hidden ? "恢复在主面板显示" : "在主面板隐藏此设备");
                }
            } else if (eyeTipShown) {
                eyeTipShown = false;
                eyeTip.Hide(this);
                eyeTip.SetToolTip(this, null);
            }
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool active = hoverT.Step(dt) | pressT.Step(dt) | eyeHoverT.Step(dt) | menuHoverT.Step(dt);
                if (pulseActive && DateTime.UtcNow >= pulseUntilUtc) pulseActive = false;
                float pulseTarget = pulseActive ? 1f : 0f;
                if (Math.Abs(pulseAlpha - pulseTarget) > 0.004f) {
                    float clampedDt = Math.Min(0.05f, Math.Max(0.001f, dt));
                    if (pulseTarget > pulseAlpha) pulseAlpha = Math.Min(1f, pulseAlpha + clampedDt / InputPulseVisuals.FadeInSeconds);
                    else pulseAlpha = Math.Max(0f, pulseAlpha - clampedDt / InputPulseVisuals.FadeOutSeconds);
                    if (Math.Abs(pulseAlpha - pulseTarget) > 0.004f) active = true;
                    else pulseAlpha = pulseTarget;
                } else {
                    pulseAlpha = pulseTarget;
                }
                if (hideAnimating) {
                    hideAnimElapsed += Math.Min(0.05f, Math.Max(0.001f, dt));
                    if (hideAnimElapsed >= HideExitDuration) {
                        motionHandle = null;
                        Invalidate();
                        FinishHideExitAnimation(false);
                        return false;
                    }
                    active = true;
                }
                Invalidate();
                if (!active) motionHandle = null;
                return active;
            });
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            if (suppressInteractiveChrome || hideAnimating) { base.OnMouseMove(e); return; }
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            float lw = Width / scale, lh = Height / scale;
            var pt = new PointF(e.X / scale, e.Y / scale);
            if (pressedButton == MouseButtons.Left && !dragTriggered && DragSortStarted != null) {
                int dx = e.X - dragStartClient.X;
                int dy = e.Y - dragStartClient.Y;
                float threshold = 8f * scale;
                if (dx * dx + dy * dy >= threshold * threshold) {
                    bool startedInButtons = (onToggleHidden != null && item != null && item.CanHide && EyeButtonRect().Contains(new PointF(dragStartClient.X / scale, dragStartClient.Y / scale)))
                        || MenuButtonRect(lw).Contains(new PointF(dragStartClient.X / scale, dragStartClient.Y / scale))
                        || ShowcasePrimaryButtonRect(lw, lh).Contains(new PointF(dragStartClient.X / scale, dragStartClient.Y / scale))
                        || ShowcaseMicButtonRect(lw, lh).Contains(new PointF(dragStartClient.X / scale, dragStartClient.Y / scale));
                    if (!startedInButtons) {
                        dragTriggered = true;
                        pressedButton = MouseButtons.None;
                        pressT.Snap(0f);
                        DragSortStarted(this, e);
                        base.OnMouseMove(e);
                        return;
                    }
                }
            }
            bool nextEye = onToggleHidden != null && item != null && item.CanHide && EyeButtonRect().Contains(pt);
            bool nextMenu = !nextEye && MenuButtonRect(lw).Contains(pt);
            bool nextAudioPri = !nextEye && !nextMenu && ShowcasePrimaryButtonRect(lw, lh).Contains(pt);
            bool nextAudioSec = !nextEye && !nextMenu && !nextAudioPri && ShowcaseMicButtonRect(lw, lh).Contains(pt);
            if (!hovered || nextMenu != hoveredMenu || nextEye != hoveredEye || nextAudioPri != hoveredAudioPri || nextAudioSec != hoveredAudioSec) {
                bool enteringHover = !hovered;
                hovered = true;
                hoveredEye = nextEye;
                hoveredMenu = nextMenu;
                hoveredAudioPri = nextAudioPri;
                hoveredAudioSec = nextAudioSec;
                if (enteringHover) TriggerAmbientSweep(AmbientSweepDurationSeconds);
                if (!suppressInteractiveChrome && ShowcaseHasAudioControls()) {
                    string roleNow = ShowcaseDeviceEntry.NormalizeAudioRole(item.AudioRole);
                    bool priReady = (roleNow == "output" || roleNow == "combo") ? item.AudioOutputAvailable : item.AudioInputAvailable;
                    bool secReady = item.AudioInputAvailable && item.AudioMicMuted.HasValue;
                    Cursor = ((nextAudioPri && !priReady) || (nextAudioSec && !secReady)) ? Cursors.Default : NativeCursors.Hand;
                }
                UpdateEyeTooltip(hoveredEye);
                bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
                hoverT.SetTarget(1f, anim);
                eyeHoverT.SetTarget(nextEye ? 1f : 0f, anim);
                menuHoverT.SetTarget(nextMenu ? 1f : 0f, anim);
                if (!hoverT.Settled || !eyeHoverT.Settled || !menuHoverT.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) {
            pressedButton = MouseButtons.None;
            dragTriggered = false;
            if (hovered || hoveredMenu || hoveredEye || hoveredAudioPri || hoveredAudioSec) {
                hovered = false; hoveredMenu = false; hoveredEye = false; hoveredAudioPri = false; hoveredAudioSec = false;
                UpdateEyeTooltip(false);
                bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
                hoverT.SetTarget(0f, anim);
                pressT.SetTarget(0f, anim);
                eyeHoverT.SetTarget(0f, anim);
                menuHoverT.SetTarget(0f, anim);
                if (!hoverT.Settled || !pressT.Settled || !eyeHoverT.Settled || !menuHoverT.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseLeave(e);
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { pressedButton = MouseButtons.None; dragTriggered = false; pressT.Snap(0f); Invalidate(); base.OnLostFocus(e); }

        protected override bool IsInputKey(Keys keyData) {
            return keyData == Keys.Enter || keyData == Keys.Space || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (!hideAnimating && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) && item != null && onOpenDetail != null) {
                e.Handled = true;
                onOpenDetail(item);
            }
            base.OnKeyDown(e);
        }

        bool HostFormMinimized() {
            var f = FindForm();
            return f != null && f.WindowState == FormWindowState.Minimized;
        }
        const float AmbientSweepDurationSeconds = 1.2f;
        const float AmbientSweepPeriodSeconds = 2.4f;
        float ambientRemainingSeconds;
        bool ambientInitialSweepDone;
        string cachedAmbientStyle = "none";

        internal bool IsAmbientMotionSubscribedForTest { get { return ambientMotionHandle != null; } }
        internal float AmbientPhaseForTest { get { return ambientPhase; } }

        internal void TriggerAmbientSweepForTest(float durationSeconds = AmbientSweepDurationSeconds) {
            TriggerAmbientSweep(durationSeconds);
        }

        internal bool StepAmbientSweepForTest(float dt) {
            return StepAmbientSweep(dt);
        }

        bool CanRunAmbientMotion() {
            if (IsDisposed || Disposing || !Visible || !IsHandleCreated || suppressInteractiveChrome || hideAnimating || dragSource || !SharedMotionDriver.MotionEnabled || HostFormMinimized()) {
                cachedAmbientStyle = "none";
                return false;
            }
            if (item == null || !item.IsShowcase || item.Card == null || item.Card.Showcase == null) {
                cachedAmbientStyle = "none";
                return false;
            }
            var badge = SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current);
            cachedAmbientStyle = SupporterTrialManager.EffectiveAmbientStyleForUser(item.Card.Showcase, badge);
            return cachedAmbientStyle != "none";
        }

        void TriggerAmbientSweep(float durationSeconds) {
            if (durationSeconds <= 0f || !CanRunAmbientMotion()) {
                StopAmbientMotion();
                return;
            }
            if (durationSeconds > ambientRemainingSeconds) ambientRemainingSeconds = durationSeconds;
            SyncAmbientMotion();
        }

        void StopAmbientMotion() {
            ambientRemainingSeconds = 0f;
            var handle = ambientMotionHandle;
            ambientMotionHandle = null;
            if (handle != null) SharedMotionDriver.Unsubscribe(handle);
        }

        bool StepAmbientSweep(float dt) {
            if (IsDisposed || Disposing || !Visible || hideAnimating || !SharedMotionDriver.MotionEnabled || HostFormMinimized() || cachedAmbientStyle == "none") {
                StopAmbientMotion();
                return false;
            }
            float clamped = Math.Min(0.05f, Math.Max(0.001f, dt));
            ambientPhase = (ambientPhase + clamped / AmbientSweepPeriodSeconds) % 1f;
            ambientRemainingSeconds -= clamped;
            if (ambientRemainingSeconds <= 0f) {
                StopAmbientMotion();
                Invalidate();
                return false;
            }
            Invalidate();
            return true;
        }

        // Event-driven one-shot ambient sweep: subscribes to SharedMotionDriver only during active
        // hover/activation/state transitions and unsubscribes deterministically on settle (0% idle CPU).
        void SyncAmbientMotion() {
            bool canRun = CanRunAmbientMotion();
            if (canRun && ambientRemainingSeconds > 0f) {
                if (ambientMotionHandle == null) {
                    ambientMotionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                        return StepAmbientSweep(dt);
                    });
                }
            } else {
                StopAmbientMotion();
            }
        }
        protected override void OnVisibleChanged(EventArgs e) {
            base.OnVisibleChanged(e);
            if (Visible && IsHandleCreated && !ambientInitialSweepDone) {
                ambientInitialSweepDone = true;
                TriggerAmbientSweep(AmbientSweepDurationSeconds);
            } else {
                SyncAmbientMotion();
            }
        }
        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);
            if (Visible && !ambientInitialSweepDone) {
                ambientInitialSweepDone = true;
                TriggerAmbientSweep(AmbientSweepDurationSeconds);
            } else {
                SyncAmbientMotion();
            }
        }
        protected override void Dispose(bool disposing) {
            if (disposing) {
                if (ambientMotionHandle != null) { SharedMotionDriver.Unsubscribe(ambientMotionHandle); ambientMotionHandle = null; }
                if (motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
                DisposeHideExitCache();
                if (hideAnimating) {
                    hideAnimating = false;
                    if (onHideAnimStateChanged != null) onHideAnimStateChanged(false);
                }
                if (eyeTip != null) { eyeTip.Dispose(); eyeTip = null; }
            }
            base.Dispose(disposing);
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            if (!suppressInteractiveChrome && !hideAnimating && (e.Button == MouseButtons.Left || e.Button == MouseButtons.Right)) {
                pressedButton = e.Button;
                dragTriggered = false;
                dragStartClient = e.Location;
                if (e.Button == MouseButtons.Left) {
                    float scale = ControlCenterTokens.ScaleFor(this, dpi);
                    float lw = Width / scale, lh = Height / scale;
                    var pt = new PointF(e.X / scale, e.Y / scale);
                    bool inBtn = (onToggleHidden != null && item != null && item.CanHide && EyeButtonRect().Contains(pt))
                        || MenuButtonRect(lw).Contains(pt)
                        || ShowcasePrimaryButtonRect(lw, lh).Contains(pt)
                        || ShowcaseMicButtonRect(lw, lh).Contains(pt);
                    if (!inBtn && SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible) {
                        pressT.SetTarget(1f, true);
                        EnsureMotion();
                        TriggerAmbientSweep(AmbientSweepDurationSeconds);
                    }
                }
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e) {
            MouseButtons downBtn = pressedButton;
            bool wasDragged = dragTriggered;
            pressedButton = MouseButtons.None;
            dragTriggered = false;
            if (SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible) {
                pressT.SetTarget(0f, true);
                if (!pressT.Settled) EnsureMotion();
            } else {
                pressT.Snap(0f);
            }
            if (!suppressInteractiveChrome && !hideAnimating && !wasDragged && downBtn == e.Button && ClientRectangle.Contains(e.Location) && item != null) {
                float scale = ControlCenterTokens.ScaleFor(this, dpi);
                float lw = Width / scale, lh = Height / scale;
                var pt = new PointF(e.X / scale, e.Y / scale);
                if (e.Button == MouseButtons.Right) {
                    if (onContextMenu != null) onContextMenu(item, this, e.Location);
                } else if (e.Button == MouseButtons.Left) {
                    if (onToggleHidden != null && item.CanHide && EyeButtonRect().Contains(pt)) {
                        UpdateEyeTooltip(false);
                        if (CanPlayInteractiveExitAnimation()) StartHideExitAnimation(true);
                        else onToggleHidden(item);
                    } else if (MenuButtonRect(lw).Contains(pt)) {
                        if (onContextMenu != null) onContextMenu(item, this, new Point(e.X, e.Y + 4));
                    } else if (ShowcasePrimaryButtonRect(lw, lh).Contains(pt)) {
                        if (AudioPrimaryClicked != null) AudioPrimaryClicked(item);
                    } else if (ShowcaseMicButtonRect(lw, lh).Contains(pt)) {
                        if (AudioSecondaryClicked != null) AudioSecondaryClicked(item);
                    } else if (onOpenDetail != null) {
                        onOpenDetail(item);
                    }
                }
            }
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            ThemeSurfaceRenderer.PaintHost(g, this, palette);
            if (item == null) return;
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            if (!hideAnimating) {
                PaintCardSurface(g, scale, false, false);
                return;
            }
            float t = HideAnimProgress;
            float inv = 1f - t;
            float ease = 1f - inv * inv * inv; // CubicOut
            float dy = -10f * ease * scale;
            int bw = Math.Max(1, Width), bh = Math.Max(1, Height);
            if (hideExitCacheBmp == null || hideExitCacheBmp.Width != bw || hideExitCacheBmp.Height != bh) {
                DisposeHideExitCache();
                hideExitCacheBmp = new Bitmap(bw, bh, PixelFormat.Format32bppArgb);
                using (var bg = Graphics.FromImage(hideExitCacheBmp)) {
                    bg.Clear(Color.Transparent);
                    PaintCardSurface(bg, scale, true, true);
                }
            }
            float s = 1f - 0.12f * ease;
            float drawW = bw * s;
            float drawH = bh * s;
            float drawX = (bw - drawW) / 2f;
            float drawY = (bh - drawH) / 2f + dy;
            var dst = new RectangleF(drawX, drawY, drawW, drawH);
            var prevInterp = g.InterpolationMode;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var ia = new ImageAttributes()) {
                var cm = new ColorMatrix { Matrix33 = Math.Max(0f, Math.Min(1f, 1f - ease)) };
                ia.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                g.DrawImage(hideExitCacheBmp, new[] { new PointF(dst.Left, dst.Top), new PointF(dst.Right, dst.Top), new PointF(dst.Left, dst.Bottom) },
                    new RectangleF(0f, 0f, bw, bh), GraphicsUnit.Pixel, ia);
            }
            g.InterpolationMode = prevInterp;
            // Subtle accent ripple expanding from the eye button center during hide exit (tightened to stay inside card)
            var eyeR = EyeButtonRect();
            float rCx = (eyeR.X + eyeR.Width / 2f) * scale;
            float rCy = (eyeR.Y + eyeR.Height / 2f) * scale + dy * 0.5f;
            float radius = (7f + 7.5f * ease) * scale;
            int rAlpha = Math.Max(0, Math.Min(255, (int)Math.Round(135f * (1f - ease))));
            if (rAlpha > 2) {
                using (var rPen = new Pen(Color.FromArgb(rAlpha, VisualDesign.HighContrast ? palette.Foreground : palette.Accent), Math.Max(1f, 1.8f * scale * (1f - 0.35f * ease)))) {
                    g.DrawEllipse(rPen, rCx - radius, rCy - radius, radius * 2f, radius * 2f);
                }
            }
        }

        void PaintCardSurface(Graphics g, float scale, bool forceEyeOff, bool forOffscreenFade) {
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = forOffscreenFade ? TextRenderingHint.AntiAliasGridFit : TextRenderingHint.ClearTypeGridFit;
                using (forOffscreenFade ? CompactRenderer.BeginOffscreenAlphaText() : CompactRenderer.BeginControlTextSurface(g)) {
                float lw = Width / scale, lh = Height / scale;
                if (dragSource) {
                    var ph = new RectangleF(2f, 2f, Math.Max(20f, lw - 4f), Math.Max(20f, lh - 4f));
                    CompactRenderer.Fill(g, ph, Color.FromArgb(dark ? 22 : 14, palette.Accent), 12f);
                    using (var php = VisualDesign.RoundRect(ph.X, ph.Y, ph.Width, ph.Height, 12f))
                    using (var phPen = new Pen(Color.FromArgb(dark ? 150 : 125, palette.Accent), 1.5f) { DashStyle = DashStyle.Dash }) {
                        g.DrawPath(phPen, php);
                    }
                    return;
                }
                float ht = Math.Max(0f, Math.Min(1f, hoverT.Value));
                float ptScale = Math.Max(0f, Math.Min(1f, pressT.Value));
                if (SharedMotionDriver.MotionEnabled && !forOffscreenFade) {
                    if (ptScale > 0.005f) {
                        float cs = 1f - 0.018f * ptScale;
                        g.TranslateTransform(lw / 2f, lh / 2f);
                        g.ScaleTransform(cs, cs);
                        g.TranslateTransform(-lw / 2f, -lh / 2f);
                    } else if (ht > 0.01f) {
                        g.TranslateTransform(0f, -2.2f * ht);
                    }
                }
                // Leave enough headroom for the existing 2.2px hover lift.
                var bounds = new RectangleF(1.5f, 4.5f, lw - 3f, lh - 7f);
                bool isShowcase = item.IsShowcase;
                bool isFresh = !isShowcase && item.Battery != null && item.Battery.Fresh;
                bool isCharging = !isShowcase && isFresh && item.Battery.Charging;
                bool isOffline = !isShowcase && item.Battery != null && !isFresh && item.Battery.Percent.HasValue;
                Color chargeCol = ThemePalette.LevelColor(100, dark);
                Color secondary = ControlCenterTokens.SecondaryText(palette, dark);

                Color? tint = isCharging ? Color.FromArgb(dark ? 14 : 9, chargeCol)
                    : ht > .01f ? (Color?)Color.FromArgb((int)Math.Round((dark ? 14 : 8) * ht), palette.Foreground) : null;
                SupporterBadgeInfo badgeNow = null;
                string effAmb = "none";
                bool hasShowcaseAmbient = false;
                if (isShowcase && item.Card != null && item.Card.Showcase != null && !VisualDesign.HighContrast && !forOffscreenFade) {
                    badgeNow = SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current);
                    effAmb = SupporterTrialManager.EffectiveAmbientStyleForUser(item.Card.Showcase, badgeNow);
                    hasShowcaseAmbient = effAmb != "none";
                }
                var rect = ThemeSurfaceRenderer.DrawCard(g, bounds, palette, layered: forOffscreenFade,
                    selected: isSelected, accent: isCharging ? (Color?)chargeCol : null, tint: tint);
                float radius = ThemeSurfaceRenderer.CardRadius(palette);
                if (hasShowcaseAmbient) {
                    var fbAmb = new PanelFeedback { ActiveSupporterBadge = badgeNow, AmbientPhase = ambientPhase };
                    CompactRenderer.DrawShowcaseAmbientBorder(g, rect, item.Card.Showcase, fbAmb, dark, hovered, ptScale > 0.1f, radius, ambientPhase, effAmb, false);
                }
                float cardPulseA = forOffscreenFade ? 0f : EffectivePulseAlpha();
                Color cardPulseCol = InputPulseVisuals.AccentColor(pulseKind, dark);
                if (cardPulseA > 0.01f) {
                    InputPulseVisuals.DrawLeftSignalBar(g, rect, cardPulseCol, cardPulseA, 10f);
                }
                bool focus = Focused && ShowFocusCues;
                if (focus || item.Hidden || (isSelected && VisualDesign.HighContrast)) {
                    Color edge = VisualDesign.HighContrast ? SystemColors.Highlight : focus ? palette.Accent : palette.Muted;
                    using (var path = VisualDesign.RoundRect(rect.X + 1f, rect.Y + 1f, rect.Width - 2f, rect.Height - 2f, radius - 1f))
                    using (var pen = new Pen(edge, 1f)) {
                        if (item.Hidden) pen.DashStyle = DashStyle.Dash;
                        g.DrawPath(pen, path);
                    }
                }

                // Top area: Dual-mode stage (Custom product image + floating high-contrast battery pill, OR default 88x88 Hero Ring)
                int? pct = item.Battery != null ? item.Battery.Percent : (int?)null;
                Color accent = pct.HasValue && isFresh ? (isCharging ? chargeCol : ThemePalette.LevelColor(pct, dark)) : palette.Muted;
                var stageRect = new RectangleF(10f, 12f, Math.Max(40f, lw - 20f), 94f);
                bool dimmedImage = isOffline || item.Hidden;
                float imgParallax = (!forOffscreenFade && SharedMotionDriver.MotionEnabled && !PopupPages.Reduced && ht > 0.005f) ? ht : 0f;
                bool drewCardImage = previewCardBitmap != null
                    ? CustomDeviceCardImageStore.TryDrawBitmapInStage(g, previewCardBitmap, previewCardHasTransparency, stageRect, 8f, previewCardFitOverride, dark, palette, isCharging, dimmedImage, imgParallax)
                    : (!String.IsNullOrEmpty(item.Key) && CustomDeviceCardImageStore.TryDrawCardImage(g, item.Key, stageRect, 8f, null, dark, palette, isCharging, dimmedImage, imgParallax));

                if (drewCardImage) {
                    if (!isShowcase) {
                        DrawFloatingBatteryPill(g, stageRect, item.Kind, pct, isFresh, isCharging, accent, secondary);
                    }
                } else if (isShowcase) {
                    // Pure Device Wall pedestal (no empty battery ring, no placeholder dash)
                    float pedSize = 84f;
                    var pedRect = new RectangleF((lw - pedSize) / 2f, 18f, pedSize, pedSize);
                    Color pedTone = item.AudioMicMuted == true ? ThemePalette.LevelColor(10, dark) : palette.Accent;
                    if (!VisualDesign.HighContrast) {
                        using (var pPath = new GraphicsPath()) {
                            pPath.AddEllipse(pedRect);
                            using (var pgb = new PathGradientBrush(pPath)) {
                                pgb.CenterColor = Color.FromArgb(dark ? 44 : 26, pedTone);
                                pgb.SurroundColors = new[] { Color.FromArgb(dark ? 10 : 8, palette.Foreground) };
                                g.FillPath(pgb, pPath);
                            }
                        }
                        using (var rim = new Pen(Color.FromArgb(dark ? 58 : 42, pedTone), 1.2f)) {
                            g.DrawEllipse(rim, pedRect);
                        }
                    } else {
                        using (var rim = new Pen(palette.Foreground, 1.2f)) g.DrawEllipse(rim, pedRect);
                    }
                    ControlCenterTokens.DrawDeviceIcon(
                        g,
                        item.Key,
                        ControlCenterTokens.SymbolForKind(item.Kind),
                        new RectangleF(pedRect.X + 24f, pedRect.Y + 24f, 36f, 36f),
                        VisualDesign.HighContrast ? palette.Foreground : (item.Hidden ? secondary : palette.Foreground),
                        item.Hidden);
                } else {
                    // Centered Hero Ring (88x88)
                    float ringSize = 88f;
                    var ringBox = new RectangleF((lw - ringSize) / 2f, 16f, ringSize, ringSize);
                    var ring = new RectangleF(ringBox.X + 7f, ringBox.Y + 7f, ringSize - 14f, ringSize - 14f);
                    float ringPulseA = cardPulseA;
                    if (ringPulseA > 0.01f) {
                        Color pCol = cardPulseCol;
                        if (VisualDesign.HighContrast) {
                            using (var hcPen = new Pen(SystemColors.Highlight, 2f)) {
                                g.DrawEllipse(hcPen, ring.X - 6.5f, ring.Y - 6.5f, 87f, 87f);
                            }
                        } else {
                            int innerA = (int)Math.Round((dark ? 175f : 145f) * ringPulseA);
                            if (innerA > 0) {
                                using (var innerPen = new Pen(Color.FromArgb(innerA, pCol), 1.3f)) {
                                    g.DrawEllipse(innerPen, ring.X - 6.5f, ring.Y - 6.5f, 87f, 87f);
                                }
                            }
                        }
                    }
                    using (var trackPen = new Pen(VisualDesign.HighContrast ? palette.Foreground : palette.Track, VisualDesign.HighContrast ? 2f : 5.6f)) {
                        g.DrawEllipse(trackPen, ring);
                    }
                    if (!VisualDesign.HighContrast && pct.HasValue && warningThreshold > 0 && warningThreshold < 100) {
                        double rad = (-90.0 + 360.0 * warningThreshold / 100.0) * Math.PI / 180.0;
                        float rcx = ring.X + ring.Width / 2f, rcy = ring.Y + ring.Height / 2f, radR = ring.Width / 2f;
                        float cos = (float)Math.Cos(rad), sin = (float)Math.Sin(rad);
                        using (var tickPen = new Pen(Color.FromArgb(dark ? 145 : 135, ThemePalette.LevelColor(10, dark)), 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                            g.DrawLine(tickPen, rcx + cos * (radR - 3.8f), rcy + sin * (radR - 3.8f), rcx + cos * (radR + 3.8f), rcy + sin * (radR + 3.8f));
                        }
                    }
                    if (pct.HasValue) {
                        float sweep = 360f * Math.Max(0, Math.Min(100, pct.Value)) / 100f;
                        if (sweep > 0.5f) {
                            using (var arcPen = new Pen(accent, 6.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(arcPen, ring, -90f, sweep);
                        }
                    }
                    string pctTxt = pct.HasValue ? pct.Value.ToString() : "—";
                    float dSize = pct.HasValue ? (isCharging ? 19.5f : 22.5f) : 17f;
                    var prevHintNum = g.TextRenderingHint;
                    int prevContrastNum = g.TextContrast;
                    var prevOffsetNum = g.PixelOffsetMode;
                    g.PixelOffsetMode = PixelOffsetMode.Default;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.TextContrast = 2;
                    try {
                    using (var font = new Font("Segoe UI", dSize, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var pctFont = new Font("Segoe UI", Math.Max(10f, dSize * 0.48f), FontStyle.Regular, GraphicsUnit.Pixel))
                    using (var brush = new SolidBrush(pct.HasValue ? (isFresh ? accent : palette.Muted) : palette.Muted))
                    using (var uBrush = new SolidBrush(isCharging ? accent : palette.Muted))
                    using (var fmt = StringFormat.GenericTypographic) {
                        var numSz = g.MeasureString(pctTxt, font, 160, fmt);
                        if (pct.HasValue) {
                            var unitSz = g.MeasureString("%", pctFont, 50, fmt);
                            float boltW = isCharging ? 10.5f : 0f;
                            float totalW = boltW + numSz.Width + 1.5f + unitSz.Width;
                            float x = ringBox.X + (ringSize - totalW) / 2f;
                            float y = ringBox.Y + (ringSize - numSz.Height) / 2f;
                            if (isCharging) {
                                CompactRenderer.DrawSymbol(g, "bolt", new RectangleF(x - 1f, ringBox.Y + (ringSize - 11.5f) / 2f, 10.5f, 11.5f), accent);
                                x += boltW;
                            }
                            float numAsc = font.Size * font.FontFamily.GetCellAscent(font.Style) / font.FontFamily.GetEmHeight(font.Style);
                            float pctAsc = pctFont.Size * pctFont.FontFamily.GetCellAscent(pctFont.Style) / pctFont.FontFamily.GetEmHeight(pctFont.Style);
                            g.DrawString(pctTxt, font, brush, x, y, fmt);
                            g.DrawString("%", pctFont, uBrush, x + numSz.Width + 1.5f, y + (numAsc - pctAsc), fmt);
                        } else {
                            g.DrawString(pctTxt, font, brush, ringBox.X + (ringSize - numSz.Width) / 2f, ringBox.Y + (ringSize - numSz.Height) / 2f, fmt);
                        }
                    }
                    } finally {
                        g.PixelOffsetMode = prevOffsetNum;
                        g.TextRenderingHint = prevHintNum;
                        g.TextContrast = prevContrastNum;
                    }
                }

                // Draw top-left eye and top-right "⋯" after stage image so controls remain crisp above any custom image
                if (!suppressInteractiveChrome) {
                    if (onToggleHidden != null && item.CanHide) {
                        var eyeR = EyeButtonRect();
                        bool eyeOff = item.Hidden || forceEyeOff;
                        float et = Math.Max(0f, Math.Min(1f, eyeHoverT.Value));
                        if (VisualDesign.HighContrast) {
                            CompactRenderer.Fill(g, eyeR, SystemColors.Window, 9f);
                            using (var ep = VisualDesign.RoundRect(eyeR.X, eyeR.Y, eyeR.Width, eyeR.Height, 9f))
                            using (var epen = new Pen(eyeOff || hoveredEye ? palette.Accent : palette.Foreground, hoveredEye ? 1.5f : 1f)) g.DrawPath(epen, ep);
                        } else if (eyeOff) {
                            Color pillBg = Color.FromArgb(dark ? (48 + (int)(22 * et)) : (30 + (int)(18 * et)), palette.Accent);
                            Color pillBorder = Color.FromArgb(dark ? (115 + (int)(45 * et)) : (88 + (int)(42 * et)), palette.Accent);
                            CompactRenderer.Fill(g, eyeR, pillBg, 9f);
                            using (var ep = VisualDesign.RoundRect(eyeR.X, eyeR.Y, eyeR.Width, eyeR.Height, 9f))
                            using (var epen = new Pen(pillBorder, 1f)) g.DrawPath(epen, ep);
                        } else if (drewCardImage) {
                            Color imgBg = Color.FromArgb(dark ? (192 + (int)(32 * et)) : (216 + (int)(26 * et)), palette.Card);
                            Color imgBorder = et > 0.05f
                                ? Color.FromArgb((int)(110 * et), palette.Accent)
                                : Color.FromArgb(dark ? 68 : 48, palette.Border);
                            CompactRenderer.Fill(g, eyeR, imgBg, 9f);
                            using (var ep = VisualDesign.RoundRect(eyeR.X, eyeR.Y, eyeR.Width, eyeR.Height, 9f))
                            using (var epen = new Pen(imgBorder, 1f)) g.DrawPath(epen, ep);
                        } else {
                            int bgA = (dark ? 16 : 10) + (int)Math.Round((dark ? 20 : 16) * et);
                            Color trayBg = Color.FromArgb(bgA, palette.Foreground);
                            Color trayBorder = et > 0.05f
                                ? SharedMotionDriver.LerpColor(Color.FromArgb(dark ? 42 : 28, palette.Border), Color.FromArgb(dark ? 120 : 95, palette.Accent), et)
                                : Color.FromArgb(dark ? 42 : 28, palette.Border);
                            CompactRenderer.Fill(g, eyeR, trayBg, 9f);
                            using (var ep = VisualDesign.RoundRect(eyeR.X, eyeR.Y, eyeR.Width, eyeR.Height, 9f))
                            using (var epen = new Pen(trayBorder, 1f)) g.DrawPath(epen, ep);
                        }
                        Color eyeFg = VisualDesign.HighContrast
                            ? (eyeOff || hoveredEye ? palette.Accent : palette.Foreground)
                            : (eyeOff
                                ? palette.Accent
                                : SharedMotionDriver.LerpColor(Color.FromArgb(hovered || drewCardImage ? 232 : 195, secondary), palette.Foreground, et));
                        CompactRenderer.DrawSymbol(g, eyeOff ? "eye-off" : "eye", new RectangleF(eyeR.X + 6.5f, eyeR.Y + 6.5f, 17f, 17f), eyeFg);
                    }

                    var menuR = MenuButtonRect(lw);
                    float mt = Math.Max(0f, Math.Min(1f, menuHoverT.Value));
                    if (VisualDesign.HighContrast) {
                        if (drewCardImage || hoveredMenu) {
                            CompactRenderer.Fill(g, menuR, SystemColors.Window, 9f);
                        }
                    } else if (drewCardImage) {
                        Color imgMenuBg = Color.FromArgb(dark ? (192 + (int)(32 * mt)) : (216 + (int)(26 * mt)), palette.Card);
                        CompactRenderer.Fill(g, menuR, imgMenuBg, 9f);
                    } else if (mt > 0.02f) {
                        CompactRenderer.Fill(g, menuR, Color.FromArgb((int)Math.Round((dark ? 28 : 18) * mt), palette.Foreground), 9f);
                    }
                    Color menuFg = SharedMotionDriver.LerpColor(Color.FromArgb(hovered || drewCardImage ? 230 : 185, secondary), palette.Foreground, mt);
                    CompactRenderer.DrawSymbol(g, "more", new RectangleF(menuR.X + 7f, menuR.Y + 7f, 16f, 16f), menuFg);
                }

                // Optically centered [Icon] Title (accounts for icon visual weight vs text ascent)
                float titleY = 113f;
                float iconBoxSize = 22f;
                float titleGap = 6.5f;
                float maxNameW = Math.Max(56f, lw - 52f);
                float rawNameW = CompactRenderer.MeasureSingleLineWidth(g, item.Name ?? "", 12.5f, true);
                float measuredNameW = Math.Min(maxNameW, Math.Max(24f, rawNameW + 2f));
                float rowW = iconBoxSize + titleGap + measuredNameW;
                float opticalBias = rowW < lw - 32f ? 1.5f : 0f;
                float rowX = Math.Max(12f, Math.Min(lw - 12f - rowW, (lw - rowW) / 2f + opticalBias));
                var iconBox = new RectangleF(rowX, titleY + 0.5f, iconBoxSize, iconBoxSize);
                float pulseA = cardPulseA;
                Color pulseCol = cardPulseCol;
                Color tileFill = isCharging && !VisualDesign.HighContrast ? ThemePalette.Blend(palette.RaisedSurface, chargeCol, dark ? 28 : 18) : palette.RaisedSurface;
                if (pulseA > 0.01f && !VisualDesign.HighContrast && !isCharging) {
                    tileFill = ThemePalette.Blend(tileFill, pulseCol, (int)Math.Round((dark ? 28f : 18f) * pulseA));
                }
                CompactRenderer.Fill(g, iconBox, tileFill, 6f);
                if (!VisualDesign.HighContrast) {
                    using (var tp = VisualDesign.RoundRect(iconBox.X, iconBox.Y, iconBox.Width, iconBox.Height, 6f))
                    using (var tpen = new Pen(isCharging ? Color.FromArgb(dark ? 95 : 110, chargeCol) : Color.FromArgb(dark ? 45 : 35, palette.Border), 1f)) g.DrawPath(tpen, tp);
                }
                if (pulseA > 0.01f) {
                    if (VisualDesign.HighContrast) {
                        using (var tp = VisualDesign.RoundRect(iconBox.X, iconBox.Y, iconBox.Width, iconBox.Height, 6f))
                        using (var tpen = new Pen(SystemColors.Highlight, 1.5f)) g.DrawPath(tpen, tp);
                    } else {
                        int pBrdA = (int)Math.Round((dark ? 210f : 185f) * pulseA);
                        if (pBrdA > 0) {
                            var er = new RectangleF(iconBox.X + 0.6f, iconBox.Y + 0.6f, iconBox.Width - 1.2f, iconBox.Height - 1.2f);
                            using (var tp = VisualDesign.RoundRect(er.X, er.Y, er.Width, er.Height, 5.4f))
                            using (var tpen = new Pen(Color.FromArgb(pBrdA, pulseCol), 1.2f)) g.DrawPath(tpen, tp);
                        }
                    }
                }
                Color symCol = isCharging ? chargeCol : (isFresh && ThemePalette.IsLow(item.Battery, warningThreshold) ? ThemePalette.LevelColor(10, dark) : (isOffline ? Color.FromArgb(160, secondary) : palette.Foreground));
                if (pulseA > 0.5f && !isCharging && !VisualDesign.HighContrast) {
                    symCol = SharedMotionDriver.LerpColor(symCol, pulseCol, (pulseA - 0.5f) * 1.1f);
                }
                ControlCenterTokens.DrawDeviceIcon(g, item.Key, ControlCenterTokens.SymbolForKind(item.Kind), new RectangleF(iconBox.X + 4f, iconBox.Y + 4f, 14f, 14f), symCol, isOffline, true);
                float labelW = Math.Min(measuredNameW + 2f, Math.Max(32f, lw - (iconBox.Right + titleGap) - 12f));
                CompactRenderer.DrawLabel(g, item.Name, new RectangleF(iconBox.Right + titleGap, titleY + 0.5f, labelW, 22f), 12.5f, true, isOffline ? secondary : palette.Foreground, StringAlignment.Near);

                // Status pill / offline recency + MyFinder DPI badge (or Showcase pure subtitle & audio micro-controls)
                float metaY = 142f;
                if (isShowcase) {
                    string scStatus = !String.IsNullOrEmpty(item.StateText) ? item.StateText : (item.Transport ?? "桌面展示");
                    Color scCol = (item.AudioMicMuted == true) ? ThemePalette.LevelColor(10, dark)
                        : ((item.AudioIsDefaultOutput || item.AudioIsDefaultInput) ? palette.Accent : secondary);
                    CompactRenderer.DrawLabel(g, scStatus, new RectangleF(12f, metaY, lw - 24f, 18f), 12f, item.AudioIsDefaultOutput || item.AudioIsDefaultInput || item.AudioMicMuted == true, scCol, StringAlignment.Center);

                    if (ShowcaseHasAudioControls()) {
                        DrawAudioActionButtons(g, lw, lh);
                    } else {
                        var tagR = new RectangleF((lw - 68f) / 2f, lh - 32f, 68f, 19f);
                        CompactRenderer.Fill(g, tagR, Color.FromArgb(dark ? 22 : 14, palette.Foreground), 9.5f);
                        CompactRenderer.DrawLabel(g, "设备展示", tagR, 10.5f, false, Color.FromArgb(dark ? 185 : 195, secondary), StringAlignment.Center);
                    }
                } else if (isCharging) {
                    bool wiredChg = item.Battery.WiredCharging;
                    string pillText = wiredChg ? "已插线充电" : "充电中";
                    float pw = wiredChg ? 86f : 66f;
                    var pr = new RectangleF((lw - pw) / 2f, metaY, pw, 20f);
                    CompactRenderer.Fill(g, pr, Color.FromArgb(dark ? 42 : 30, chargeCol), 10f);
                    VectorIconRegistry.Draw(g, "bolt", new RectangleF(pr.X + 5f, pr.Y + 3f, 14f, 14f), chargeCol, IconRenderMode.Duotone);
                    CompactRenderer.DrawLabel(g, pillText, new RectangleF(pr.X + 14f, pr.Y, pw - 14f, pr.Height), 11f, true, chargeCol, StringAlignment.Center);
                } else {
                    string statusLine;
                    if (isOffline) {
                        string ago = BatteryEstimate.FormatTimeAgo(item.LastReadingUtc, DateTime.UtcNow);
                        string offBase = item.Kind == "headset" ? "已关机" : "休眠或已关机";
                        statusLine = !String.IsNullOrEmpty(ago) ? offBase + " · " + ago : offBase;
                    } else {
                        statusLine = item.StateText ?? item.Transport;
                    }
                    var statusRect = new RectangleF(12f, metaY, lw - 24f, 19f);
                    if (pulseA > 0.01f) {
                        if (pulseA < 0.99f) {
                            var prevTextHint = g.TextRenderingHint;
                            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                            try {
                                using (CompactRenderer.BeginOffscreenAlphaText()) {
                                    int baseA = Math.Max(0, Math.Min(255, (int)Math.Round(secondary.A * (1f - pulseA))));
                                    if (baseA > 4) CompactRenderer.DrawLabel(g, statusLine, statusRect, 11.5f, false, Color.FromArgb(baseA, secondary), StringAlignment.Center);
                                }
                            } finally {
                                g.TextRenderingHint = prevTextHint;
                            }
                        }
                        string pulseLbl = InputPulseVisuals.LabelForKind(pulseKind);
                        float capW = Math.Min(lw - 24f, Math.Max(72f, CompactRenderer.MeasureSingleLineWidth(g, pulseLbl, 10.5f, true) + 26f));
                        var capRect = new RectangleF((lw - capW) / 2f, metaY, capW, 19f);
                        InputPulseVisuals.DrawInlineSignalCapsule(g, capRect, pulseKind, pulseCol, pulseA, dark);
                    } else {
                        CompactRenderer.DrawLabel(g, statusLine, statusRect, 11.5f, false, secondary, StringAlignment.Center);
                    }
                }

                // Secondary line: ETA / DPI / Mute state
                if (!isShowcase) {
                string sub2 = null;
                if (!String.IsNullOrEmpty(muteLabel)) sub2 = muteLabel;
                else if (!isCharging && !String.IsNullOrEmpty(etaText)) sub2 = etaText + (item.CurrentDpi.HasValue ? " · " + item.CurrentDpi.Value + " DPI" : "");
                else if (item.CurrentDpi.HasValue) sub2 = item.CurrentDpi.Value + " DPI · " + item.Transport;
                else if (isFresh) sub2 = item.Transport;
                if (!String.IsNullOrEmpty(sub2)) {
                    CompactRenderer.DrawLabel(g, sub2, new RectangleF(12f, 165f, lw - 24f, 16f), 10.5f, false, Color.FromArgb(dark ? 170 : 185, secondary), StringAlignment.Center);
                }

                if (ShowcaseHasAudioControls()) {
                    DrawAudioActionButtons(g, lw, lh);
                } else {
                // Bottom 24h mini sparkline (only when history spans >= 18% width); otherwise draw clean battery level track (no orphan dots)
                var sparkR = new RectangleF(14f, Math.Min(lh - 36f, rect.Bottom - 32f), lw - 28f, 24f);
                Color sparkCol = VisualDesign.HighContrast ? palette.Foreground : (isCharging ? chargeCol : (isFresh && pct.HasValue ? ThemePalette.LevelColor(pct, dark) : palette.Muted));
                bool drewSparkline = false;
                if (sparkPoints.Count >= 2 && sparkR.Width > 20f && sparkR.Height > 8f) {
                    long winMs = 24L * 3600 * 1000;
                    long startMs = nowMs - winMs;
                    if (sparkPoints[0].TimestampMs > startMs) startMs = sparkPoints[0].TimestampMs;
                    long endMs = Math.Max(nowMs, sparkPoints[sparkPoints.Count - 1].TimestampMs);
                    long denom = Math.Max(60000L, endMs - startMs);
                    var pts = new PointF[sparkPoints.Count];
                    for (int i = 0; i < sparkPoints.Count; i++) {
                        float fx = Math.Max(0f, Math.Min(1f, (float)((sparkPoints[i].TimestampMs - startMs) / (double)denom)));
                        float fy = 1f - Math.Max(0, Math.Min(100, sparkPoints[i].Percent)) / 100f;
                        pts[i] = new PointF(sparkR.Left + fx * sparkR.Width, sparkR.Top + 2f + fy * (sparkR.Height - 4f));
                    }
                    const long SparkGapMs = 4L * 3600 * 1000;
                    var segIdxs = ControlCenterHistoryChart.SplitSegmentIndices(sparkPoints, SparkGapMs);
                    float validSpanPx = 0f;
                    for (int s = 0; s < segIdxs.Count; s++) {
                        var segIds = segIdxs[s];
                        if (segIds.Count >= 2) {
                            float segSpan = Math.Max(0f, pts[segIds[segIds.Count - 1]].X - pts[segIds[0]].X);
                            if (segSpan >= 4f) validSpanPx += segSpan;
                        }
                    }
                    if (validSpanPx >= sparkR.Width * 0.18f) {
                        drewSparkline = true;
                        using (var refPen = new Pen(Color.FromArgb(dark ? 28 : 22, palette.Border), 1f)) {
                            g.DrawLine(refPen, sparkR.Left, sparkR.Bottom - 1f, sparkR.Right, sparkR.Bottom - 1f);
                        }
                        var gapBridges = ComputeSparklineGapBridges(pts, segIdxs, 4f);
                        if (gapBridges.Count > 0) {
                            Color bridgeCol = VisualDesign.HighContrast ? palette.Border : Color.FromArgb(dark ? 95 : 85, secondary);
                            using (var gapPen = new Pen(bridgeCol, 1f) { DashPattern = new[] { 3f, 2.5f } }) {
                                for (int b = 0; b < gapBridges.Count; b++) {
                                    g.DrawLine(gapPen, gapBridges[b][0], gapBridges[b][1]);
                                }
                            }
                        }
                        using (var spPen = new Pen(Color.FromArgb(isOffline ? 120 : 225, sparkCol), 1.8f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                            PointF? latestRightPoint = null;
                            for (int s = 0; s < segIdxs.Count; s++) {
                                var segIds = segIdxs[s];
                                if (segIds.Count < 2) continue;
                                float segSpan = pts[segIds[segIds.Count - 1]].X - pts[segIds[0]].X;
                                if (segSpan < 4f) continue;
                                bool isLastSegment = (s == segIdxs.Count - 1);
                                bool extendToNow = isLastSegment && !isOffline && pts[segIds[segIds.Count - 1]].X < sparkR.Right - 2f;
                                var arr = new PointF[segIds.Count + (extendToNow ? 1 : 0)];
                                for (int k = 0; k < segIds.Count; k++) arr[k] = pts[segIds[k]];
                                if (extendToNow) {
                                    float extY = pct.HasValue
                                        ? (sparkR.Top + 2f + (1f - Math.Max(0, Math.Min(100, pct.Value)) / 100f) * (sparkR.Height - 4f))
                                        : arr[segIds.Count - 1].Y;
                                    arr[arr.Length - 1] = new PointF(sparkR.Right - 1.5f, extY);
                                }
                                latestRightPoint = arr[arr.Length - 1];
                                if (!VisualDesign.HighContrast) {
                                    using (var area = new GraphicsPath()) {
                                        area.AddLines(arr);
                                        area.AddLine(arr[arr.Length - 1].X, sparkR.Bottom - 1f, arr[0].X, sparkR.Bottom - 1f);
                                        area.CloseFigure();
                                        using (var grad = new LinearGradientBrush(sparkR, Color.FromArgb(dark ? 48 : 34, sparkCol), Color.FromArgb(0, sparkCol), LinearGradientMode.Vertical)) {
                                            var cb = new ColorBlend(3);
                                            cb.Positions = new[] { 0f, 0.72f, 1f };
                                            cb.Colors = new[] {
                                                Color.FromArgb(dark ? 48 : 34, sparkCol),
                                                Color.FromArgb(dark ? 14 : 9, sparkCol),
                                                Color.FromArgb(0, sparkCol)
                                            };
                                            grad.InterpolationColors = cb;
                                            g.FillPath(grad, area);
                                        }
                                    }
                                }
                                g.DrawLines(spPen, arr);
                            }
                            // Right-end 3px solid soft-glow dot at current moment
                            if (latestRightPoint.HasValue) {
                                var ep = latestRightPoint.Value;
                                if (!VisualDesign.HighContrast) {
                                    using (var glowBrush = new SolidBrush(Color.FromArgb(dark ? 88 : 64, sparkCol))) {
                                        g.FillEllipse(glowBrush, ep.X - 3.6f, ep.Y - 3.6f, 7.2f, 7.2f);
                                    }
                                }
                                using (var coreBrush = new SolidBrush(VisualDesign.HighContrast ? palette.Foreground : sparkCol)) {
                                    g.FillEllipse(coreBrush, ep.X - 1.5f, ep.Y - 1.5f, 3f, 3f);
                                }
                            }
                        }
                    }
                }
                if (!drewSparkline) {
                    float barH = VisualDesign.HighContrast ? 4f : palette.Tokens[ThemeMetric.MeterBarHeight];
                    float barRadius = VisualDesign.HighContrast ? 2f : palette.MeterBarRadius;
                    // Preserve the original centerline when the theme changes the bar height.
                    var trackR = new RectangleF(sparkR.Left, lh - 17.25f - barH / 2f, sparkR.Width, barH);
                    Color trackBg = VisualDesign.HighContrast ? SystemColors.ControlDark : palette.Track;
                    CompactRenderer.Fill(g, trackR, trackBg, barRadius);
                    if (pct.HasValue) {
                        float ratio = Math.Max(0.03f, Math.Min(1f, pct.Value / 100f));
                        float fillW = Math.Max(3.5f, trackR.Width * ratio);
                        var fillR = new RectangleF(trackR.X, trackR.Y, fillW, trackR.Height);
                        Color fillCol = VisualDesign.HighContrast
                            ? SystemColors.Highlight
                            : Color.FromArgb(isOffline ? 110 : 210, sparkCol);
                        CompactRenderer.Fill(g, fillR, fillCol, barRadius);
                    }
                }
                }
                } // end !isShowcase

                if (dragOverImage) {
                    using (var dropOverlay = VisualDesign.RoundRect(rect.X + 4f, rect.Y + 4f, rect.Width - 8f, rect.Height - 8f, 10f)) {
                        Color wash = VisualDesign.HighContrast
                            ? Color.FromArgb(200, SystemColors.Window)
                            : Color.FromArgb(dark ? 190 : 210, palette.Card);
                        using (var wb = new SolidBrush(wash)) g.FillPath(wb, dropOverlay);
                        using (var dp = new Pen(VisualDesign.HighContrast ? SystemColors.Highlight : palette.Accent, 2f) { DashStyle = DashStyle.Dash }) {
                            g.DrawPath(dp, dropOverlay);
                        }
                    }
                    string dropText = Localization.T("card_img.drop.hint", "松开设为设备图片");
                    var chipR = new RectangleF(rect.X + 18f, rect.Y + (rect.Height - 28f) / 2f, Math.Max(60f, rect.Width - 36f), 28f);
                    CompactRenderer.Fill(g, chipR, VisualDesign.HighContrast ? SystemColors.Highlight : palette.Accent, 8f);
                    CompactRenderer.DrawLabel(g, dropText, chipR, 12f, true, VisualDesign.HighContrast ? SystemColors.HighlightText : palette.SelectedForeground, StringAlignment.Center);
                }
                }
            } finally { g.Restore(st); }
        }

        internal static List<PointF[]> ComputeSparklineGapBridges(PointF[] pts, IList<List<int>> segIdxs, float minSpanPx = 4f) {
            var bridges = new List<PointF[]>();
            if (pts == null || segIdxs == null || segIdxs.Count < 2) return bridges;
            var drawn = new List<List<int>>();
            for (int s = 0; s < segIdxs.Count; s++) {
                var seg = segIdxs[s];
                if (seg == null || seg.Count < 2) continue;
                int first = seg[0], last = seg[seg.Count - 1];
                if (first < 0 || last < 0 || first >= pts.Length || last >= pts.Length) continue;
                if (pts[last].X - pts[first].X >= minSpanPx) drawn.Add(seg);
            }
            for (int s = 0; s + 1 < drawn.Count; s++) {
                var prev = drawn[s];
                var next = drawn[s + 1];
                bridges.Add(new[] { pts[prev[prev.Count - 1]], pts[next[0]] });
            }
            return bridges;
        }

        void DrawAudioActionButtons(Graphics g, float lw, float lh) {
            var priR = ShowcasePrimaryButtonRect(lw, lh);
            var secR = ShowcaseMicButtonRect(lw, lh);
            string role = ShowcaseDeviceEntry.NormalizeAudioRole(item.AudioRole);
            bool isOutRole = role == "output" || role == "combo";
            bool priAvail = isOutRole ? item.AudioOutputAvailable : item.AudioInputAvailable;
            bool priActive = isOutRole ? item.AudioIsDefaultOutput : item.AudioIsDefaultInput;
            string priTxt = isOutRole
                ? (priActive ? "默认输出" : (priAvail ? "设为默认输出" : "未连接"))
                : (priActive ? "默认麦克风" : (priAvail ? "设为默认麦" : "未连接"));
            string priSym = isOutRole ? "speaker" : "mic";
            Color priBg = VisualDesign.HighContrast
                ? (priActive ? SystemColors.Highlight : SystemColors.Window)
                : (priActive
                    ? Color.FromArgb(dark ? 52 : 32, palette.Accent)
                    : (hoveredAudioPri && priAvail ? ThemePalette.Blend(palette.RaisedSurface, palette.Foreground, dark ? 22 : 14) : palette.RaisedSurface));
            Color priBorder = VisualDesign.HighContrast
                ? palette.Foreground
                : (priActive ? Color.FromArgb(dark ? 150 : 125, palette.Accent) : Color.FromArgb(dark ? 62 : 46, palette.Border));
            Color priFg = VisualDesign.HighContrast
                ? (priActive ? SystemColors.HighlightText : SystemColors.WindowText)
                : (!priAvail ? palette.Muted : (priActive ? palette.Accent : palette.Foreground));
            CompactRenderer.Fill(g, priR, priBg, 8f);
            using (var pp = VisualDesign.RoundRect(priR.X, priR.Y, priR.Width, priR.Height, 8f))
            using (var ppen = new Pen(priBorder, 1f)) g.DrawPath(ppen, pp);
            float txtWMeasure = Math.Min(Math.Max(20f, priR.Width - 28f), CompactRenderer.MeasureSingleLineWidth(g, priTxt, 11f, priActive));
            float groupW = 13f + 5f + txtWMeasure;
            float gx = priR.X + Math.Max(8f, (priR.Width - groupW) / 2f);
            CompactRenderer.DrawSymbol(g, priSym, new RectangleF(gx, priR.Y + (priR.Height - 13f) / 2f, 13f, 13f), priFg);
            CompactRenderer.DrawLabel(g, priTxt, new RectangleF(gx + 18f, priR.Y, Math.Max(20f, priR.Right - (gx + 18f) - 4f), priR.Height), 11f, priActive, priFg, StringAlignment.Near);

            if (!secR.IsEmpty) {
                bool micMuted = item.AudioMicMuted == true;
                bool micAvail = item.AudioInputAvailable && item.AudioMicMuted.HasValue;
                Color red = ThemePalette.LevelColor(10, dark);
                Color secBg = VisualDesign.HighContrast
                    ? (micMuted ? SystemColors.Highlight : SystemColors.Window)
                    : (!micAvail ? palette.RaisedSurface
                    : (micMuted ? Color.FromArgb(dark ? 58 : 34, red) : (hoveredAudioSec ? ThemePalette.Blend(palette.RaisedSurface, palette.Foreground, dark ? 22 : 14) : palette.RaisedSurface)));
                Color secBorder = VisualDesign.HighContrast
                    ? palette.Foreground
                    : (micMuted ? Color.FromArgb(dark ? 155 : 130, red) : Color.FromArgb(dark ? 62 : 46, palette.Border));
                Color secFg = VisualDesign.HighContrast
                    ? (micMuted ? SystemColors.HighlightText : SystemColors.WindowText)
                    : (!micAvail ? palette.Muted : (micMuted ? red : palette.Foreground));
                CompactRenderer.Fill(g, secR, secBg, 8f);
                using (var sp = VisualDesign.RoundRect(secR.X, secR.Y, secR.Width, secR.Height, 8f))
                using (var spen = new Pen(secBorder, 1f)) g.DrawPath(spen, sp);
                CompactRenderer.DrawSymbol(g, micMuted ? "mic-off" : "mic", new RectangleF(secR.X + (secR.Width - 14f) / 2f, secR.Y + (secR.Height - 14f) / 2f, 14f, 14f), secFg);
            }
        }

        internal static RectangleF ComputeFloatingPillRect(RectangleF stageRect, string kind, float pillW, float pillH) {
            float safeW = Math.Min(Math.Max(28f, stageRect.Width - 10f), pillW);
            float safeH = Math.Min(Math.Max(18f, stageRect.Height - 8f), pillH);
            string k = (kind ?? "").Trim().ToLowerInvariant();
            if (k == "keyboard" || k == "gamepad" || k == "speaker") {
                // Wide-body silhouettes span left-to-right across the middle; anchor centered at the bottom apron
                // to avoid colliding with keycaps, grips or corner chrome.
                float cx = stageRect.X + (stageRect.Width - safeW) / 2f;
                float cy = stageRect.Bottom - safeH - 2.5f;
                return new RectangleF(Math.Max(stageRect.Left + 5f, cx), Math.Max(stageRect.Top + 4f, cy), safeW, safeH);
            }
            if (k == "mouse") {
                // Angled mice often extend toward lower-right; bias slightly inward-left from bottom-right edge
                float mx = Math.Max(stageRect.Left + 5f, stageRect.Right - safeW - 4f);
                float my = Math.Max(stageRect.Top + 4f, stageRect.Bottom - safeH - 3f);
                return new RectangleF(mx, my, safeW, safeH);
            }
            float x = Math.Max(stageRect.Left + 5f, stageRect.Right - safeW - 5f);
            float y = Math.Max(stageRect.Top + 4f, stageRect.Bottom - safeH - 4f);
            return new RectangleF(x, y, safeW, safeH);
        }

        void DrawFloatingBatteryPill(Graphics g, RectangleF stageRect, string kind, int? pct, bool isFresh, bool isCharging, Color accent, Color secondary) {
            string txt = pct.HasValue ? (pct.Value.ToString() + "%") : "—";
            float leadW = isCharging ? 10.5f : (pct.HasValue ? 6.5f : 0f);
            float gapW = leadW > 0f ? 4.5f : 0f;
            float txtW;
            using (var pf = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var pfmt = StringFormat.GenericTypographic) {
                txtW = g.MeasureString(txt, pf, 80, pfmt).Width;
            }
            float pillW = Math.Min(stageRect.Width - 10f, Math.Max(42f, leadW + gapW + txtW + 16f));
            float pillH = 24f;
            var pillRect = ComputeFloatingPillRect(stageRect, kind, pillW, pillH);

            if (!VisualDesign.HighContrast) {
                var shadowR = new RectangleF(pillRect.X, pillRect.Y + 1.5f, pillRect.Width, pillRect.Height);
                CompactRenderer.Fill(g, shadowR, Color.FromArgb(dark ? 55 : 22, Color.Black), pillH / 2f);
            }
            Color pillFill = VisualDesign.HighContrast
                ? SystemColors.Window
                : Color.FromArgb(dark ? 232 : 244, dark ? Color.FromArgb(18, 22, 28) : Color.White);
            CompactRenderer.Fill(g, pillRect, pillFill, pillH / 2f);
            using (var pp = VisualDesign.RoundRect(pillRect.X, pillRect.Y, pillRect.Width, pillRect.Height, pillH / 2f))
            using (var ppen = new Pen(VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(dark ? 195 : 175, accent), VisualDesign.HighContrast ? 1.5f : 1.1f)) {
                g.DrawPath(ppen, pp);
            }

            float contentW = leadW + gapW + txtW;
            float cx = pillRect.X + Math.Max(7f, (pillRect.Width - contentW) / 2f);
            if (isCharging) {
                CompactRenderer.DrawSymbol(g, "bolt", new RectangleF(cx, pillRect.Y + (pillH - 11.5f) / 2f, 10.5f, 11.5f), accent);
                cx += leadW + gapW;
            } else if (pct.HasValue) {
                using (var dot = new SolidBrush(accent)) {
                    g.FillEllipse(dot, cx, pillRect.Y + (pillH - 6.5f) / 2f, 6.5f, 6.5f);
                }
                cx += leadW + gapW;
            }
            Color txtCol = VisualDesign.HighContrast
                ? palette.Foreground
                : (isFresh ? (dark ? Color.White : Color.FromArgb(18, 22, 28)) : secondary);
            CompactRenderer.DrawTabularLabel(g, txt, new RectangleF(cx - 1f, pillRect.Y, Math.Max(14f, pillRect.Right - cx - 2f), pillH), 13.5f, true, txtCol, StringAlignment.Near, StringTrimming.None);
        }
    }

    // Detail hero banner product image thumbnail (synchronizes with custom overview card image).
    internal sealed class ControlCenterHeroImageShowcase : Control {
        readonly string deviceKey;
        readonly ThemePalette palette;
        readonly bool dark;
        readonly float dpi;
        readonly bool isCharging;
        readonly bool dimmed;
        readonly Action onClick;
        readonly Action<string> onDropCardImage;
        bool hovered, dragOverImage;
        MouseButtons pressedButton;
        ToolTip tip;

        internal ControlCenterHeroImageShowcase(
            string deviceKey,
            ThemePalette palette,
            bool dark,
            float dpi,
            bool isCharging,
            bool dimmed,
            Action onClick,
            Action<string> onDropCardImage = null) {
            this.deviceKey = deviceKey;
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.isCharging = isCharging;
            this.dimmed = dimmed;
            this.onClick = onClick;
            this.onDropCardImage = onDropCardImage;
            Name = "DeviceHeroCardImage";
            TabStop = onClick != null;
            AccessibleRole = AccessibleRole.PushButton;
            AccessibleName = Localization.T("menu.custom_card_image.adjust", "调整图片显示方式");
            Size = ControlCenterTokens.Sz(136, 96, this.dpi);
            Cursor = onClick != null ? NativeCursors.Hand : Cursors.Default;
            AllowDrop = onDropCardImage != null;
            BackColor = palette.Card;
            tip = new ToolTip { InitialDelay = 250, ReshowDelay = 120, AutoPopDelay = 3000 };
            tip.SetToolTip(this, Localization.T("card_img.hero.tip", "点击调整显示方式或拖入新图片更换"));
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void Dispose(bool disposing) {
            if (disposing && tip != null) { tip.Dispose(); tip = null; }
            base.Dispose(disposing);
        }

        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { pressedButton = MouseButtons.None; hovered = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) pressedButton = MouseButtons.Left; base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) {
            MouseButtons b = pressedButton;
            pressedButton = MouseButtons.None;
            if (b == MouseButtons.Left && ClientRectangle.Contains(e.Location) && onClick != null) onClick();
            base.OnMouseUp(e);
        }
        protected override void OnDragEnter(DragEventArgs drgevent) {
            if (AllowDrop && ControlCenterOverviewCard.ExtractSupportedDroppedImagePath(drgevent != null ? drgevent.Data : null) != null) {
                drgevent.Effect = DragDropEffects.Copy;
                if (!dragOverImage) { dragOverImage = true; Invalidate(); }
            } else if (drgevent != null) {
                drgevent.Effect = DragDropEffects.None;
            }
            base.OnDragEnter(drgevent);
        }
        protected override void OnDragLeave(EventArgs e) { if (dragOverImage) { dragOverImage = false; Invalidate(); } base.OnDragLeave(e); }
        protected override void OnDragDrop(DragEventArgs drgevent) {
            bool wasDrag = dragOverImage;
            dragOverImage = false;
            if (wasDrag) Invalidate();
            string path = AllowDrop ? ControlCenterOverviewCard.ExtractSupportedDroppedImagePath(drgevent != null ? drgevent.Data : null) : null;
            if (path != null && onDropCardImage != null) onDropCardImage(path);
            base.OnDragDrop(drgevent);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            g.Clear(ControlCenterTokens.OpaqueHostColor(this, palette.Card));
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float lw = Width / scale, lh = Height / scale;
                var rect = new RectangleF(1f, 1f, Math.Max(12f, lw - 2f), Math.Max(12f, lh - 2f));
                Color fill = VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(palette.Card, palette.RaisedSurface, hovered ? 85 : 55);
                CompactRenderer.Fill(g, rect, fill, 8f);
                var imgRect = new RectangleF(4f, 4f, Math.Max(8f, lw - 8f), Math.Max(8f, lh - 8f));
                CustomDeviceCardImageStore.TryDrawCardImage(g, deviceKey, imgRect, 6f, null, dark, palette, isCharging, dimmed);
                using (var border = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 8f))
                using (var pen = new Pen(dragOverImage || hovered ? (VisualDesign.HighContrast ? SystemColors.Highlight : palette.Accent) : Color.FromArgb(dark ? 55 : 42, palette.Border), dragOverImage ? 1.8f : 1f)) {
                    if (dragOverImage) pen.DashStyle = DashStyle.Dash;
                    g.DrawPath(pen, border);
                }
            } finally { g.Restore(st); }
        }
    }

    // Live interactive preview dialog for custom device card image import and fit selection.
    internal sealed class CustomCardImagePreviewDialog : ThemedDialog {
        readonly ControlCenterDeviceItem item;
        readonly ThemePalette palette;
        readonly string themeStyleKey;
        readonly float uiScale;
        readonly int warningThreshold;
        readonly Func<string> pickFileOverride;
        readonly Action<string> openLink;
        readonly Panel previewStageFrame;
        readonly ControlCenterOverviewCard previewCard;
        readonly ThemedSegments fitSeg;
        readonly ThemedSegments themeSeg;
        readonly Label errorLabel;
        readonly Label dropHintLabel;
        readonly ThemedButton confirmBtn;
        internal Action<string> CopyExtractCodeOverride { get; set; }
        Bitmap preparedBitmap;
        bool preparedHasTransparency;
        bool ownsPreparedBitmap;
        bool imageChanged;
        bool updatingFitUi;
        bool updatingThemeUi;
        bool previewDark;
        string selectedFit;

        internal Bitmap PreparedBitmap { get { return preparedBitmap; } }
        internal bool PreparedHasTransparency { get { return preparedHasTransparency; } }
        internal string SelectedFit { get { return selectedFit; } }
        internal bool ImageChanged { get { return imageChanged; } }
        internal bool ResetRequested { get; private set; }
        internal bool PreviewDark { get { return previewDark; } }

        internal CustomCardImagePreviewDialog(
            ControlCenterDeviceItem item,
            ThemePalette palette,
            bool dark,
            float uiScale,
            int warningThreshold,
            string etaText,
            string muteLabel,
            List<BatteryHistoryPoint> sparkPoints,
            DateTime nowUtc,
            Bitmap initialBitmap,
            bool initialHasTransparency,
            string initialFit,
            bool ownsInitialBitmap = true,
            Func<string> pickFileOverride = null,
            bool allowReset = false,
            string themeStyleKey = "ocean",
            Action<string> openLink = null) : base(dark) {
            this.item = item;
            this.themeStyleKey = String.IsNullOrWhiteSpace(themeStyleKey) ? "ocean" : themeStyleKey;
            this.palette = palette ?? ThemePalette.For(this.themeStyleKey, dark);
            this.previewDark = dark;
            this.uiScale = ControlCenterTokens.ScaleFor(null, uiScale);
            this.warningThreshold = warningThreshold;
            this.preparedBitmap = initialBitmap;
            this.preparedHasTransparency = initialHasTransparency;
            this.ownsPreparedBitmap = ownsInitialBitmap;
            this.selectedFit = AudioBindings.NormalizeCardImageFit(initialFit) ?? (initialHasTransparency ? "contain" : "cover");
            this.pickFileOverride = pickFileOverride;
            this.openLink = openLink;

            Text = Localization.T("card_img.preview.title", "预览设备卡片图片");
            ClientSize = new Size(576, 424);
            AllowDrop = true;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty, AllowDrop = true };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var sub = Caption(Localization.Format("card_img.preview.subtitle", "确认「{0}」在控制中心卡片中的展示效果，可切换适配方式或更换图片", item != null ? item.Name : ""), false, true);
            sub.MaximumSize = new Size(528, 0);
            sub.Margin = new Padding(0, 0, 0, 12);

            var bodySplit = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 10), AllowDrop = true };
            bodySplit.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bodySplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bodySplit.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            previewCard = new ControlCenterOverviewCard(
                item,
                this.palette,
                dark,
                this.uiScale,
                this.warningThreshold,
                etaText,
                muteLabel,
                sparkPoints,
                nowUtc,
                null,
                null,
                true,
                null,
                null,
                this.preparedBitmap,
                this.preparedHasTransparency,
                this.selectedFit,
                true);
            previewCard.Name = "PreviewOverviewCard";
            previewCard.Margin = Padding.Empty;
            previewCard.AllowDrop = true;

            previewStageFrame = new Panel {
                Name = "PreviewStageFrame",
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(10),
                Margin = new Padding(0, 0, 16, 0),
                BackColor = this.palette.WindowBackground,
                AllowDrop = true
            };
            previewStageFrame.Controls.Add(previewCard);

            var rightCol = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 8, Margin = Padding.Empty, AllowDrop = true };
            rightCol.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var fitLbl = Caption(Localization.T("card_img.preview.fit_label", "显示方式"), false, false, true);
            fitSeg = new ThemedSegments(Theme) { Name = "PreviewFitSegments", Dock = DockStyle.Top, Margin = new Padding(0, 4, 0, 6) };
            fitSeg.AddOption("contain", Localization.T("card_img.preview.fit_contain", "完整显示"), "contain");
            fitSeg.AddOption("cover", Localization.T("card_img.preview.fit_cover", "铺满裁切"), "cover");
            SyncFitSegmentSelection();
            fitSeg.SelectedIndexChanged += delegate {
                if (updatingFitUi) return;
                string v = fitSeg.SelectedValue;
                if (!String.IsNullOrEmpty(v)) {
                    selectedFit = v;
                    previewCard.SetPreviewCardImage(preparedBitmap, preparedHasTransparency, selectedFit);
                }
            };

            var fitHint = Caption(Localization.T("card_img.preview.fit_hint", "透明抠图推荐「完整显示」，桌面实拍推荐「铺满裁切」"), false, true);
            fitHint.MaximumSize = new Size(260, 0);
            fitHint.Margin = new Padding(0, 0, 0, 10);

            var themeLbl = Caption(Localization.T("card_img.preview.theme_label", "预览背景"), false, false, true);
            themeSeg = new ThemedSegments(Theme) { Name = "PreviewThemeSegments", Dock = DockStyle.Top, Margin = new Padding(0, 4, 0, 10) };
            themeSeg.AddOption("light", Localization.T("card_img.preview.theme_light", "浅色"), "light");
            themeSeg.AddOption("dark", Localization.T("card_img.preview.theme_dark", "深色"), "dark");
            SyncThemeSegmentSelection();
            themeSeg.SelectedIndexChanged += delegate {
                if (updatingThemeUi) return;
                string v = themeSeg.SelectedValue;
                if (!String.IsNullOrEmpty(v)) {
                    SetPreviewDark(String.Equals(v, "dark", StringComparison.OrdinalIgnoreCase));
                }
            };

            var actionRow = new FlowLayoutPanel {
                AutoSize = true,
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = new Padding(0, 0, 0, 6)
            };
            var repickBtn = new ThemedButton(Theme, ThemedButtonKind.Secondary) {
                Name = "PreviewRepickButton",
                Text = Localization.T("card_img.preview.repick", "重新选图…"),
                AutoSize = true,
                Margin = new Padding(0, 0, 8, 6)
            };
            repickBtn.Click += delegate { PickAnotherImage(); };

            var packBtn = new ThemedButton(Theme, ThemedButtonKind.Secondary) {
                Name = "PreviewMaterialPackButton",
                Text = Localization.T("card_img.preview.pack_btn", "获取官方素材包 ▾"),
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            };
            packBtn.Click += delegate {
                UpdateCloudMirrorMenu.Show(
                    packBtn,
                    OpenOfficialPackUrl,
                    CustomDeviceCardImageStore.OfficialCardImagePackMirrors,
                    CopyOfficialPackExtractCode);
            };
            actionRow.Controls.Add(repickBtn);
            actionRow.Controls.Add(packBtn);

            dropHintLabel = Caption(Localization.T("card_img.preview.drop_hint", "也可直接将新图片拖入此窗口替换预览"), false, true);
            dropHintLabel.Name = "PreviewDropHintLabel";
            dropHintLabel.MaximumSize = new Size(260, 0);
            dropHintLabel.Margin = new Padding(0, 0, 0, 6);

            errorLabel = Caption("", false, true);
            errorLabel.Name = "PreviewErrorLabel";
            errorLabel.ForeColor = Theme.Error;
            errorLabel.MaximumSize = new Size(260, 0);
            errorLabel.Visible = false;

            rightCol.Controls.Add(fitLbl, 0, 0);
            rightCol.Controls.Add(fitSeg, 0, 1);
            rightCol.Controls.Add(fitHint, 0, 2);
            rightCol.Controls.Add(themeLbl, 0, 3);
            rightCol.Controls.Add(themeSeg, 0, 4);
            rightCol.Controls.Add(actionRow, 0, 5);
            rightCol.Controls.Add(dropHintLabel, 0, 6);
            rightCol.Controls.Add(errorLabel, 0, 7);

            bodySplit.Controls.Add(previewStageFrame, 0, 0);
            bodySplit.Controls.Add(rightCol, 1, 0);

            var buttons = new FlowLayoutPanel {
                AutoSize = true,
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Margin = Padding.Empty
            };
            confirmBtn = new ThemedButton(Theme, ThemedButtonKind.Primary) {
                Name = "PreviewConfirmButton",
                Text = Localization.T("card_img.preview.confirm", "确认应用"),
                DialogResult = DialogResult.OK,
                AutoSize = true,
                Enabled = this.preparedBitmap != null
            };
            var cancelBtn = new ThemedButton(Theme) {
                Name = "PreviewCancelButton",
                Text = Localization.T("card_img.preview.cancel", "取消"),
                DialogResult = DialogResult.Cancel,
                AutoSize = true
            };
            buttons.Controls.AddRange(new Control[] { confirmBtn, cancelBtn });
            if (allowReset) {
                var resetBtn = new ThemedButton(Theme, ThemedButtonKind.Secondary) {
                    Name = "PreviewResetButton",
                    Text = Localization.T("card_img.preview.reset", "恢复默认"),
                    AutoSize = true,
                    Margin = new Padding(0, 0, 8, 0)
                };
                resetBtn.Click += delegate {
                    ResetRequested = true;
                    DialogResult = DialogResult.OK;
                    Close();
                };
                buttons.Controls.Add(resetBtn);
            }

            layout.Controls.Add(sub, 0, 0);
            layout.Controls.Add(bodySplit, 0, 1);
            layout.Controls.Add(buttons, 0, 2);
            Controls.Add(layout);
            WirePreviewDropHandlers(this);
            WirePreviewDropHandlers(layout);
            WirePreviewDropHandlers(bodySplit);
            WirePreviewDropHandlers(previewStageFrame);
            WirePreviewDropHandlers(previewCard);
            WirePreviewDropHandlers(rightCol);
            AcceptButton = confirmBtn;
            CancelButton = cancelBtn;
            ConfigureLayout(layout, buttons, delegate(int w) {
                int cardH = previewCard.Height + previewStageFrame.Padding.Vertical + previewStageFrame.Margin.Vertical;
                return sub.GetPreferredSize(new Size(w, 0)).Height + sub.Margin.Vertical + Math.Max(272, cardH) + 20;
            });
        }

        void WirePreviewDropHandlers(Control target) {
            if (target == null) return;
            target.DragEnter += OnPreviewDragEnter;
            target.DragDrop += OnPreviewDragDrop;
        }

        void OnPreviewDragEnter(object sender, DragEventArgs e) {
            e.Effect = ControlCenterOverviewCard.ExtractSupportedDroppedImagePath(e.Data) != null
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        }

        void OnPreviewDragDrop(object sender, DragEventArgs e) {
            TryHandleDroppedData(e.Data);
        }

        internal bool TryHandleDroppedData(IDataObject data) {
            string path = ControlCenterOverviewCard.ExtractSupportedDroppedImagePath(data);
            if (String.IsNullOrEmpty(path)) return false;
            return TryLoadPreviewFile(path);
        }

        void SyncThemeSegmentSelection() {
            if (themeSeg == null) return;
            updatingThemeUi = true;
            try {
                themeSeg.SelectedIndex = previewDark ? 1 : 0;
            } finally {
                updatingThemeUi = false;
            }
        }

        internal void SetPreviewDark(bool isDark) {
            previewDark = isDark;
            var nextPal = ThemePalette.For(themeStyleKey, isDark);
            previewCard.SetPreviewTheme(nextPal, isDark);
            if (previewStageFrame != null) previewStageFrame.BackColor = nextPal.WindowBackground;
            SyncThemeSegmentSelection();
        }

        void SyncFitSegmentSelection() {
            updatingFitUi = true;
            try {
                fitSeg.SelectedIndex = String.Equals(selectedFit, "cover", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            } finally {
                updatingFitUi = false;
            }
        }

        void OpenOfficialPackUrl(string url) {
            if (this.openLink != null) this.openLink(url);
            else ControlCenterTokens.SafeOpenWebUrl(url);
        }

        void CopyOfficialPackExtractCode(string code) {
            if (String.IsNullOrEmpty(code)) return;
            if (CopyExtractCodeOverride != null) CopyExtractCodeOverride(code);
            else UpdateCloudMirrorMenu.CopyExtractCodeSafely(code);
            if (dropHintLabel != null && !dropHintLabel.IsDisposed) {
                dropHintLabel.Text = Localization.Format("card_img.pack.extract_copied", "已复制素材库提取码（{0}），正在打开网盘…", code);
            }
        }

        internal ContextMenuStrip CreatePackMirrorMenu() {
            return UpdateCloudMirrorMenu.Create(
                OpenOfficialPackUrl,
                CustomDeviceCardImageStore.OfficialCardImagePackMirrors,
                CopyOfficialPackExtractCode);
        }

        void PickAnotherImage() {
            string chosen = null;
            if (pickFileOverride != null) {
                chosen = pickFileOverride();
            } else {
                using (var dlg = new OpenFileDialog()) {
                    dlg.Title = Localization.T("card_img.dialog.title", "选择设备卡片图片（.png / .jpg / .bmp）");
                    dlg.Filter = Localization.T("card_img.dialog.filter", "图片文件 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp");
                    dlg.CheckFileExists = true;
                    dlg.Multiselect = false;
                    if (dlg.ShowDialog(this) == DialogResult.OK) chosen = dlg.FileName;
                }
            }
            if (!String.IsNullOrWhiteSpace(chosen)) {
                TryLoadPreviewFile(chosen);
            }
        }

        internal bool TryLoadPreviewFile(string path) {
            Bitmap nextBmp;
            bool nextTrans;
            string err;
            if (!CustomDeviceCardImageStore.TryPreparePreview(path, out nextBmp, out nextTrans, out err) || nextBmp == null) {
                errorLabel.Text = err ?? Localization.T("card_img.err.corrupt", "图片文件已损坏或格式无效");
                errorLabel.Visible = true;
                return false;
            }
            if (ownsPreparedBitmap && preparedBitmap != null && !ReferenceEquals(preparedBitmap, nextBmp)) {
                preparedBitmap.Dispose();
            }
            preparedBitmap = nextBmp;
            ownsPreparedBitmap = true;
            preparedHasTransparency = nextTrans;
            imageChanged = true;
            selectedFit = nextTrans ? "contain" : "cover";
            SyncFitSegmentSelection();
            errorLabel.Visible = false;
            confirmBtn.Enabled = true;
            previewCard.SetPreviewCardImage(preparedBitmap, preparedHasTransparency, selectedFit);
            return true;
        }

        protected override void Dispose(bool disposing) {
            if (disposing && ownsPreparedBitmap && preparedBitmap != null) {
                preparedBitmap.Dispose();
                preparedBitmap = null;
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class ControlCenterSwatchCard : Control {
        internal const float PreviewAspect = 360f / 202f;
        // One detached bitmap per canonical theme/tone, shared by successive page builds.
        static readonly Dictionary<string, Bitmap> previews = new Dictionary<string, Bitmap>(StringComparer.Ordinal);

        static ControlCenterSwatchCard() {
            AppDomain.CurrentDomain.ProcessExit += DisposePreviews;
            AppDomain.CurrentDomain.DomainUnload += DisposePreviews;
        }

        static void DisposePreviews(object sender, EventArgs e) {
            lock (previews) {
                foreach (var image in previews.Values) if (image != null) image.Dispose();
                previews.Clear();
            }
        }

        static Bitmap LoadPreview(string resource) {
            using (var stream = typeof(ControlCenterSwatchCard).Assembly.GetManifestResourceStream(resource)) {
                if (stream == null) return null;
                try {
                    using (var decoded = new Bitmap(stream)) return new Bitmap(decoded);
                } catch (ArgumentException) { return null; }
                catch (ExternalException) { return null; }
            }
        }

        static bool DrawPreview(Graphics g, RectangleF scene, ThemePalette p) {
            string resource = "ThemePreview.theme-" + p.ThemeKey + (p.Tokens.IsNight ? "-dark.png" : "-light.png");
            lock (previews) {
                Bitmap image;
                if (!previews.TryGetValue(resource, out image)) previews[resource] = image = LoadPreview(resource);
                if (image == null) return false;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                using (var wrap = new ImageAttributes()) {
                    wrap.SetWrapMode(WrapMode.TileFlipXY);
                    g.DrawImage(image, new[] { new PointF(scene.X, scene.Y), new PointF(scene.Right, scene.Y),
                        new PointF(scene.X, scene.Bottom) }, new RectangleF(0, 0, image.Width, image.Height), GraphicsUnit.Pixel, wrap);
                }
                return true;
            }
        }

        readonly string styleKey;
        readonly string styleName;
        readonly bool locked;
        readonly float dpi;
        ThemePalette hostPalette;
        bool dark;
        bool selected;
        object motionHandle;
        readonly SpringChannel hoverT = new SpringChannel(0f, SpringParams.Gentle);
        readonly SpringChannel pressT = new SpringChannel(0f, SpringParams.Snappy);

        internal event EventHandler Chosen;

        internal ControlCenterSwatchCard(string styleKey, string styleName, bool locked, ThemePalette hostPalette, bool dark, float dpi = 1f) {
            this.styleKey = styleKey;
            this.styleName = styleName;
            this.locked = locked;
            this.hostPalette = hostPalette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            TabStop = true;
            Cursor = NativeCursors.Hand;
            AccessibleName = styleName + (locked ? " · " + Localization.T("appearance.palette.supporter", "Supporters only") : "");
            AccessibleRole = AccessibleRole.RadioButton;
            Size = ControlCenterTokens.Sz(160, 114, this.dpi);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = hostPalette.Card;
        }

        internal string StyleKey { get { return styleKey; } }

        void DrawAccessBadge(Graphics g, RectangleF badge, ThemePalette p) {
            Color fill = VisualDesign.HighContrast ? SystemColors.Window : p.Foreground;
            Color ink = VisualDesign.HighContrast ? SystemColors.WindowText : p.Card;
            CompactRenderer.Fill(g, badge, fill, 8f);
            using (var path = VisualDesign.RoundRect(badge.X, badge.Y, badge.Width, badge.Height, 8f))
            using (var pen = new Pen(ink)) g.DrawPath(pen, path);
            VectorIconRegistry.Draw(g, locked ? "lock" : "unlock", RectangleF.Inflate(badge, -4f, -1f), ink, IconRenderMode.Outline);
        }

        void DrawThumbnail(Graphics g, RectangleF scene, ThemePalette p) {
            var state = g.Save();
            try {
                g.PixelOffsetMode = PixelOffsetMode.Half;
                using (var clip = VisualDesign.RoundRect(scene.X, scene.Y, scene.Width, scene.Height, 4f))
                    g.SetClip(clip, CombineMode.Intersect);
                if (!VisualDesign.HighContrast && DrawPreview(g, scene, p)) return;
                // System-color wireframe for high contrast and a safe fallback for missing resources.
                ThemeSurfaceRenderer.DrawCanvas(g, scene, p);
                float railW = Math.Min(32f, Math.Max(14f, (float)Math.Round(scene.Width * .21f)));
                float railRight = scene.Left + railW;
                bool hc = VisualDesign.HighContrast;
                using (var rail = new SolidBrush(hc ? p.RailBackground : p.Tokens[ThemeColor.RailBackground]))
                    g.FillRectangle(rail, scene.Left, scene.Top, railW, scene.Height);
                float pillH = Math.Min(12f, scene.Height * .28f);
                var pill = new RectangleF(scene.Left + 2f, scene.Top + 4f, railW - 4f, pillH);
                ThemeSurfaceRenderer.DrawRailItem(g, pill, p);
                Color indicator = hc ? SystemColors.HighlightText : p.Accent;
                CompactRenderer.Fill(g, new RectangleF(pill.X, pill.Y + 2f, 2f, pillH - 4f), indicator, .5f);
                CompactRenderer.Fill(g, new RectangleF(pill.X + 4f, pill.Y + pillH / 2f - 1f, pill.Width - 6f, 2f), indicator, 1f);
                CompactRenderer.Fill(g, new RectangleF(pill.X + 2f, pill.Bottom + 4f, pill.Width - 4f, 2f), p.Muted, 1f);

                float x = railRight + 3f, w = scene.Right - x - 3f;
                if (w < 16f || scene.Height < 22f) return;
                float buttonW = Math.Min(31f, (float)Math.Round(w * .4f));
                var button = new RectangleF(x + w - buttonW, scene.Y + 2f, buttonW, 10f);
                CompactRenderer.Fill(g, new RectangleF(x + 1f, scene.Top + 5f, w * .36f, 3f), p.Foreground, 1f);
                ThemeSurfaceRenderer.DrawButton(g, button, p, p.Selected);
                float cw = (float)Math.Floor((w - 3f) / 2f);
                for (int i = 0; i < 2; i++) {
                    var slot = new RectangleF(x + i * (w - cw), scene.Y + 14f, cw, scene.Height - 17f);
                    var face = ThemeSurfaceRenderer.DrawCard(g, slot, p, prominent: i == 0);
                    if (face.Width < 8f || face.Height < 9f) continue;
                    float side = Math.Min(20f, Math.Min(face.Width - 5f, face.Height - 6f));
                    var icon = new RectangleF(face.X + (face.Width - side) / 2f, face.Y + (face.Height - side - 3f) / 2f, side, side);
                    VectorIconRegistry.Draw(g, i == 0 ? "mouse" : "headset", icon, p.Foreground, hc ? IconRenderMode.Outline : IconRenderMode.Duotone);
                    float pad = Math.Min(6f, face.Width * .23f);
                    var track = new RectangleF(face.Left + pad, face.Bottom - 5f, face.Width - pad * 2f, 2.5f);
                    float radius = hc ? 1f : p.MeterBarRadius;
                    CompactRenderer.Fill(g, track, p.Track, radius);
                    track.Width *= i == 0 ? .82f : .54f;
                    CompactRenderer.Fill(g, track, hc ? SystemColors.WindowText : p.Tokens[ThemeColor.OkGraphic], radius);
                }
            } finally { g.Restore(state); }
        }

        internal void UpdateState(ThemePalette nextHost, bool isDark, bool isSelected) {
            hostPalette = nextHost;
            dark = isDark;
            selected = isSelected;
            BackColor = hostPalette.Card;
            Invalidate();
        }

        void Activate() { if (Chosen != null) Chosen(this, EventArgs.Empty); }

        bool MotionAllowed { get { return SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible; } }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool active = hoverT.Step(dt) | pressT.Step(dt);
                Invalidate();
                if (!active) motionHandle = null;
                return active;
            });
        }

        protected override void OnClick(EventArgs e) { base.OnClick(e); Activate(); }
        protected override void OnMouseEnter(EventArgs e) {
            hoverT.SetTarget(1f, MotionAllowed);
            if (!hoverT.Settled) EnsureMotion();
            Invalidate();
            base.OnMouseEnter(e);
        }
        protected override void OnMouseLeave(EventArgs e) {
            hoverT.SetTarget(0f, MotionAllowed);
            pressT.SetTarget(0f, MotionAllowed);
            if (!hoverT.Settled || !pressT.Settled) EnsureMotion();
            Invalidate();
            base.OnMouseLeave(e);
        }
        protected override void OnMouseDown(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left) {
                pressT.SetTarget(1f, MotionAllowed);
                if (!pressT.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseDown(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left) {
                pressT.SetTarget(0f, MotionAllowed);
                if (!pressT.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseUp(e);
        }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { pressT.Snap(0f); Invalidate(); base.OnLostFocus(e); }
        protected override void Dispose(bool disposing) {
            if (disposing && motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
            base.Dispose(disposing);
        }
        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { e.Handled = true; Activate(); }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            ThemeSurfaceRenderer.PaintHost(g, this, hostPalette);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Default;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                using (CompactRenderer.BeginControlTextSurface(g)) {
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 18f || lh <= 4f) return;
                float ht = VisualDesign.HighContrast ? 0f : Math.Max(0f, Math.Min(1f, hoverT.Value));
                float pt = VisualDesign.HighContrast ? 0f : Math.Max(0f, Math.Min(1f, pressT.Value));
                if (pt > 0.005f && Enabled) {
                    float sc = 1f - 0.018f * pt;
                    g.TranslateTransform(lw / 2f, lh / 2f);
                    g.ScaleTransform(sc, sc);
                    g.TranslateTransform(-lw / 2f, -lh / 2f);
                }
                var card = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                Color fill = ht > 0.01f ? SharedMotionDriver.LerpColor(hostPalette.Card, hostPalette.RaisedSurface, ht) : hostPalette.Card;
                CompactRenderer.Fill(g, card, fill, 8f);
                // Only the chosen swatch keeps a crisp outline; the others fade to a hairline so the grid stays quiet.
                Color border = VisualDesign.HighContrast ? (selected ? SystemColors.Highlight : SystemColors.WindowText)
                    : selected ? hostPalette.Foreground
                    : Color.FromArgb((int)Math.Round((dark ? 70 : 90) + (dark ? 42 : 52) * ht), hostPalette.Border);
                using (var path = VisualDesign.RoundRect(card.X, card.Y, card.Width, card.Height, 8f))
                using (var pen = new Pen(border, selected && !VisualDesign.HighContrast ? 1.5f : 1f)) g.DrawPath(pen, path);

                var preview = ThemePalette.For(styleKey, dark);
                float titleH = Math.Min(23f, lh * .34f);
                // Fit the frame to the image, including when the live preview stacks below the grid.
                float imageH = Math.Max(0f, Math.Min((lw - 10f) / PreviewAspect, lh - titleH - 7f));
                float imageW = imageH * PreviewAspect;
                var scene = new RectangleF((lw - imageW) / 2f, (lh - titleH + 3f - imageH) / 2f, imageW, imageH);
                if (scene.Width >= 26f && scene.Height >= 12f) DrawThumbnail(g, scene, preview);
                var title = new RectangleF(3, scene.Bottom, lw - 6f, titleH);
                if (ThemeTokens6.IsDonorOnly(styleKey) && lw >= 52f && titleH >= 16f) {
                    var badge = new RectangleF(lw - 28f, title.Y + (titleH - 16f) / 2f, 22f, 16f);
                    DrawAccessBadge(g, badge, hostPalette);
                    float right = badge.Left - 3f;
                    float textWidth = CompactRenderer.MeasureSingleLineWidth(g, styleName, 12f, selected) + 4f;
                    title.X = Math.Max(title.X, Math.Min(lw - right, right - textWidth));
                    title.Width = right - title.Left;
                }
                CompactRenderer.DrawLabel(g, styleName, title,
                    12f, selected, selected ? hostPalette.Foreground : ControlCenterTokens.SecondaryText(hostPalette, dark), StringAlignment.Center);
                if (Focused && ShowFocusCues) CompactRenderer.Outline(g, card, hostPalette.Accent, 1);
                }
            } finally { g.Restore(st); }
        }
    }

    internal sealed class ControlCenterSkinGalleryCard : Control {
        readonly SkinPluginEntry entry;
        readonly ThemePalette palette;
        readonly bool dark;
        readonly bool selected;
        readonly bool pluginRunning;
        readonly float dpi;
        readonly IList<SkinJsonLivePreviewRenderer.PreviewDeviceData> liveDevices;
        readonly bool lockedCollector;
        bool previewDark;
        string tierBadgeText;
        Color tierBadgeBg;
        Color tierBadgeFg;
        RectangleF tierBadgeRect;
        bool tierBadgeHovered;
        bool hovered;
        bool previewHovered;
        RectangleF previewBtnRect;
        object motionHandle;
        readonly SpringChannel hoverT = new SpringChannel(0f, SpringParams.Gentle);

        internal event EventHandler Chosen;
        internal event EventHandler PreviewRequested;
        internal event EventHandler TierBadgeClicked;

        internal ControlCenterSkinGalleryCard(
            SkinPluginEntry entry,
            ThemePalette palette,
            bool dark,
            bool selected,
            bool pluginRunning,
            float dpi = 1f,
            IList<SkinJsonLivePreviewRenderer.PreviewDeviceData> liveDevices = null,
            bool lockedCollector = false,
            bool? previewDarkOverride = null) {
            this.entry = entry;
            this.palette = palette;
            this.dark = dark;
            this.previewDark = previewDarkOverride.HasValue ? previewDarkOverride.Value : dark;
            this.selected = selected;
            this.pluginRunning = pluginRunning;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.liveDevices = liveDevices;
            this.lockedCollector = lockedCollector;
            TabStop = true;
            Cursor = NativeCursors.Hand;
            string baseAccName = entry.DisplayName ?? entry.FileName ?? "";
            AccessibleName = baseAccName + " " + (lockedCollector
                ? Localization.T("plugins.card.accessible_locked", "典藏桌面皮肤（可试看）")
                : Localization.T("plugins.card.accessible_skin", "桌面插件皮肤"));
            AccessibleRole = AccessibleRole.RadioButton;
            Name = "SkinGalleryCard_" + Path.GetFileNameWithoutExtension(entry.FileName ?? "skin");
            Height = ControlCenterTokens.Px(128, this.dpi);
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = palette.WindowBackground;
        }

        internal string SkinFileName { get { return entry.FileName; } }

        internal bool PreviewDarkTheme {
            get { return previewDark; }
            set {
                if (previewDark != value) {
                    previewDark = value;
                    Invalidate();
                }
            }
        }

        internal void SetTierBadge(string text, Color bgColor, Color fgColor) {
            tierBadgeText = text;
            tierBadgeBg = bgColor;
            tierBadgeFg = fgColor;
            if (!String.IsNullOrEmpty(text)) {
                string baseAccName = entry.DisplayName ?? entry.FileName ?? "";
                AccessibleName = baseAccName + " · " + text;
            }
            Invalidate();
        }

        void Activate() {
            if (lockedCollector) {
                RequestPreview();
                return;
            }
            if (Chosen != null) Chosen(this, EventArgs.Empty);
        }
        void RequestPreview() { if (PreviewRequested != null) PreviewRequested(this, EventArgs.Empty); }

        RectangleF ComputeThumbRect(float lh) {
            return new RectangleF(12f, 12f, 158f, Math.Max(68f, lh - 24f));
        }

        RectangleF ComputePreviewBtnRect(RectangleF thumbRect) {
            return new RectangleF(thumbRect.Right - 46f, thumbRect.Bottom - 26f, 40f, 20f);
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            float lh = Height / scale;
            var pt = new PointF(e.X / scale, e.Y / scale);
            var hit = ComputePreviewBtnRect(ComputeThumbRect(lh));
            previewBtnRect = hit;
            bool nextPrevHov = hovered && PreviewRequested != null && hit.Contains(pt);
            bool nextBadgeHov = hovered && !nextPrevHov && TierBadgeClicked != null && !tierBadgeRect.IsEmpty && tierBadgeRect.Contains(pt);
            if (nextPrevHov != previewHovered || nextBadgeHov != tierBadgeHovered) {
                previewHovered = nextPrevHov;
                tierBadgeHovered = nextBadgeHov;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseClick(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left) {
                float scale = ControlCenterTokens.ScaleFor(this, dpi);
                var pt = new PointF(e.X / scale, e.Y / scale);
                if (PreviewRequested != null && !previewBtnRect.IsEmpty && previewBtnRect.Contains(pt)) {
                    RequestPreview();
                    return;
                }
                if (TierBadgeClicked != null && !tierBadgeRect.IsEmpty && tierBadgeRect.Contains(pt)) {
                    TierBadgeClicked(this, EventArgs.Empty);
                    return;
                }
            }
            base.OnMouseClick(e);
        }

        protected override void OnClick(EventArgs e) {
            base.OnClick(e);
            var me = e as MouseEventArgs;
            if (me != null) {
                float scale = ControlCenterTokens.ScaleFor(this, dpi);
                var pt = new PointF(me.X / scale, me.Y / scale);
                if (PreviewRequested != null && !previewBtnRect.IsEmpty && previewBtnRect.Contains(pt)) return;
                if (TierBadgeClicked != null && !tierBadgeRect.IsEmpty && tierBadgeRect.Contains(pt)) return;
            }
            Activate();
        }

        bool MotionAllowed { get { return SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible; } }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool active = hoverT.Step(dt);
                Invalidate();
                if (!active) motionHandle = null;
                return active;
            });
        }

        protected override void OnMouseEnter(EventArgs e) {
            hovered = true;
            hoverT.SetTarget(1f, MotionAllowed);
            if (!hoverT.Settled) EnsureMotion();
            Invalidate();
            base.OnMouseEnter(e);
        }
        protected override void OnMouseLeave(EventArgs e) {
            hovered = false; previewHovered = false; tierBadgeHovered = false;
            hoverT.SetTarget(0f, MotionAllowed);
            if (!hoverT.Settled) EnsureMotion();
            Invalidate();
            base.OnMouseLeave(e);
        }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void Dispose(bool disposing) {
            if (disposing && motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
            base.Dispose(disposing);
        }
        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { e.Handled = true; Activate(); }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            ThemeSurfaceRenderer.PaintHost(g, this, palette);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Default;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;

                Color emerald = ThemePalette.LevelColorFor(palette.ThemeKey, 90, dark);
                Color accent = pluginRunning ? emerald : palette.Accent;
                float ht = VisualDesign.HighContrast ? 0f : Math.Max(0f, Math.Min(1f, hoverT.Value));
                Color hoverTint = palette.Interaction(false);
                Color? tint = ht > 0.01f ? Color.FromArgb((int)Math.Round(hoverTint.A * ht), hoverTint) : (Color?)null;
                if (selected) tint = Color.FromArgb((int)Math.Round((dark ? 20 : 12) + 12 * ht), accent);
                var card = ThemeSurfaceRenderer.DrawCard(g, new RectangleF(1.5f, 1.5f, lw - 3f, lh - 3f),
                    palette, prominent: true, selected: selected, accent: selected ? (Color?)accent : null, tint: tint);
                if (card.IsEmpty) return;
                if (VisualDesign.HighContrast && selected)
                    CompactRenderer.Fill(g, card, SystemColors.Highlight, ThemeSurfaceRenderer.CardRadius(palette));

                var thumbRect = ComputeThumbRect(lh);
                float thumbRadius = ThemeSurfaceRenderer.SearchRadius(palette);
                previewBtnRect = ComputePreviewBtnRect(thumbRect);
                bool showPreviewButton = (hovered || (Focused && ShowFocusCues)) && PreviewRequested != null;
                if (VisualDesign.HighContrast) {
                    Color ink = selected ? SystemColors.HighlightText : SystemColors.WindowText;
                    using (var p = VisualDesign.RoundRect(thumbRect.X, thumbRect.Y, thumbRect.Width, thumbRect.Height, thumbRadius))
                    using (var pen = new Pen(ink, 1f)) {
                        g.DrawPath(pen, p);
                    }
                    using (CompactRenderer.BeginControlTextSurface(g)) {
                        CompactRenderer.DrawLabel(g, "UI", thumbRect, 12f, true, ink, StringAlignment.Center);
                    }
                } else {
                    string previewWallpaper = previewDark ? "dark" : "light";
                    if (!SkinJsonLivePreviewRenderer.DrawCachedPreview(g, thumbRect, entry.FullPath, previewWallpaper, liveDevices, entry.FileName, thumbRadius, previewDark, scale)) {
                        Color fbTop = previewDark ? ThemePalette.Blend(palette.RaisedSurface, Color.Black, 34) : ThemePalette.Blend(palette.RaisedSurface, Color.White, 90);
                        Color fbBot = previewDark ? ThemePalette.Blend(palette.Card, Color.Black, 74) : ThemePalette.Blend(palette.RaisedSurface, palette.Border, 68);
                        using (var bg = new LinearGradientBrush(thumbRect, fbTop, fbBot, 135f)) {
                            using (var clip = VisualDesign.RoundRect(thumbRect.X, thumbRect.Y, thumbRect.Width, thumbRect.Height, thumbRadius)) {
                                g.FillPath(bg, clip);
                            }
                        }
                    }
                    using (var borderPath = VisualDesign.RoundRect(thumbRect.X, thumbRect.Y, thumbRect.Width, thumbRect.Height, thumbRadius))
                    using (var pen = new Pen(Color.FromArgb(dark ? 56 : 36, palette.Foreground), 1f)) {
                        g.DrawPath(pen, borderPath);
                    }
                    if (showPreviewButton) {
                        Color pFill = previewDark
                            ? Color.FromArgb(previewHovered ? 235 : 196, 15, 23, 42)
                            : Color.FromArgb(previewHovered ? 238 : 206, 24, 30, 42);
                        CompactRenderer.Fill(g, previewBtnRect, pFill, palette.ButtonRadius);
                        using (var pp = VisualDesign.RoundRect(previewBtnRect.X, previewBtnRect.Y, previewBtnRect.Width, previewBtnRect.Height, palette.ButtonRadius))
                        using (var ppen = new Pen(Color.FromArgb(previewHovered ? 170 : 95, 255, 255, 255), 0.8f)) {
                            g.DrawPath(ppen, pp);
                        }
                    }
                }

                float textX = thumbRect.Right + 14f;
                float textRight = lw - 12f;
                float textW = Math.Max(40f, textRight - textX);

                bool hasExplicitTierBadge = !String.IsNullOrEmpty(tierBadgeText);
                string badgeText = hasExplicitTierBadge
                    ? tierBadgeText
                    : (lockedCollector
                        ? Localization.T("plugins.badge.collector_preview", "典藏 · 试看")
                        : (selected
                            ? (pluginRunning ? Localization.T("plugins.badge.running", "运行中") : Localization.T("plugins.badge.selected", "已选用"))
                            : (entry.IsUserCustom ? Localization.T("plugins.badge.custom", "自定义") : null)));
                float badgeW = 0f;
                tierBadgeRect = RectangleF.Empty;
                using (CompactRenderer.BeginControlTextSurface(g)) {
                    if (showPreviewButton) {
                        string prevLbl = lockedCollector
                            ? Localization.T("plugins.btn.try_preview", "试看")
                            : Localization.T("plugins.btn.preview", "预览");
                        if (VisualDesign.HighContrast) ThemeSurfaceRenderer.DrawButton(g, previewBtnRect, palette);
                        CompactRenderer.DrawLabel(g, prevLbl, previewBtnRect, 10.5f, true, VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(248, 250, 252), StringAlignment.Center, StringTrimming.None);
                    }

                    if (!String.IsNullOrEmpty(badgeText)) {
                        bool showLiveDot = !hasExplicitTierBadge && !lockedCollector && selected && pluginRunning && !VisualDesign.HighContrast;
                        float measuredBadgeW = CompactRenderer.MeasureSingleLineWidth(g, badgeText, 10.5f, true);
                        float minBadgeW = showLiveDot ? 58f : 48f;
                        float padBadgeW = showLiveDot ? 24f : 16f;
                        float maxBadgeW = Math.Max(68f, textW - 44f);
                        badgeW = Math.Min(maxBadgeW, Math.Max(minBadgeW, (float)Math.Ceiling(measuredBadgeW + padBadgeW)));
                        var badgeRect = new RectangleF(textRight - badgeW, 13f, badgeW, 20f);
                        tierBadgeRect = badgeRect;

                        Color badgeBg, badgeFg;
                        Color? badgeBorder = null;
                        if (hasExplicitTierBadge) {
                            badgeBg = tierBadgeHovered && TierBadgeClicked != null
                                ? ThemePalette.Blend(tierBadgeBg, Color.White, 24)
                                : tierBadgeBg;
                            badgeFg = tierBadgeFg;
                            badgeBorder = Color.FromArgb(tierBadgeHovered ? 130 : 72, tierBadgeFg);
                        } else {
                            Color goldTone = dark ? Color.FromArgb(245, 196, 81) : Color.FromArgb(176, 114, 14);
                            badgeBg = lockedCollector
                                ? Color.FromArgb(dark ? 36 : 22, goldTone)
                                : (selected
                                    ? (pluginRunning
                                        ? Color.FromArgb(dark ? 42 : 26, emerald)
                                        : Color.FromArgb(dark ? 34 : 18, palette.Accent))
                                    : Color.FromArgb(dark ? 32 : 18, palette.Foreground));
                            badgeFg = lockedCollector
                                ? goldTone
                                : (selected
                                    ? (pluginRunning ? emerald : palette.Foreground)
                                    : ControlCenterTokens.SecondaryText(palette, dark));
                            if (selected || lockedCollector) {
                                badgeBorder = Color.FromArgb(dark ? 82 : 64, lockedCollector ? goldTone : (pluginRunning ? emerald : palette.Accent));
                            }
                        }
                        ControlCenterBadge.DrawPill(g, badgeRect, badgeText, badgeBg, badgeFg, 10.5f, true, badgeBorder, showLiveDot ? (Color?)emerald : null);
                    }

                    Color titleColor = VisualDesign.HighContrast && selected ? palette.SelectedForeground : palette.Foreground;
                    Color secColor = VisualDesign.HighContrast && selected ? palette.SelectedForeground : ControlCenterTokens.SecondaryText(palette, dark);
                    string title = String.IsNullOrWhiteSpace(entry.DisplayName) ? Path.GetFileNameWithoutExtension(entry.FileName ?? "") : entry.DisplayName;
                    float titleW = Math.Max(30f, textW - (badgeW > 0f ? badgeW + 8f : 0f));
                    CompactRenderer.DrawLabel(g, title, new RectangleF(textX, 12f, titleW, 22f), 13.5f, true, titleColor, StringAlignment.Near);

                    string tag = String.IsNullOrWhiteSpace(entry.Tag)
                        ? (entry.IsUserCustom ? Localization.T("plugins.tag.custom_json", "自定义 JSON") : Localization.T("plugins.tag.builtin", "内置皮肤"))
                        : entry.Tag;
                    float tagW = CompactRenderer.MeasureSingleLineWidth(g, tag, 11f, false);
                    float chipW = Math.Min(textW, Math.Max(48f, tagW + 12f));
                    var chipRect = new RectangleF(textX, 37f, chipW, 19f);
                    if (!VisualDesign.HighContrast) {
                        float radius = palette.Tokens.Metric(ThemeMetric.ChipRadius);
                        CompactRenderer.Fill(g, chipRect, Color.FromArgb(dark ? 20 : 12, palette.Foreground), radius);
                        using (var cp = VisualDesign.RoundRect(chipRect.X, chipRect.Y, chipRect.Width, chipRect.Height, radius))
                        using (var pen = new Pen(Color.FromArgb(dark ? 28 : 20, palette.Foreground), 0.8f)) {
                            g.DrawPath(pen, cp);
                        }
                    }
                    CompactRenderer.DrawLabel(g, tag, chipRect, 11f, false, secColor, StringAlignment.Center, StringTrimming.EllipsisCharacter);

                    string desc = String.IsNullOrWhiteSpace(entry.Description) ? entry.FileName : entry.Description;
                    CompactRenderer.DrawWrappedLabel(g, desc, new RectangleF(textX, 62f, textW, Math.Max(36f, lh - 72f)), 11.5f, secColor, StringTrimming.EllipsisWord);
                }

                if (Focused && ShowFocusCues) {
                    using (var path = VisualDesign.RoundRect(card.X, card.Y, card.Width, card.Height, ThemeSurfaceRenderer.CardRadius(palette)))
                    using (var pen = new Pen(VisualDesign.HighContrast && selected ? SystemColors.HighlightText : palette.Accent, 2f))
                        g.DrawPath(pen, path);
                }
            } finally { g.Restore(st); }
        }
    }

    internal sealed class ControlCenterLivePreview : Control {
        readonly TrayContext owner;
        readonly float dpi;
        ThemePalette palette;
        bool dark;

        internal ControlCenterLivePreview(TrayContext owner, ThemePalette palette, bool dark, float dpi = 1f) {
            this.owner = owner;
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            Size = ControlCenterTokens.Sz(300, 340, this.dpi);
            BackColor = palette.WindowBackground;
        }

        internal void ApplyTheme(ThemePalette next, bool isDark) {
            palette = next;
            dark = isDark;
            BackColor = palette.WindowBackground;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            ThemeSurfaceRenderer.PaintHost(g, this, palette);
            float dpiScale = ControlCenterTokens.ScaleFor(this, dpi);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Default;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            var layout = WirelessLayout.Build(owner, 0, Math.Max(220, (int)Math.Round(Height / dpiScale) - 24));
            var size = layout.Size;
            float availW = Math.Max(100f * dpiScale, Width - 18f * dpiScale);
            float availH = Math.Max(100f * dpiScale, Height - 18f * dpiScale);
            float scale = Math.Min(dpiScale, Math.Min(availW / Math.Max(1, size.Width), availH / Math.Max(1, size.Height)));
            float drawW = size.Width * scale;
            float drawH = size.Height * scale;
            float ox = Math.Max(8f * dpiScale, (Width - drawW) / 2f);
            float oy = 8f * dpiScale;
            float pad = 5f * dpiScale;
            var frame = new RectangleF(ox - pad, oy - pad, drawW + pad * 2f, drawH + pad * 2f);
            float radius = ThemeSurfaceRenderer.CardRadius(palette) * dpiScale;
            using (var edge = VisualDesign.RoundRect(frame.X, frame.Y, frame.Width, frame.Height, radius)) {
                if (VisualDesign.HighContrast) {
                    g.FillPath(SystemBrushes.Window, edge);
                    using (var pen = new Pen(SystemColors.WindowText, dpiScale)) g.DrawPath(pen, edge);
                } else if (ThemeSurfaceRenderer.Mica(palette)) {
                    var clipped = g.Save();
                    try {
                        g.SetClip(edge, CombineMode.Intersect);
                        ThemeSurfaceRenderer.DrawCanvas(g, frame, palette);
                    } finally { g.Restore(clipped); }
                } else {
                    using (var stage = new SolidBrush(palette.Tokens[ThemeColor.WellBackground])) g.FillPath(stage, edge);
                }
            }
            var state = g.Save();
            g.TranslateTransform(ox, oy);
            g.ScaleTransform(scale, scale);
            try {
                using (CompactRenderer.BeginControlTextSurface(g)) {
                    var pref = DeviceSettings.Current;
                    var fb = new PanelFeedback {
                        ActiveSupporterBadge = (pref != null && !pref.HideSupporterBadge) ? SupporterBadgeVerifier.ResolveActive(pref) : null
                    };
                    CompactRenderer.PaintWireless(g, owner, layout, dark, fb, 1f);
                }
            } catch (Exception) {
                CompactRenderer.DrawLabel(g, "实时预览暂不可用", new RectangleF(0, 0, size.Width, 40), 12f, false, ControlCenterTokens.SecondaryText(palette, dark), StringAlignment.Center);
            }
            g.Restore(state);
        }
    }

    internal sealed class ControlCenterPlacementPreview : Control {
        internal static readonly string[] BackdropPresetLabels = { "深色", "浅色", "彩色主题栏", "透明花纹" };

        readonly float dpi;
        ThemePalette palette;
        bool dark;
        int selectedMode;
        int backdropPreset;
        string trayIconStyle = "number";
        AudioBindings previewSettings;
        readonly MicroAnimationController previewAnim = new MicroAnimationController();
        object animMotionHandle;
        readonly System.Diagnostics.Stopwatch animClock = new System.Diagnostics.Stopwatch();
        double lastAnimMs;
        float lastSpotP;
        float lastEventT;
        int animCycleIndex;
        string activeAnimCaption;

        internal ControlCenterPlacementPreview(ThemePalette palette, bool dark, float dpi = 1f) {
            this.palette = palette;
            this.dark = dark;
            this.backdropPreset = dark ? 0 : 1;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.previewSettings = new AudioBindings();
            Size = ControlCenterTokens.Sz(600, 152, this.dpi);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = palette.Card;
            animClock.Start();
            SyncPreviewSlots(false);
        }

        internal int BackdropPreset { get { return backdropPreset; } }
        internal bool IsPreviewAnimating { get { return animMotionHandle != null; } }
        internal string ActiveAnimCaption { get { return activeAnimCaption; } }

        void StartPreviewMotion() {
            if (animMotionHandle != null || IsDisposed || Disposing) return;
            animMotionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                return StepPreviewAnimation(dt);
            });
        }

        void StopPreviewMotion() {
            if (animMotionHandle == null) return;
            var handle = animMotionHandle;
            animMotionHandle = null;
            SharedMotionDriver.Unsubscribe(handle);
        }

        internal void UpdatePreview(ThemePalette next, bool isDark, int mode, string iconStyle = null) {
            palette = next;
            dark = isDark;
            selectedMode = mode;
            if (!String.IsNullOrEmpty(iconStyle)) trayIconStyle = TrayConfiguration.NormalizeTrayIconStyle(iconStyle);
            BackColor = palette.Card;
            Invalidate();
        }

        internal void UpdateLiveState(ThemePalette next, bool isDark, int mode, AudioBindings settings, string trayStyleOverride = null) {
            palette = next;
            dark = isDark;
            selectedMode = mode;
            previewSettings = settings != null ? settings.Clone() : new AudioBindings();
            if (!String.IsNullOrEmpty(trayStyleOverride)) {
                trayIconStyle = TrayConfiguration.NormalizeTrayIconStyle(trayStyleOverride);
            } else {
                trayIconStyle = TrayConfiguration.NormalizeTrayIconStyle(previewSettings.TrayIconStyle);
            }
            BackColor = palette.Card;
            if (animMotionHandle == null) {
                SyncPreviewSlots(false);
            }
            Invalidate();
        }

        internal void SetBackdropPreset(int preset) {
            int clamped = Math.Max(0, Math.Min(3, preset));
            if (backdropPreset == clamped) return;
            backdropPreset = clamped;
            Invalidate();
        }

        internal string TriggerNextPreviewAnimation() {
            var pref = previewSettings ?? new AudioBindings();
            var tb = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
            string style = MicroAnimationEngine.NormalizeStyle(pref.TaskbarOverlayStyle);
            string layoutMode = TaskbarOverlaySettings.NormalizeLayoutMode(tb.LayoutMode);
            double nowMs = animClock.Elapsed.TotalMilliseconds;
            int maxDev = Math.Max(1, Math.Min(TaskbarOverlaySettings.MaxAllowedDevices, tb.MaxDevices));
            int step = animCycleIndex % 5;
            animCycleIndex++;

            if (step == 0) {
                var baseItems = BuildSampleTaskbarItems(maxDev, true, false, 65);
                previewAnim.ResetImmediate(baseItems, style, tb.ShowIcons, layoutMode);
                var chargeItems = BuildSampleTaskbarItems(maxDev, true, true, 65);
                previewAnim.SyncItems(chargeItems, style, tb.ShowIcons, true, nowMs, null, layoutMode);
                activeAnimCaption = "演示 · 插入充电";
            } else if (step == 1) {
                int pairCount = Math.Max(2, maxDev);
                var twoItems = BuildSampleTaskbarItems(pairCount, true, false, 88);
                previewAnim.ResetImmediate(twoItems, style, tb.ShowIcons, layoutMode);
                var oneItem = BuildSampleTaskbarItems(pairCount, false, false, 88);
                previewAnim.SyncItems(oneItem, style, tb.ShowIcons, true, nowMs, null, layoutMode);
                activeAnimCaption = "演示 · 设备断开收起";
            } else if (step == 2) {
                int pairCount = Math.Max(2, maxDev);
                var oneItem = BuildSampleTaskbarItems(pairCount, false, false, 88);
                previewAnim.ResetImmediate(oneItem, style, tb.ShowIcons, layoutMode);
                var twoItems = BuildSampleTaskbarItems(pairCount, true, false, 88);
                previewAnim.SyncItems(twoItems, style, tb.ShowIcons, true, nowMs, null, layoutMode);
                activeAnimCaption = "演示 · 外设重新连接";
            } else if (step == 3) {
                var items = BuildSampleTaskbarItems(maxDev, true, false, 92);
                previewAnim.ResetImmediate(items, style, tb.ShowIcons, layoutMode);
                previewAnim.TriggerEvent(MicroAnimEventType.FirstAdapt, "demo_mouse", nowMs);
                activeAnimCaption = "演示 · 新设备首次适配";
            } else {
                var chargingItems = BuildSampleTaskbarItems(maxDev, true, true, 99);
                previewAnim.ResetImmediate(chargingItems, style, tb.ShowIcons, layoutMode);
                var fullItems = BuildSampleTaskbarItems(maxDev, true, true, 100);
                previewAnim.SyncItems(fullItems, style, tb.ShowIcons, true, nowMs, null, layoutMode);
                activeAnimCaption = "演示 · 电量已充满";
            }

            lastAnimMs = nowMs;
            lastSpotP = 0f;
            lastEventT = 0f;
            if (IsHandleCreated && !IsDisposed) {
                StartPreviewMotion();
            } else {
                // Allow headless unit tests to advance a frame without a message loop.
                previewAnim.Step(0.016f, nowMs + 16.0, style, tb.ShowIcons, out lastSpotP, out lastEventT, layoutMode);
            }
            Invalidate();
            return activeAnimCaption;
        }

        void SyncPreviewSlots(bool animate) {
            var pref = previewSettings ?? new AudioBindings();
            var tb = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
            int maxDev = Math.Max(1, Math.Min(TaskbarOverlaySettings.MaxAllowedDevices, tb.MaxDevices));
            var items = BuildSampleTaskbarItems(maxDev, true, false, 100, !tb.HideOfflineDevices);
            string style = MicroAnimationEngine.NormalizeStyle(pref.TaskbarOverlayStyle);
            string layoutMode = TaskbarOverlaySettings.NormalizeLayoutMode(tb.LayoutMode);
            if (animate) {
                previewAnim.SyncItems(items, style, tb.ShowIcons, true, animClock.Elapsed.TotalMilliseconds, null, layoutMode);
            } else {
                previewAnim.ResetImmediate(items, style, tb.ShowIcons, layoutMode);
                lastSpotP = 0f;
                lastEventT = 0f;
            }
        }

        bool StepPreviewAnimation(float driverDt) {
            if (IsDisposed || Disposing) {
                animMotionHandle = null;
                return false;
            }
            var pref = previewSettings ?? new AudioBindings();
            var tb = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
            string style = MicroAnimationEngine.NormalizeStyle(pref.TaskbarOverlayStyle);
            string layoutMode = TaskbarOverlaySettings.NormalizeLayoutMode(tb.LayoutMode);
            double nowMs = animClock.Elapsed.TotalMilliseconds;
            float dt = (float)((nowMs - lastAnimMs) / 1000.0);
            if (dt <= 0f || Single.IsNaN(dt) || Single.IsInfinity(dt)) dt = driverDt;
            lastAnimMs = nowMs;
            previewAnim.Step(dt, nowMs, style, tb.ShowIcons, out lastSpotP, out lastEventT, layoutMode);
            bool keep = previewAnim.IsAnimating;
            if (!keep) {
                animMotionHandle = null;
                activeAnimCaption = null;
                lastSpotP = 0f;
                lastEventT = 0f;
            }
            Invalidate();
            return keep;
        }

        static List<TaskbarOverlayRenderer.Item> BuildSampleTaskbarItems(int maxDevices, bool includeSecond, bool firstCharging, int firstPercent, bool showSleepingSample = false) {
            var all = new[] {
                new TaskbarOverlayRenderer.Item { Id = "demo_mouse", Name = "ATK A9 Air+", Kind = "mouse", Percent = firstPercent, Fresh = true, Charging = firstCharging, Low = firstPercent <= 20 },
                new TaskbarOverlayRenderer.Item { Id = "demo_headset", Name = "Cloud III", Kind = "headset", Percent = 39, Fresh = !showSleepingSample, Charging = false, Low = false },
                new TaskbarOverlayRenderer.Item { Id = "demo_kb", Name = "NuPhy Air75", Kind = "keyboard", Percent = 72, Fresh = true, Charging = false, Low = false },
                new TaskbarOverlayRenderer.Item { Id = "demo_pad", Name = "Switch Pro", Kind = "gamepad", Percent = 84, Fresh = true, Charging = false, Low = false },
                new TaskbarOverlayRenderer.Item { Id = "demo_m2", Name = "GPW4", Kind = "mouse", Percent = 61, Fresh = true, Charging = false, Low = false },
                new TaskbarOverlayRenderer.Item { Id = "demo_h2", Name = "G735", Kind = "headset", Percent = 18, Fresh = true, Charging = false, Low = true }
            };
            var list = new List<TaskbarOverlayRenderer.Item>();
            int limit = Math.Max(1, Math.Min(all.Length, maxDevices));
            for (int i = 0; i < limit; i++) {
                if (!includeSecond && i == 1) continue;
                list.Add(all[i]);
            }
            return list;
        }

        static List<DesktopWidgetEntry> BuildSampleWidgetEntries(int maxDevices, bool firstCharging) {
            var all = new[] {
                new DesktopWidgetEntry { Id = "demo_mouse", Name = "ATK A9 Air+", Kind = "mouse", Percent = firstCharging ? 65 : 100, Fresh = true, Charging = firstCharging, Low = false },
                new DesktopWidgetEntry { Id = "demo_headset", Name = "Cloud III", Kind = "headset", Percent = 39, Fresh = true, Charging = false, Low = false },
                new DesktopWidgetEntry { Id = "demo_kb", Name = "NuPhy Air75", Kind = "keyboard", Percent = 72, Fresh = true, Charging = false, Low = false },
                new DesktopWidgetEntry { Id = "demo_pad", Name = "Switch Pro", Kind = "gamepad", Percent = 84, Fresh = true, Charging = false, Low = false },
                new DesktopWidgetEntry { Id = "demo_m2", Name = "GPW4", Kind = "mouse", Percent = 61, Fresh = true, Charging = false, Low = false },
                new DesktopWidgetEntry { Id = "demo_h2", Name = "G735", Kind = "headset", Percent = 18, Fresh = true, Charging = false, Low = true }
            };
            int limit = Math.Max(1, Math.Min(all.Length, maxDevices));
            var list = new List<DesktopWidgetEntry>(limit);
            for (int i = 0; i < limit; i++) list.Add(all[i]);
            return list;
        }

        internal static BackdropSample SimulatedWallpaperSample(int preset) {
            if (preset == 1) {
                return new BackdropSample {
                    AverageColor = Color.FromArgb(255, 212, 224, 238),
                    RelativeLuminance = 0.74,
                    SpatialVariance = 0.004,
                    IsDarkBackdrop = false,
                    IsHighVariance = false,
                    FromScreenSample = true
                };
            }
            if (preset == 2) {
                return new BackdropSample {
                    AverageColor = Color.FromArgb(255, 22, 62, 114),
                    RelativeLuminance = 0.052,
                    SpatialVariance = 0.006,
                    IsDarkBackdrop = true,
                    IsHighVariance = false,
                    FromScreenSample = true,
                    AccentColorized = true
                };
            }
            if (preset == 3) {
                return new BackdropSample {
                    AverageColor = Color.FromArgb(255, 118, 128, 142),
                    RelativeLuminance = 0.24,
                    SpatialVariance = 0.088,
                    IsDarkBackdrop = true,
                    IsHighVariance = true,
                    FromScreenSample = true
                };
            }
            return new BackdropSample {
                AverageColor = Color.FromArgb(255, 28, 34, 44),
                RelativeLuminance = 0.018,
                SpatialVariance = 0.003,
                IsDarkBackdrop = true,
                IsHighVariance = false,
                FromScreenSample = true
            };
        }

        internal static BackdropSample SimulatedTaskbarSample(int preset) {
            if (preset == 1) {
                return new BackdropSample {
                    AverageColor = Color.FromArgb(255, 242, 244, 248),
                    RelativeLuminance = 0.90,
                    SpatialVariance = 0.001,
                    IsDarkBackdrop = false,
                    IsHighVariance = false,
                    FromScreenSample = true
                };
            }
            if (preset == 2) {
                return new BackdropSample {
                    AverageColor = Color.FromArgb(255, 16, 76, 138),
                    RelativeLuminance = 0.068,
                    SpatialVariance = 0.002,
                    IsDarkBackdrop = true,
                    IsHighVariance = false,
                    FromScreenSample = true,
                    AccentColorized = true
                };
            }
            if (preset == 3) {
                return new BackdropSample {
                    AverageColor = Color.FromArgb(255, 108, 118, 132),
                    RelativeLuminance = 0.21,
                    SpatialVariance = 0.072,
                    IsDarkBackdrop = true,
                    IsHighVariance = true,
                    FromScreenSample = true
                };
            }
            return new BackdropSample {
                AverageColor = Color.FromArgb(255, 24, 26, 30),
                RelativeLuminance = 0.012,
                SpatialVariance = 0.001,
                IsDarkBackdrop = true,
                IsHighVariance = false,
                FromScreenSample = true
            };
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            ThemeSurfaceRenderer.PaintHost(g, this, palette);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Default;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 40f || lh <= 56f) return;
                // Keep the miniature desktop (including the bottom taskbar) inside the material's face.
                var face = ThemeSurfaceRenderer.DrawCard(g, new RectangleF(1.5f, 1.5f, lw - 3f, lh - 3f), palette);
                float inset = VisualDesign.HighContrast || palette.HasCardBorder ? 1f : 1.5f;
                g.TranslateTransform(face.X + inset, face.Y + inset);
                lw = face.Width - 2f * inset;
                lh = face.Height - 2f * inset;
                var box = new RectangleF(0, 0, lw, lh);
                var pref = previewSettings ?? new AudioBindings();
                var wallSample = SimulatedWallpaperSample(backdropPreset);
                var tbSample = SimulatedTaskbarSample(backdropPreset);
                bool tbIsDark = tbSample.IsDarkBackdrop;

                using (var clip = VisualDesign.RoundRect(box.X, box.Y, box.Width, box.Height, ThemeSurfaceRenderer.CardRadius(palette) - inset)) {
                    var state = g.Save();
                    g.SetClip(clip, CombineMode.Intersect);

                    // 1. Simulated wallpaper matching the chosen preset
                    if (VisualDesign.HighContrast) {
                        g.FillRectangle(SystemBrushes.Window, box);
                    } else if (backdropPreset == 1) {
                        using (var bg = new LinearGradientBrush(box, Color.FromArgb(228, 236, 246), Color.FromArgb(196, 212, 230), 145f)) g.FillRectangle(bg, box);
                    } else if (backdropPreset == 2) {
                        using (var bg = new LinearGradientBrush(box, Color.FromArgb(26, 68, 124), Color.FromArgb(14, 34, 68), 145f)) g.FillRectangle(bg, box);
                    } else if (backdropPreset == 3) {
                        using (var bg = new LinearGradientBrush(box, Color.FromArgb(34, 42, 58), Color.FromArgb(218, 224, 234), 25f)) g.FillRectangle(bg, box);
                        // High-variance geometric stripes so scrim / contrast behavior is unmistakably visible
                        for (int sx = -20; sx < (int)lw + 40; sx += 26) {
                            using (var stripe = new SolidBrush(Color.FromArgb(82, (sx / 26) % 2 == 0 ? Color.FromArgb(250, 250, 252) : Color.FromArgb(22, 26, 36)))) {
                                g.FillPolygon(stripe, new[] {
                                    new PointF(sx, 0f),
                                    new PointF(sx + 13f, 0f),
                                    new PointF(sx - 24f, lh),
                                    new PointF(sx - 37f, lh)
                                });
                            }
                        }
                    } else {
                        using (var bg = new LinearGradientBrush(box, Color.FromArgb(38, 46, 60), Color.FromArgb(20, 24, 32), 145f)) g.FillRectangle(bg, box);
                    }

                    // 2. Desktop widget live preview (Tab 1)
                    if (selectedMode == 1) {
                        var dwCfg = pref.DesktopWidget != null ? pref.DesktopWidget.Clone() : new DesktopWidgetSettings();
                        bool demoCharging = animMotionHandle != null && previewAnim.ActiveEvent == MicroAnimEventType.Charge;
                        var entries = BuildSampleWidgetEntries(dwCfg.MaxDevices, demoCharging);
                        string edge = DesktopWidgetGeometry.NormalizeEdge(dwCfg.DockEdge);
                        Size collapsed = DesktopWidgetGeometry.CollapsedLogicalSize(dwCfg.Style, entries.Count, false, "none", false, dwCfg.HiddenStyle);
                        float desktopH = Math.Max(16f, lh - 40f);
                        float maxW = Math.Max(40f, lw - 32f);
                        float fitScale = collapsed.Width > maxW ? Math.Max(0.1f, maxW / collapsed.Width) : 1f;
                        float drawW = collapsed.Width * fitScale;
                        float drawH = collapsed.Height * fitScale;
                        float wx = lw - drawW - 22f;
                        float wy = Math.Max(12f, (desktopH - drawH) * 0.45f);
                        if (edge == "left") { wx = 12f; }
                        else if (edge == "right") { wx = lw - drawW - 12f; }
                        else if (edge == "top") { wx = (lw - drawW) * 0.5f; wy = 10f; }
                        else if (edge == "bottom") { wx = (lw - drawW) * 0.5f; wy = Math.Max(10f, desktopH - drawH - 8f); }

                        bool previewWidgetDark = String.Equals(pref.Theme, "dark", StringComparison.OrdinalIgnoreCase)
                            ? true
                            : (String.Equals(pref.Theme, "light", StringComparison.OrdinalIgnoreCase) ? false : wallSample.IsDarkBackdrop);
                        var dwPal = ThemePalette.Current(previewWidgetDark);
                        var dwState = g.Save();
                        g.TranslateTransform(wx, wy);
                        if (fitScale < 0.999f) g.ScaleTransform(fitScale, fitScale);
                        DesktopWidgetRenderer.Paint(
                            g,
                            new SizeF(collapsed.Width, collapsed.Height),
                            entries,
                            dwPal,
                            previewWidgetDark,
                            dwCfg,
                            false,
                            false,
                            false,
                            null,
                            DesktopWidgetExpandedHit.Empty,
                            false,
                            wallSample,
                            pref.BatterySemanticColorMode);
                        g.Restore(dwState);

                        // Also show edge-hidden handle preview when AutoHideOnEdge is active
                        if (dwCfg.AutoHideOnEdge) {
                            string previewEdge = edge == "none" ? "right" : edge;
                            Size hiddenSz = DesktopWidgetGeometry.CollapsedLogicalSize(dwCfg.Style, entries.Count, false, previewEdge, true, dwCfg.HiddenStyle);
                            float hx = previewEdge == "left" ? 0f : (previewEdge == "right" ? lw - hiddenSz.Width : (lw - hiddenSz.Width) * 0.5f);
                            float hy = previewEdge == "top" ? 0f : (previewEdge == "bottom" ? desktopH - hiddenSz.Height : Math.Max(10f, (desktopH - hiddenSz.Height) * 0.5f));
                            var hiddenCfg = dwCfg.Clone();
                            hiddenCfg.DockEdge = previewEdge;
                            var hsState = g.Save();
                            g.TranslateTransform(hx, hy);
                            DesktopWidgetRenderer.Paint(
                                g,
                                new SizeF(hiddenSz.Width, hiddenSz.Height),
                                entries,
                                dwPal,
                                previewWidgetDark,
                                hiddenCfg,
                                false,
                                false,
                                true,
                                null,
                                DesktopWidgetExpandedHit.Empty,
                                false,
                                wallSample,
                                pref.BatterySemanticColorMode);
                            g.Restore(hsState);
                        }
                    }

                    // 3. Simulated taskbar strip
                    var tb = new RectangleF(0, lh - 40, lw, 40);
                    Color tbFill = VisualDesign.HighContrast ? SystemColors.Control : backdropPreset == 3
                        ? Color.FromArgb(148, 28, 32, 42)
                        : Color.FromArgb(242, tbSample.AverageColor.R, tbSample.AverageColor.G, tbSample.AverageColor.B);
                    using (var tbBrush = new SolidBrush(tbFill)) g.FillRectangle(tbBrush, tb);
                    using (var topLine = new Pen(VisualDesign.HighContrast ? SystemColors.ControlText : Color.FromArgb(tbIsDark ? 34 : 24, tbIsDark ? Color.White : Color.Black), 1f)) {
                        g.DrawLine(topLine, 0, lh - 40, lw, lh - 40);
                    }
                    float cx = Math.Min(lw * 0.36f, lw / 2f - 62f);
                    Color taskIcon = VisualDesign.HighContrast ? SystemColors.ControlText : Color.FromArgb(tbIsDark ? 48 : 34, tbIsDark ? Color.White : Color.Black);
                    for (int i = 0; i < 4; i++) {
                        CompactRenderer.Fill(g, new RectangleF(cx + i * 22f, lh - 28f, 16f, 16f), taskIcon, 4f);
                    }
                    Color tbFg = VisualDesign.HighContrast ? SystemColors.ControlText : tbIsDark ? Color.FromArgb(238, 240, 244) : Color.FromArgb(28, 32, 38);
                    CompactRenderer.DrawLabel(g, "11:58\n2026/12/03", new RectangleF(lw - 78, lh - 38, 68, 36), 10f, false, tbFg, StringAlignment.Far);

                    // 4. Taskbar overlay live preview (Tab 2)
                    if (selectedMode == 2) {
                        var tbCfg = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
                        string style = MicroAnimationEngine.NormalizeStyle(pref.TaskbarOverlayStyle);
                        string layoutMode = TaskbarOverlaySettings.NormalizeLayoutMode(tbCfg.LayoutMode);
                        string semMode = MicroAnimationEngine.NormalizeSemanticMode(pref.BatterySemanticColorMode);
                        string surfaceMode = BackdropColorSampler.NormalizeSurfaceMode(tbCfg.SurfaceMode);
                        float pillW = Math.Max(layoutMode == "stacked" ? 48f : 74f, previewAnim.CurrentPillWidth);
                        float maxAvailW = Math.Max(90f, lw - 102f);
                        bool isLarge = String.Equals(TaskbarOverlaySettings.NormalizeScaleMode(tbCfg.ScaleMode), "large", StringComparison.Ordinal);
                        float desiredScale = isLarge ? 1.18f : 1f;
                        float pillScale = Math.Min(desiredScale, maxAvailW / pillW);
                        float scaledW = pillW * pillScale;
                        float pillH = layoutMode == "stacked" ? 30f : 28f;
                        float pillX = lw - 86f - scaledW;
                        float pillY = lh - 20f - (pillH * pillScale) * 0.5f;

                        var pState = g.Save();
                        g.TranslateTransform(pillX, pillY);
                        if (Math.Abs(pillScale - 1f) > 0.001f) g.ScaleTransform(pillScale, pillScale);
                        previewAnim.PaintHorizontalTaskbarPill(
                            g,
                            new RectangleF(0f, 0f, pillW, pillH),
                            style,
                            semMode,
                            tbCfg.ShowIcons,
                            tbSample,
                            surfaceMode,
                            tbCfg.OpacityPercent,
                            animClock.Elapsed.TotalMilliseconds,
                            lastSpotP,
                            lastEventT,
                            tbCfg.CustomBackgroundColor,
                            tbCfg.CustomTextColor,
                            layoutMode,
                            TaskbarOverlaySettings.NormalizeEarbudsDisplayMode(tbCfg.EarbudsDisplayMode),
                            TaskbarOverlaySettings.NormalizeOfflineDisplayMode(tbCfg.OfflineDisplayMode));
                        g.Restore(pState);
                    } else if (selectedMode == 0) {
                        // 5. Tray icon live preview (Tab 0) adapting to simulated taskbar backdrop
                        string style = TrayConfiguration.NormalizeTrayIconStyle(trayIconStyle);
                        if (style == "badge") {
                            var badge = new RectangleF(lw - 114, lh - 30, 22, 20);
                            CompactRenderer.Fill(g, badge, TrayGlyph.BadgeFill(85, false), 5f);
                            CompactRenderer.DrawLabel(g, "85", badge, 11f, true, Color.White, StringAlignment.Center);
                        } else if (style == "minimal") {
                            var rect = new RectangleF(lw - 116, lh - 30, 26, 20);
                            CompactRenderer.DrawLabel(g, "85", rect, 12.5f, true, TrayGlyph.LevelColor(85, tbIsDark), StringAlignment.Center);
                        } else if (style == "device_number") {
                            var iconBox = new RectangleF(lw - 111, lh - 34, 14, 10);
                            CompactRenderer.DrawSymbol(g, "mouse", iconBox, tbFg);
                            var pill = new RectangleF(lw - 115, lh - 22, 22, 13);
                            CompactRenderer.Fill(g, pill, TrayGlyph.BadgeFill(85, false), 3.5f);
                            CompactRenderer.DrawLabel(g, "85", pill, 9.5f, true, Color.White, StringAlignment.Center);
                        } else if (style == "device") {
                            var iconBox = new RectangleF(lw - 113, lh - 31, 18, 13);
                            CompactRenderer.DrawSymbol(g, "mouse", iconBox, tbFg);
                            var track = new RectangleF(lw - 114, lh - 15, 20, 4);
                            CompactRenderer.Fill(g, track, Color.FromArgb(90, TrayGlyph.LevelColor(null, tbIsDark)), 1.5f);
                            CompactRenderer.Fill(g, new RectangleF(track.X, track.Y, track.Width * 0.85f, track.Height), TrayGlyph.LevelColor(85, tbIsDark), 1.5f);
                        } else {
                            var circle = new RectangleF(lw - 114, lh - 30, 20, 20);
                            using (var fill = new SolidBrush(TrayGlyph.NumberFill(85, false))) g.FillEllipse(fill, circle);
                            CompactRenderer.DrawLabel(g, "85", circle, 10.5f, true, Color.FromArgb(12, 17, 21), StringAlignment.Center);
                        }
                    }

                    // 6. Subtle top-left live caption badge during animation demo
                    if (!String.IsNullOrEmpty(activeAnimCaption)) {
                        var capRect = new RectangleF(10f, 10f, 142f, 22f);
                        float radius = ThemeSurfaceRenderer.SearchRadius(palette);
                        CompactRenderer.Fill(g, capRect, palette.Selected, radius);
                        using (var cPen = new Pen(palette.SelectedForeground, 1f))
                        using (var cPath = VisualDesign.RoundRect(capRect.X, capRect.Y, capRect.Width, capRect.Height, radius)) g.DrawPath(cPen, cPath);
                        CompactRenderer.DrawLabel(g, activeAnimCaption, capRect, 10.5f, true, palette.SelectedForeground, StringAlignment.Center);
                    }

                    g.Restore(state);
                }
            } finally { g.Restore(st); }
        }

        protected override void OnVisibleChanged(EventArgs e) {
            base.OnVisibleChanged(e);
            if (!Visible) {
                StopPreviewMotion();
            }
        }

        protected override void OnHandleDestroyed(EventArgs e) {
            StopPreviewMotion();
            base.OnHandleDestroyed(e);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                StopPreviewMotion();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class ControlCenterSegments : Control {
        // Remembers last thumb rect per segment group signature so even controls recreated
        // by RebuildCurrentPage() glide smoothly from the previous selection to the new one.
        static readonly Dictionary<string, RectangleF> LastThumbBySignature = new Dictionary<string, RectangleF>(StringComparer.Ordinal);
        readonly string[] labels, icons;
        readonly string signature;
        int selectedIndex;
        readonly Action<int> onSelect;
        readonly ThemePalette palette;
        Font font, boldFont;
        float dpi;
        readonly RectangleF[] rects;
        readonly float[] naturalWidths;
        int naturalTotalWidth;
        readonly SpringChannel thumbX = new SpringChannel(0f, SpringParams.Smooth);
        readonly SpringChannel thumbW = new SpringChannel(0f, SpringParams.Smooth);
        readonly SpringChannel[] hoverT;
        float layoutScale;
        bool thumbSeeded;
        object motionHandle;
        int hovered = -1;

        internal ControlCenterSegments(string[] labels, int selectedIndex, Action<int> onSelect, ThemePalette palette, Font font, Font boldFont, float dpi = 1f, string[] icons = null) {
            this.labels = labels ?? new string[0];
            this.icons = icons != null && icons.Length == this.labels.Length ? icons : null;
            this.signature = String.Join("|", this.labels);
            this.selectedIndex = selectedIndex;
            this.onSelect = onSelect;
            this.palette = palette;
            this.font = font;
            this.boldFont = boldFont;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.rects = new RectangleF[this.labels.Length];
            this.naturalWidths = new float[this.labels.Length];
            this.hoverT = new SpringChannel[this.labels.Length];
            for (int i = 0; i < this.hoverT.Length; i++) {
                this.hoverT[i] = new SpringChannel(0f, SpringParams.Gentle);
            }
            TabStop = true;
            AccessibleRole = AccessibleRole.Grouping;
            AccessibleName = this.labels.Length > 0 ? String.Join(" / ", this.labels) : "";
            Cursor = NativeCursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = palette.Card;

            MeasureAndResize();
            SeedThumbFromHistory();
        }

        void MeasureAndResize() {
            int h = ControlCenterTokens.Px(VisualDesign.LargeFont ? 34 : ControlCenterTokens.ButtonHeight, this.dpi);
            float sum = 3f;
            for (int i = 0; i < this.labels.Length; i++) {
                var sz = TextRenderer.MeasureText(this.labels[i] ?? "", this.boldFont, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                naturalWidths[i] = Math.Max(46f, sz.Width / this.dpi + (icons == null ? 22f : 43f));
                sum += naturalWidths[i] + 2f;
            }
            naturalTotalWidth = ControlCenterTokens.Px((int)Math.Ceiling(sum + 2f), this.dpi);
            Size = new Size(naturalTotalWidth, h);
            LayoutSegments(SegmentScale());
        }

        internal void SetFontAndScale(Font nextFont, Font nextBoldFont, float nextDpi) {
            if (nextFont != null) font = nextFont;
            if (nextBoldFont != null) boldFont = nextBoldFont;
            dpi = ControlCenterTokens.ScaleFor(null, nextDpi);
            MeasureAndResize();
            if (selectedIndex >= 0 && selectedIndex < rects.Length) {
                thumbX.Snap(rects[selectedIndex].X);
                thumbW.Snap(rects[selectedIndex].Width);
                thumbSeeded = true;
            }
            Invalidate();
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool a1 = thumbX.Step(dt);
                bool a2 = thumbW.Step(dt);
                bool hoverMoving = false;
                for (int i = 0; i < hoverT.Length; i++) {
                    if (hoverT[i].Step(dt)) hoverMoving = true;
                }
                Invalidate();
                bool keep = a1 || a2 || hoverMoving;
                if (!keep) motionHandle = null;
                return keep;
            });
        }

        static float Clamp01(float value) {
            return Single.IsNaN(value) ? 0f : (value < 0f ? 0f : (value > 1f ? 1f : value));
        }

        internal float HoverProgressForTest(int index) {
            if (index < 0 || index >= hoverT.Length) return 0f;
            return Clamp01(hoverT[index].Value);
        }

        // Hover pill and ink ease on the shared driver only for a live handle; reduced
        // motion, high contrast and standalone handles snap to the discrete state.
        void SyncHoverTargets() {
            if (IsDisposed || Disposing) return;
            bool animate = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            bool moving = false;
            for (int i = 0; i < hoverT.Length; i++) {
                hoverT[i].SetTarget(Enabled && i == hovered ? 1f : 0f, animate);
                if (!hoverT[i].Settled) moving = true;
            }
            if (moving) EnsureMotion();
            Invalidate();
        }

        void RememberCurrentThumb() {
            if (selectedIndex < 0 || selectedIndex >= rects.Length) return;
            if (LastThumbBySignature.Count > 64) LastThumbBySignature.Clear();
            LastThumbBySignature[signature] = rects[selectedIndex];
        }

        void SeedThumbFromHistory() {
            if (selectedIndex < 0 || selectedIndex >= rects.Length) return;
            var cur = rects[selectedIndex];
            RectangleF prev;
            if (SharedMotionDriver.MotionEnabled && LastThumbBySignature.TryGetValue(signature, out prev) &&
                (Math.Abs(prev.X - cur.X) > 1f || Math.Abs(prev.Width - cur.Width) > 1f)) {
                thumbX.Snap(prev.X);
                thumbW.Snap(prev.Width);
                thumbX.SetTarget(cur.X, true);
                thumbW.SetTarget(cur.Width, true);
                thumbSeeded = true;
                RememberCurrentThumb();
                EnsureMotion();
            } else {
                thumbX.Snap(cur.X);
                thumbW.Snap(cur.Width);
                thumbSeeded = true;
                RememberCurrentThumb();
            }
        }

        internal int SelectedIndex { get { return selectedIndex; } }

        internal void SetSelectedIndex(int idx) {
            if (selectedIndex == idx) return;
            RememberCurrentThumb();
            selectedIndex = idx;
            if (selectedIndex >= 0 && selectedIndex < rects.Length) {
                var target = rects[selectedIndex];
                bool animate = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
                if (!thumbSeeded || !animate) {
                    thumbX.Snap(target.X);
                    thumbW.Snap(target.Width);
                    thumbSeeded = true;
                } else {
                    thumbX.SetTarget(target.X, true);
                    thumbW.SetTarget(target.Width, true);
                    if (!thumbX.Settled || !thumbW.Settled) EnsureMotion();
                }
                RememberCurrentThumb();
            }
            Invalidate();
        }

        internal int NaturalWidth { get { return naturalTotalWidth; } }

        internal void FitMaxWidth(int maxWidth) {
            float scale = EnsureSegmentScale();
            int minAllowed = Math.Min(naturalTotalWidth, ControlCenterTokens.Px(88, scale));
            int target = Math.Max(minAllowed, Math.Min(naturalTotalWidth, maxWidth));
            if (Width != target) {
                Width = target;
                LayoutSegments(SegmentScale());
                if (selectedIndex >= 0 && selectedIndex < rects.Length && thumbX.Settled && thumbW.Settled) {
                    thumbX.Snap(rects[selectedIndex].X);
                    thumbW.Snap(rects[selectedIndex].Width);
                }
                Invalidate();
            }
        }

        float SegmentScale() {
            var host = FindForm();
            return host != null && host.IsHandleCreated ? ControlCenterTokens.ScaleFor(this, dpi) : dpi;
        }

        float EnsureSegmentScale() {
            float scale = SegmentScale();
            if (layoutScale != scale) LayoutSegments(scale);
            return scale;
        }

        void LayoutSegments(float scale) {
            if (layoutScale != scale) thumbSeeded = false;
            layoutScale = scale;
            if (labels.Length == 0) return;
            float lw = Width / scale, lh = Height / scale;
            if (lw <= 6f || lh <= 6f) {
                for (int i = 0; i < rects.Length; i++) rects[i] = RectangleF.Empty;
                return;
            }
            float gapTotal = Math.Max(0, labels.Length - 1) * 2f;
            float avail = Math.Max(8f, lw - 6f - gapTotal);
            float totalNat = 0f;
            for (int i = 0; i < naturalWidths.Length; i++) totalNat += naturalWidths[i];
            float ratio = totalNat > 0f ? (avail / totalNat) : 1f;
            float minSeg = Math.Min(22f, avail / labels.Length);
            float x = 3f;
            float segH = Math.Max(4f, lh - 6f);
            float rightLimit = lw - 3f;
            for (int i = 0; i < labels.Length; i++) {
                float w = (float)Math.Floor(naturalWidths[i] * ratio);
                if (i == labels.Length - 1) w = Math.Max(minSeg, rightLimit - x);
                else w = Math.Max(minSeg, w);
                float remaining = Math.Max(1f, rightLimit - x - (labels.Length - 1 - i) * (minSeg + 2f));
                if (w > remaining) w = remaining;
                rects[i] = new RectangleF(x, 3f, w, segH);
                x += rects[i].Width + 2f;
            }
        }

        protected override bool IsInputKey(Keys keyData) {
            if (keyData == Keys.Left || keyData == Keys.Right || keyData == Keys.Home || keyData == Keys.End) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (Enabled && labels.Length > 0) {
                int next = selectedIndex;
                if (e.KeyCode == Keys.Left) next = Math.Max(0, (selectedIndex < 0 ? 0 : selectedIndex) - 1);
                else if (e.KeyCode == Keys.Right) next = Math.Min(labels.Length - 1, Math.Max(0, selectedIndex + 1));
                else if (e.KeyCode == Keys.Home) next = 0;
                else if (e.KeyCode == Keys.End) next = labels.Length - 1;
                if (next >= 0 && next < labels.Length && next != selectedIndex) {
                    e.Handled = true;
                    SetSelectedIndex(next);
                    if (onSelect != null) onSelect(next);
                }
            }
            if (!IsDisposed && !Disposing) base.OnKeyDown(e);
        }

        protected override void OnResize(EventArgs e) {
            base.OnResize(e);
            LayoutSegments(SegmentScale());
            if (selectedIndex >= 0 && selectedIndex < rects.Length && thumbX.Settled && thumbW.Settled) {
                thumbX.Snap(rects[selectedIndex].X);
                thumbW.Snap(rects[selectedIndex].Width);
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing && motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
            base.Dispose(disposing);
        }

        int Hit(Point p) {
            float scale = EnsureSegmentScale();
            float lx = p.X / scale, ly = p.Y / scale;
            for (int i = 0; i < rects.Length; i++) if (rects[i].Contains(lx, ly)) return i;
            return -1;
        }

        protected override void OnEnabledChanged(EventArgs e) {
            base.OnEnabledChanged(e);
            if (!Enabled) hovered = -1;
            SyncHoverTargets();
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            if (!Enabled) return;
            int next = Hit(e.Location);
            if (next != hovered) { hovered = next; SyncHoverTargets(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) {
            bool wasHovered = hovered != -1;
            hovered = -1;
            if (wasHovered) SyncHoverTargets();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            if (!Enabled) return;
            if (e.Button == MouseButtons.Left) {
                int idx = Hit(e.Location);
                if (idx >= 0) {
                    SetSelectedIndex(idx);
                    if (onSelect != null) onSelect(idx);
                }
            }
            if (!IsDisposed && !Disposing) base.OnMouseDown(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            ThemeSurfaceRenderer.PaintHost(g, this, palette);
            float scale = EnsureSegmentScale();
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 6f || lh <= 6f) return;
                var outer = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                ThemeSurfaceRenderer.DrawWell(g, outer, palette);

                // Hover pill underneath the sliding active thumb (eased per segment)
                for (int i = 0; i < labels.Length; i++) {
                    if (!Enabled || i == selectedIndex || rects[i].Width <= 1f || rects[i].Height <= 1f) continue;
                    float hv = Clamp01(hoverT[i].Value);
                    if (hv <= 0.001f) continue;
                    Color overlay = palette.Interaction(false);
                    Color pill = hv >= 1f ? overlay : SharedMotionDriver.LerpColor(Color.FromArgb(0, overlay), overlay, hv);
                    CompactRenderer.Fill(g, rects[i], pill, VisualDesign.HighContrast ? 4f : palette.SegmentButtonRadius);
                }

                // Sliding elastic active thumb
                RectangleF thumbRect = RectangleF.Empty;
                if (selectedIndex >= 0 && selectedIndex < rects.Length && rects[selectedIndex].Width > 1f && rects[selectedIndex].Height > 1f) {
                    var targetR = rects[selectedIndex];
                    if (!thumbSeeded) { thumbX.Snap(targetR.X); thumbW.Snap(targetR.Width); thumbSeeded = true; }
                    float tx = Math.Max(2f, Math.Min(lw - 4f, thumbX.Value));
                    float tw = Math.Max(2f, Math.Min(lw - tx - 2f, thumbW.Value));
                    thumbRect = new RectangleF(tx, targetR.Y, tw, targetR.Height);
                    ThemeSurfaceRenderer.DrawSegment(g, thumbRect, palette, Enabled);
                }

                using (CompactRenderer.BeginControlTextSurface(g)) {
                    for (int i = 0; i < labels.Length; i++) {
                        bool active = i == selectedIndex;
                        float hv = Enabled && !active ? Clamp01(hoverT[i].Value) : 0f;
                        Color hoverInk = VisualDesign.HighContrast ? SystemColors.HighlightText : palette.Foreground;
                        Color normalFg = hv <= 0.001f ? palette.Muted : hv >= 1f ? hoverInk : SharedMotionDriver.LerpColor(palette.Muted, hoverInk, hv);
                        Color fg;
                        if (!Enabled) {
                            fg = VisualDesign.HighContrast ? SystemColors.GrayText : Color.FromArgb(135, palette.Muted);
                        } else if (VisualDesign.HighContrast || thumbRect.IsEmpty || rects[i].Width <= 1f) {
                            fg = active ? palette.SelectedForeground : normalFg;
                        } else {
                            // Continuous overlap-coupled ink transition prevents dark-on-dark flash mid-glide
                            float ovL = Math.Max(thumbRect.Left, rects[i].Left);
                            float ovR = Math.Min(thumbRect.Right, rects[i].Right);
                            float overlap = Math.Max(0f, Math.Min(1f, (ovR - ovL) / Math.Max(1f, rects[i].Width)));
                            fg = SharedMotionDriver.LerpColor(normalFg, palette.Tokens[ThemeColor.SegmentActiveInk], overlap);
                        }
                        var labelRect = rects[i];
                        if (icons != null && labelRect.Width >= naturalWidths[i] - 10f) {
                            float x = labelRect.X + (labelRect.Width - naturalWidths[i]) / 2f + 10f;
                            VectorIconRegistry.Draw(g, icons[i], new RectangleF(x, labelRect.Y + (labelRect.Height - 20f) / 2f, 20f, 20f),
                                fg, active && !VisualDesign.HighContrast ? IconRenderMode.Duotone : IconRenderMode.Outline);
                            labelRect.X += 23f;
                            labelRect.Width -= 23f;
                        }
                        CompactRenderer.DrawLabel(g, labels[i], labelRect, VisualDesign.LargeFont ? 13f : 12f, active, fg, StringAlignment.Center);
                    }
                }
                if (Focused && ShowFocusCues) {
                    CompactRenderer.Outline(g, outer, VisualDesign.HighContrast ? SystemColors.Highlight : palette.Accent, 1f);
                }
            } finally { g.Restore(st); }
        }
    }


    internal static class ThemedDropdownHelper {
        static readonly object Gate = new object();
        static Control activeAnchor;
        static ContextMenuStrip activeMenu;
        static Control lastClosedAnchor;
        static long lastClosedMs = -10000;

        static long NowMs() {
            return System.Diagnostics.Stopwatch.GetTimestamp() * 1000L / Math.Max(1L, System.Diagnostics.Stopwatch.Frequency);
        }

        internal static bool ShouldSuppressReopen(Control anchor, int windowMs = 240) {
            if (anchor == null) return false;
            lock (Gate) {
                if (activeMenu != null && !activeMenu.IsDisposed && activeMenu.Visible && ReferenceEquals(activeAnchor, anchor)) {
                    return true;
                }
                if (ReferenceEquals(lastClosedAnchor, anchor) && (NowMs() - lastClosedMs) <= windowMs) {
                    lastClosedAnchor = null;
                    return true;
                }
            }
            return false;
        }

        static readonly HashSet<ContextMenuStrip> hookedSharedMenus = new HashSet<ContextMenuStrip>();

        internal static void ShowSharedToggleMenu(Control anchor, ContextMenuStrip menu, Point? location = null, string diagTag = null) {
            if (anchor == null || anchor.IsDisposed || menu == null || menu.IsDisposed) return;
            bool closeExisting = false;
            lock (Gate) {
                if (activeMenu != null && !activeMenu.IsDisposed && activeMenu.Visible && ReferenceEquals(activeAnchor, anchor)) {
                    closeExisting = true;
                } else if (ReferenceEquals(lastClosedAnchor, anchor) && (NowMs() - lastClosedMs) <= 240) {
                    lastClosedAnchor = null;
                    return;
                }
            }
            if (closeExisting) {
                try { menu.Close(); } catch (Exception ex) { SafeDiagnostic.Transition(diagTag ?? "shared_dropdown", "toggle_close:" + ex.GetType().Name); }
                return;
            }
            ThemedContextMenu.Apply(menu);
            lock (Gate) {
                if (hookedSharedMenus.Add(menu)) {
                    menu.Closed += delegate {
                        lock (Gate) {
                            if (ReferenceEquals(activeMenu, menu)) {
                                lastClosedAnchor = activeAnchor;
                                lastClosedMs = NowMs();
                                activeMenu = null;
                                activeAnchor = null;
                            }
                        }
                    };
                    menu.Disposed += delegate {
                        lock (Gate) {
                            hookedSharedMenus.Remove(menu);
                            if (ReferenceEquals(activeMenu, menu)) { activeMenu = null; activeAnchor = null; }
                            if (ReferenceEquals(lastClosedAnchor, anchor)) lastClosedAnchor = null;
                        }
                    };
                }
                activeAnchor = anchor;
                activeMenu = menu;
            }
            Point pt = location.HasValue ? location.Value : new Point(0, anchor.Height + 2);
            try {
                if (anchor.IsHandleCreated) {
                    Size prefSize = menu.GetPreferredSize(Size.Empty);
                    Point anchorScreen = anchor.PointToScreen(Point.Empty);
                    var anchorRect = location.HasValue
                        ? new Rectangle(anchorScreen.X + pt.X, anchorScreen.Y + pt.Y, 1, 1)
                        : new Rectangle(anchorScreen.X, anchorScreen.Y, Math.Max(1, anchor.Width), Math.Max(1, anchor.Height));
                    Point placed = PopoverCollisionPlacement.PlaceOnScreen(anchorRect, prefSize, location.HasValue ? 0 : 2);
                    menu.Show(placed);
                } else {
                    menu.Show(anchor, pt);
                }
            } catch (Exception ex) {
                lock (Gate) {
                    if (ReferenceEquals(activeMenu, menu)) { activeMenu = null; activeAnchor = null; }
                }
                SafeDiagnostic.Transition(diagTag ?? "shared_dropdown", "show:" + ex.GetType().Name);
            }
        }

        internal static void ShowToggleMenu(Control host, Control anchor, ContextMenuStrip menu, string diagTag) {
            if (anchor == null || anchor.IsDisposed || menu == null) return;
            ContextMenuStrip prevToClose = null;
            lock (Gate) {
                if (activeMenu != null && !activeMenu.IsDisposed && activeMenu.Visible && ReferenceEquals(activeAnchor, anchor)) {
                    prevToClose = activeMenu;
                } else if (ReferenceEquals(lastClosedAnchor, anchor) && (NowMs() - lastClosedMs) <= 240) {
                    lastClosedAnchor = null;
                    try { menu.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition(diagTag ?? "dropdown", "suppress_dispose:" + ex.GetType().Name); }
                    return;
                }
            }
            if (prevToClose != null) {
                try { prevToClose.Close(); } catch (Exception ex) { SafeDiagnostic.Transition(diagTag ?? "dropdown", "toggle_close:" + ex.GetType().Name); }
                try { menu.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition(diagTag ?? "dropdown", "toggle_dispose:" + ex.GetType().Name); }
                return;
            }
            ThemedContextMenu.Apply(menu);
            lock (Gate) {
                activeAnchor = anchor;
                activeMenu = menu;
            }
            menu.Closed += delegate {
                lock (Gate) {
                    if (ReferenceEquals(activeMenu, menu)) {
                        activeMenu = null;
                        activeAnchor = null;
                        lastClosedAnchor = anchor;
                        lastClosedMs = NowMs();
                    }
                }
                if (host != null && !host.IsDisposed && host.IsHandleCreated) {
                    try { host.BeginInvoke((MethodInvoker)delegate { menu.Dispose(); }); return; }
                    catch (Exception ex) { SafeDiagnostic.Transition(diagTag ?? "dropdown", "close_invoke:" + ex.GetType().Name); }
                }
                try { menu.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition(diagTag ?? "dropdown", "dispose:" + ex.GetType().Name); }
            };
            try {
                if (anchor.IsHandleCreated) {
                    Size prefSize = menu.GetPreferredSize(Size.Empty);
                    Point anchorScreen = anchor.PointToScreen(Point.Empty);
                    var anchorRect = new Rectangle(anchorScreen.X, anchorScreen.Y, Math.Max(1, anchor.Width), Math.Max(1, anchor.Height));
                    Point placed = PopoverCollisionPlacement.PlaceOnScreen(anchorRect, prefSize, 2);
                    menu.Show(placed);
                } else {
                    menu.Show(anchor, new Point(0, anchor.Height + 2));
                }
            } catch (Exception ex) {
                lock (Gate) {
                    if (ReferenceEquals(activeMenu, menu)) { activeMenu = null; activeAnchor = null; }
                }
                SafeDiagnostic.Transition(diagTag ?? "dropdown", "show:" + ex.GetType().Name);
                try { menu.Dispose(); } catch (Exception dEx) { SafeDiagnostic.Transition(diagTag ?? "dropdown", "show_dispose:" + dEx.GetType().Name); }
            }
        }
    }

    // Unified W3C open-ui Collision Flip & Shift placement across multi-monitor, negative-coordinate secondary displays,
    // and top-edge third-party bars (e.g. MyDockFinder top bar).
    internal static class PopoverCollisionPlacement {
        internal const int DefaultSafeInset = 8;

        internal static Rectangle ComputeSafeWorkArea(Rectangle monitorBounds, Rectangle workingArea, Rectangle? reservedTopBar = null, int safeInset = DefaultSafeInset) {
            Rectangle effective = workingArea.Width > 0 && workingArea.Height > 0 ? workingArea : monitorBounds;
            int top = effective.Top;
            if (reservedTopBar.HasValue && reservedTopBar.Value.Height > 0 && reservedTopBar.Value.Bottom > top && reservedTopBar.Value.Bottom < effective.Bottom) {
                top = reservedTopBar.Value.Bottom;
            }
            int inset = Math.Max(0, safeInset);
            int left = effective.Left + inset;
            int right = effective.Right - inset;
            int bottom = effective.Bottom - inset;
            top += inset;
            if (right <= left) { left = effective.Left; right = effective.Right; }
            if (bottom <= top) { top = effective.Top; bottom = effective.Bottom; }
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        internal static Point Place(Rectangle anchorScreenRect, Size popupSize, Rectangle safeWorkArea, int gap = 4, bool preferBelow = true) {
            int pw = Math.Max(1, popupSize.Width);
            int ph = Math.Max(1, popupSize.Height);
            int x = anchorScreenRect.Left;
            if (x + pw > safeWorkArea.Right) {
                int rightAligned = anchorScreenRect.Right - pw;
                x = rightAligned >= safeWorkArea.Left ? rightAligned : (safeWorkArea.Right - pw);
            }
            if (x < safeWorkArea.Left) x = safeWorkArea.Left;
            if (pw > safeWorkArea.Width) x = safeWorkArea.Left;

            int belowY = anchorScreenRect.Bottom + gap;
            int aboveY = anchorScreenRect.Top - gap - ph;
            int y;
            if (preferBelow) {
                bool fitsBelow = belowY + ph <= safeWorkArea.Bottom;
                bool fitsAbove = aboveY >= safeWorkArea.Top;
                if (fitsBelow) y = belowY;
                else if (fitsAbove) y = aboveY;
                else {
                    int spaceBelow = safeWorkArea.Bottom - anchorScreenRect.Bottom;
                    int spaceAbove = anchorScreenRect.Top - safeWorkArea.Top;
                    y = spaceAbove > spaceBelow ? aboveY : belowY;
                }
            } else {
                bool fitsAbove = aboveY >= safeWorkArea.Top;
                bool fitsBelow = belowY + ph <= safeWorkArea.Bottom;
                if (fitsAbove) y = aboveY;
                else if (fitsBelow) y = belowY;
                else {
                    int spaceAbove = anchorScreenRect.Top - safeWorkArea.Top;
                    int spaceBelow = safeWorkArea.Bottom - anchorScreenRect.Bottom;
                    y = spaceBelow > spaceAbove ? belowY : aboveY;
                }
            }
            if (y + ph > safeWorkArea.Bottom) y = safeWorkArea.Bottom - ph;
            if (y < safeWorkArea.Top) y = safeWorkArea.Top;
            return new Point(x, y);
        }

        internal static Point PlaceOnScreen(Rectangle anchorScreenRect, Size popupSize, int gap = 4, int safeInset = DefaultSafeInset, bool preferBelow = true) {
            var center = new Point(anchorScreenRect.Left + anchorScreenRect.Width / 2, anchorScreenRect.Top + anchorScreenRect.Height / 2);
            var screen = Screen.FromPoint(center);
            Rectangle? topBar = null;
            Rectangle inferredStrip;
            int inferredEdge;
            if (TaskbarEnvironmentProbe.InferWorkAreaReservedStrip(screen.Bounds, screen.WorkingArea, out inferredStrip, out inferredEdge) && inferredEdge == TaskbarEnvironmentProbe.EdgeTop) {
                topBar = inferredStrip;
            }
            Rectangle safe = ComputeSafeWorkArea(screen.Bounds, screen.WorkingArea, topBar, safeInset);
            return Place(anchorScreenRect, popupSize, safe, gap, preferBelow);
        }
    }

    // WP-03: card right-click "this reading is wrong (stop experimental matching)".
    // Reuses TrayContext.StopFamilyDevice -> FamilyMemoryStore.RecordDisable; text is
    // inline via Localization.T fallbacks, so TrayApp.cs / Localization.cs stay untouched.
    internal static class FamilyInaccurateMenu {
        internal static ToolStripMenuItem Create(ControlCenterDeviceItem item, TrayContext owner, IWin32Window parent,
                Action<string, ControlCenterToastTone> notice, Action rebuild) {
            if (item == null || owner == null) return null;
            if (FamilyInaccurateSwitch.Decide(item.CanStopFamily, false) == FamilyInaccurateAction.Hidden) return null;
            var menuItem = new ToolStripMenuItem(Localization.T(FamilyInaccurateSwitch.MenuKey, FamilyInaccurateSwitch.MenuZh)) {
                Name = "ContextFamilyInaccurateItem"
            };
            menuItem.Click += delegate {
                if (FamilyInaccurateSwitch.Decide(item.CanStopFamily, owner.IsFamilyOpBusy) == FamilyInaccurateAction.Busy) {
                    if (notice != null) notice(Localization.T(FamilyInaccurateSwitch.BusyKey, FamilyInaccurateSwitch.BusyZh), ControlCenterToastTone.Warning);
                    return;
                }
                string confirmText = FamilyInaccurateSwitch.ConfirmText(
                    Localization.T(FamilyInaccurateSwitch.ConfirmKey, FamilyInaccurateSwitch.ConfirmZh), item.Name);
                var confirm = MessageBox.Show(parent, confirmText,
                    Localization.T(FamilyInaccurateSwitch.ConfirmTitleKey, FamilyInaccurateSwitch.ConfirmTitleZh),
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                if (confirm != DialogResult.OK) return;
                if (owner.IsFamilyOpBusy) {
                    if (notice != null) notice(Localization.T(FamilyInaccurateSwitch.BusyKey, FamilyInaccurateSwitch.BusyZh), ControlCenterToastTone.Warning);
                    return;
                }
                owner.StopFamilyDevice(item.Key, item.Name, delegate(bool ok, string msg) {
                    if (notice != null) notice(msg, ok ? ControlCenterToastTone.Success : ControlCenterToastTone.Warning);
                    if (rebuild != null) rebuild();
                });
            };
            return menuItem;
        }
    }

    internal enum ControlCenterToastTone { Info, Success, Warning }

    // Sonner-style floating toast bar rendered via a per-pixel alpha UpdateLayeredWindow popup
    // (zero per-frame SetWindowRgn jitter) while inheriting Panel for noticeBar reflection compatibility.
    internal sealed class ControlCenterToast : Panel {
        sealed class LayeredToastPopup : Form {
            [StructLayout(LayoutKind.Sequential)] struct NativePoint { public int X, Y; public NativePoint(int x, int y) { X = x; Y = y; } }
            [StructLayout(LayoutKind.Sequential)] struct NativeSize { public int Width, Height; public NativeSize(int w, int h) { Width = w; Height = h; } }
            [StructLayout(LayoutKind.Sequential, Pack = 1)] struct NativeBlend { public byte Operation, Flags, Alpha, Format; }
            [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
            [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
            [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
            [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
            [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
            [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
            [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr destination, ref NativePoint position, ref NativeSize size, IntPtr source, ref NativePoint origin, int colorKey, ref NativeBlend blend, int flags);

            readonly ControlCenterToast ownerToast;
            internal bool IsShown;

            internal LayeredToastPopup(ControlCenterToast ownerToast) {
                this.ownerToast = ownerToast;
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                AutoScaleMode = AutoScaleMode.None;
                TopMost = false;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            }

            protected override bool ShowWithoutActivation { get { return true; } }

            protected override CreateParams CreateParams {
                get {
                    var cp = base.CreateParams;
                    // WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE
                    cp.ExStyle |= 0x00000080 | 0x00080000 | 0x08000000;
                    return cp;
                }
            }

            protected override void OnMouseEnter(EventArgs e) { ownerToast.HandlePopupMouseEnter(); base.OnMouseEnter(e); }
            protected override void OnMouseMove(MouseEventArgs e) { ownerToast.HandlePopupMouseMove(e.Location); base.OnMouseMove(e); }
            protected override void OnMouseLeave(EventArgs e) { ownerToast.HandlePopupMouseLeave(); base.OnMouseLeave(e); }
            protected override void OnMouseUp(MouseEventArgs e) { ownerToast.HandlePopupMouseUp(e); base.OnMouseUp(e); }

            internal bool Present(Point screenTopLeft, int width, int height, Action<Graphics, float, float> paintAction) {
                if (IsDisposed || Disposing || width < 24 || height < 20) return false;
                if (!IsHandleCreated) CreateHandle();
                if (!IsShown) {
                    Bounds = new Rectangle(screenTopLeft.X, screenTopLeft.Y, width, height);
                    var hostForm = ownerToast.FindForm();
                    if (hostForm != null && !hostForm.IsDisposed && hostForm.IsHandleCreated) {
                        try { Show(hostForm); }
                        catch (Exception ex) { SafeDiagnostic.Transition("toast_popup", "show:" + ex.GetType().Name); return false; }
                    } else {
                        try { Show(); }
                        catch (Exception ex) { SafeDiagnostic.Transition("toast_popup", "show_nohost:" + ex.GetType().Name); return false; }
                    }
                    IsShown = true;
                }
                using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb)) {
                    using (var g = Graphics.FromImage(bmp)) {
                        g.Clear(Color.Transparent);
                        paintAction(g, width, height);
                    }
                    IntPtr screen = GetDC(IntPtr.Zero), memory = IntPtr.Zero, hBmp = IntPtr.Zero, prev = IntPtr.Zero;
                    try {
                        memory = CreateCompatibleDC(screen);
                        hBmp = bmp.GetHbitmap(Color.FromArgb(0));
                        prev = SelectObject(memory, hBmp);
                        var pos = new NativePoint(screenTopLeft.X, screenTopLeft.Y);
                        var sz = new NativeSize(width, height);
                        var origin = new NativePoint(0, 0);
                        var blend = new NativeBlend { Operation = 0, Flags = 0, Alpha = 255, Format = 1 };
                        return UpdateLayeredWindow(Handle, screen, ref pos, ref sz, memory, ref origin, 0, ref blend, 2);
                    } finally {
                        if (prev != IntPtr.Zero && memory != IntPtr.Zero) SelectObject(memory, prev);
                        if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
                        if (memory != IntPtr.Zero) DeleteDC(memory);
                        if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
                    }
                }
            }

            internal void HidePopup() {
                if (IsShown && !IsDisposed) {
                    IsShown = false;
                    try { Hide(); } catch (Exception ex) { SafeDiagnostic.Transition("toast_popup", "hide:" + ex.GetType().Name); }
                }
            }
        }

        ThemePalette palette;
        bool dark;
        float dpi;
        string message = "";
        ControlCenterToastTone tone = ControlCenterToastTone.Info;
        bool hovered;
        bool closeHovered;
        bool dismissing;
        readonly SpringChannel slideT = new SpringChannel(0f, SpringParams.Snappy);
        readonly SpringChannel alphaT = new SpringChannel(0f, SpringParams.Gentle);
        object motionHandle;
        readonly Timer autoTimer = new Timer { Interval = 3600 };
        float remainingMs = 3600f;
        int durationMs = 3600;
        float progress = 1f;
        RectangleF closeRect;
        LayeredToastPopup layeredPopup;
        Form trackedHostForm;
        bool emptyRegionApplied;
        const int PadOut = 8;

        internal string ToastText { get { return message; } }
        internal ControlCenterToastTone ToastTone { get { return tone; } }
        internal float ProgressValue { get { return progress; } }

        internal ControlCenterToast(ThemePalette palette, bool dark, float dpi = 1f) {
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            Name = "ControlCenterToast";
            Visible = false;
            Height = ControlCenterTokens.Px(38, this.dpi);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = this.palette.WindowBackground;
            Cursor = Cursors.Default;
            autoTimer.Tick += delegate {
                autoTimer.Stop();
                BeginDismiss(true);
            };
        }

        internal static ControlCenterToastTone InferTone(string text) {
            if (String.IsNullOrEmpty(text)) return ControlCenterToastTone.Info;
            if (text.Contains("失败") || text.Contains("未保存") || text.Contains("错误") || text.Contains("异常") || text.Contains("上限") || text.Contains("无效") || text.Contains("拒绝") || text.Contains("无法")) return ControlCenterToastTone.Warning;
            if (text.Contains("已保存") || text.Contains("已激活") || text.Contains("已加入") || text.Contains("已合并") || text.Contains("已解除") || text.Contains("已恢复") || text.Contains("已隐藏") || text.Contains("已设置") || text.Contains("已复制") || text.Contains("已调整") || text.Contains("已切换") || text.Contains("已完成") || text.Contains("已移除") || text.Contains("已启用") || text.Contains("已导入") || text.Contains("已导出")) return ControlCenterToastTone.Success;
            string lower = text.ToLowerInvariant();
            if (lower.Contains("failed") || lower.Contains("error") || lower.Contains("invalid") || lower.Contains("unable") || lower.Contains("cannot") || lower.Contains("denied") || lower.Contains("blocked") || lower.Contains("exceeded")) return ControlCenterToastTone.Warning;
            if (lower.Contains("saved") || lower.Contains("activated") || lower.Contains("added") || lower.Contains("merged") || lower.Contains("restored") || lower.Contains("hidden") || lower.Contains("copied") || lower.Contains("updated") || lower.Contains("applied") || lower.Contains("switched") || lower.Contains("completed") || lower.Contains("removed") || lower.Contains("enabled") || lower.Contains("imported") || lower.Contains("exported")) return ControlCenterToastTone.Success;
            return ControlCenterToastTone.Info;
        }

        internal void ApplyTheme(ThemePalette next, bool isDark, float scale) {
            if (next != null) palette = next;
            dark = isDark;
            dpi = ControlCenterTokens.ScaleFor(null, scale);
            BackColor = palette.WindowBackground;
            if (CanShowLayeredPopup() && Visible) PresentLayered();
            else Invalidate();
        }

        bool CanShowLayeredPopup() {
            if (IsDisposed || Disposing || !IsHandleCreated || Width < 24 || Height < 18) return false;
            var host = FindForm();
            return host != null && !host.IsDisposed && host.IsHandleCreated && host.Visible && host.WindowState != FormWindowState.Minimized;
        }

        void EnsureHostTracking() {
            var host = FindForm();
            if (ReferenceEquals(host, trackedHostForm)) return;
            DetachHostTracking();
            trackedHostForm = host;
            if (trackedHostForm != null) {
                trackedHostForm.LocationChanged += HostGeometryChanged;
                trackedHostForm.SizeChanged += HostGeometryChanged;
                trackedHostForm.VisibleChanged += HostVisibilityChanged;
            }
        }

        void DetachHostTracking() {
            if (trackedHostForm != null) {
                try {
                    trackedHostForm.LocationChanged -= HostGeometryChanged;
                    trackedHostForm.SizeChanged -= HostGeometryChanged;
                    trackedHostForm.VisibleChanged -= HostVisibilityChanged;
                } catch (Exception ex) { SafeDiagnostic.Transition("toast_popup", "detach_host:" + ex.GetType().Name); }
                trackedHostForm = null;
            }
        }

        void HostGeometryChanged(object sender, EventArgs e) {
            if (!Visible) return;
            if (CanShowLayeredPopup()) PresentLayered();
            else if (layeredPopup != null) layeredPopup.HidePopup();
        }

        void HostVisibilityChanged(object sender, EventArgs e) {
            if (!CanShowLayeredPopup() && layeredPopup != null) layeredPopup.HidePopup();
            else if (Visible && CanShowLayeredPopup()) PresentLayered();
        }

        void SyncPlaceholderRegion(bool usePopup) {
            if (usePopup) {
                if (!emptyRegionApplied) {
                    var prev = Region;
                    Region = new Region(Rectangle.Empty);
                    if (prev != null) prev.Dispose();
                    emptyRegionApplied = true;
                }
            } else if (emptyRegionApplied) {
                var prev = Region;
                Region = null;
                if (prev != null) prev.Dispose();
                emptyRegionApplied = false;
            }
        }

        protected override void OnResize(EventArgs e) {
            base.OnResize(e);
            if (Visible && CanShowLayeredPopup()) PresentLayered();
        }

        protected override void OnLocationChanged(EventArgs e) {
            base.OnLocationChanged(e);
            if (Visible && CanShowLayeredPopup()) PresentLayered();
        }

        protected override void OnVisibleChanged(EventArgs e) {
            base.OnVisibleChanged(e);
            if (!Visible && layeredPopup != null) layeredPopup.HidePopup();
        }

        void PresentLayered() {
            if (!CanShowLayeredPopup() || Parent == null) {
                if (layeredPopup != null) layeredPopup.HidePopup();
                SyncPlaceholderRegion(false);
                Invalidate();
                return;
            }
            EnsureHostTracking();
            if (layeredPopup == null || layeredPopup.IsDisposed) {
                layeredPopup = new LayeredToastPopup(this);
            }
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            int padPx = (int)Math.Ceiling(PadOut * scale);
            Point screen = Parent.PointToScreen(Location);
            int popW = Math.Max(32, Width + padPx * 2);
            int popH = Math.Max(28, Height + padPx * 2);
            SyncPlaceholderRegion(true);
            layeredPopup.Present(new Point(screen.X - padPx, screen.Y - padPx), popW, popH, delegate(Graphics g, float pw, float ph) {
                PaintToastContent(g, scale, padPx, padPx, Width / scale, Height / scale, true);
            });
        }

        internal void ShowToast(string text, int autoCloseMs = 3600) {
            ShowMessage(text, InferTone(text), autoCloseMs);
        }

        internal void ShowToast(string text, ControlCenterToastTone nextTone, int autoCloseMs = 3600) {
            ShowMessage(text, nextTone, autoCloseMs);
        }

        internal void ShowMessage(string text, ControlCenterToastTone nextTone, int autoCloseMs = 3600) {
            if (IsDisposed || Disposing || String.IsNullOrEmpty(text)) return;
            message = text;
            tone = nextTone;
            durationMs = Math.Max(1200, autoCloseMs);
            remainingMs = durationMs;
            progress = 1f;
            dismissing = false;
            bool wasVisible = Visible;
            if (!wasVisible) Visible = true;
            bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated;
            if (!wasVisible) {
                slideT.Snap(anim ? 0f : 1f);
                alphaT.Snap(anim ? 0f : 1f);
            } else if (anim) {
                slideT.Snap(0.72f);
            }
            slideT.SetTarget(1f, anim);
            alphaT.SetTarget(1f, anim);
            autoTimer.Stop();
            if (CanShowLayeredPopup()) PresentLayered();
            else { SyncPlaceholderRegion(false); Invalidate(); }
            if (anim) {
                EnsureMotion();
            } else {
                autoTimer.Interval = durationMs;
                if (!hovered) autoTimer.Start();
            }
            BringToFront();
        }

        internal void BeginDismiss(bool animate) {
            autoTimer.Stop();
            if (!Visible) return;
            if (animate && SharedMotionDriver.MotionEnabled && IsHandleCreated) {
                dismissing = true;
                slideT.SetTarget(0f, true);
                alphaT.SetTarget(0f, true);
                EnsureMotion();
            } else {
                dismissing = false;
                slideT.Snap(0f);
                alphaT.Snap(0f);
                if (layeredPopup != null) layeredPopup.HidePopup();
                Visible = false;
            }
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool a1 = slideT.Step(dt);
                bool a2 = alphaT.Step(dt);
                bool countdownActive = false;
                if (Visible && !dismissing && SharedMotionDriver.MotionEnabled) {
                    if (!hovered) {
                        remainingMs -= Math.Min(0.05f, Math.Max(0.001f, dt)) * 1000f;
                        if (remainingMs <= 0f) {
                            remainingMs = 0f;
                            progress = 0f;
                            dismissing = true;
                            slideT.SetTarget(0f, true);
                            alphaT.SetTarget(0f, true);
                            a1 = true;
                            a2 = true;
                        } else {
                            progress = Math.Max(0f, Math.Min(1f, remainingMs / Math.Max(1, durationMs)));
                            countdownActive = true;
                        }
                    }
                }
                if (CanShowLayeredPopup()) PresentLayered();
                else Invalidate();
                bool keep = a1 || a2 || countdownActive;
                if (!keep) {
                    motionHandle = null;
                    if (dismissing) {
                        dismissing = false;
                        if (layeredPopup != null) layeredPopup.HidePopup();
                        Visible = false;
                    }
                }
                return keep;
            });
        }

        void HandlePopupMouseEnter() {
            hovered = true;
            autoTimer.Stop();
            if (CanShowLayeredPopup()) PresentLayered();
        }

        void HandlePopupMouseMove(Point popupClient) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            int padPx = (int)Math.Ceiling(PadOut * scale);
            float lx = (popupClient.X - padPx) / scale;
            float ly = (popupClient.Y - padPx) / scale;
            bool nextClose = !closeRect.IsEmpty && closeRect.Contains(new PointF(lx, ly));
            if (nextClose != closeHovered) {
                closeHovered = nextClose;
                if (layeredPopup != null && !layeredPopup.IsDisposed) layeredPopup.Cursor = closeHovered ? NativeCursors.Hand : Cursors.Default;
                if (CanShowLayeredPopup()) PresentLayered();
            }
        }

        void HandlePopupMouseLeave() {
            hovered = false;
            closeHovered = false;
            if (layeredPopup != null && !layeredPopup.IsDisposed) layeredPopup.Cursor = Cursors.Default;
            if (Visible && !dismissing) {
                if (SharedMotionDriver.MotionEnabled && IsHandleCreated) EnsureMotion();
                else {
                    autoTimer.Interval = Math.Max(600, (int)Math.Ceiling(remainingMs));
                    autoTimer.Start();
                }
            }
            if (CanShowLayeredPopup()) PresentLayered();
        }

        void HandlePopupMouseUp(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left && !closeRect.IsEmpty) {
                float scale = ControlCenterTokens.ScaleFor(this, dpi);
                int padPx = (int)Math.Ceiling(PadOut * scale);
                var pt = new PointF((e.X - padPx) / scale, (e.Y - padPx) / scale);
                if (closeRect.Contains(pt)) BeginDismiss(true);
            }
        }

        protected override void OnMouseEnter(EventArgs e) { HandlePopupMouseEnter(); base.OnMouseEnter(e); }
        protected override void OnMouseMove(MouseEventArgs e) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            bool nextClose = !closeRect.IsEmpty && closeRect.Contains(new PointF(e.X / scale, e.Y / scale));
            if (nextClose != closeHovered) {
                closeHovered = nextClose;
                Cursor = closeHovered ? NativeCursors.Hand : Cursors.Default;
                Invalidate();
            }
            base.OnMouseMove(e);
        }
        protected override void OnMouseLeave(EventArgs e) {
            hovered = false; closeHovered = false; Cursor = Cursors.Default;
            if (Visible && !dismissing) {
                if (SharedMotionDriver.MotionEnabled && IsHandleCreated) EnsureMotion();
                else { autoTimer.Interval = Math.Max(600, (int)Math.Ceiling(remainingMs)); autoTimer.Start(); }
            }
            Invalidate();
            base.OnMouseLeave(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left && !closeRect.IsEmpty) {
                float scale = ControlCenterTokens.ScaleFor(this, dpi);
                if (closeRect.Contains(new PointF(e.X / scale, e.Y / scale))) { BeginDismiss(true); return; }
            }
            base.OnMouseUp(e);
        }

        void PaintToastContent(Graphics g, float scale, float offsetX, float offsetY, float lw, float lh, bool transparentBackdrop) {
            var st = g.Save();
            g.TranslateTransform(offsetX, offsetY);
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = transparentBackdrop ? TextRenderingHint.AntiAliasGridFit : TextRenderingHint.ClearTypeGridFit;
                if (lw < 40f || lh < 18f) return;

                float sVal = Math.Max(0f, Math.Min(1.06f, slideT.Value));
                float aVal = Math.Max(0f, Math.Min(1f, alphaT.Value));
                float dy = (1f - sVal) * 8f;
                int fillAlpha = Math.Max(0, Math.Min(255, (int)Math.Round(250f * aVal)));

                Color accent = tone == ControlCenterToastTone.Success
                    ? ThemePalette.LevelColor(90, dark)
                    : (tone == ControlCenterToastTone.Warning ? ThemePalette.LevelColor(10, dark) : palette.Accent);

                var rect = new RectangleF(1f, 2f + dy, Math.Max(20f, lw - 2f), Math.Max(14f, lh - 5f));
                if (!VisualDesign.HighContrast && aVal > 0.05f) {
                    using (var sh2 = VisualDesign.RoundRect(rect.X - 1f, rect.Y + 3f, rect.Width + 2f, rect.Height + 1f, 11f))
                    using (var sb2 = new SolidBrush(Color.FromArgb((int)((dark ? 44 : 18) * aVal), 0, 0, 0))) g.FillPath(sb2, sh2);
                    using (var sh1 = VisualDesign.RoundRect(rect.X, rect.Y + 1.5f, rect.Width, rect.Height, 10f))
                    using (var sb1 = new SolidBrush(Color.FromArgb((int)((dark ? 52 : 24) * aVal), 0, 0, 0))) g.FillPath(sb1, sh1);
                }

                Color baseCard = VisualDesign.HighContrast ? SystemColors.Window : (dark ? ThemePalette.Blend(palette.Card, Color.White, 16) : Color.White);
                Color cardFill = Color.FromArgb(fillAlpha, baseCard);
                Color borderCol = VisualDesign.HighContrast
                    ? SystemColors.WindowText
                    : Color.FromArgb((int)((dark ? 128 : 96) * aVal), accent);
                using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 10f)) {
                    using (var b = new SolidBrush(cardFill)) g.FillPath(b, path);
                    if (!VisualDesign.HighContrast && progress > 0.01f && !dismissing) {
                        var clip = g.Save();
                        g.SetClip(path, CombineMode.Intersect);
                        float pw = Math.Max(0f, rect.Width * progress);
                        using (var pb = new SolidBrush(Color.FromArgb((int)((hovered ? 75 : 125) * aVal), accent))) {
                            g.FillRectangle(pb, rect.X, rect.Bottom - 2.2f, pw, 2.2f);
                        }
                        g.Restore(clip);
                    }
                    using (var pen = new Pen(borderCol, 1f)) g.DrawPath(pen, path);
                }

                string icon = tone == ControlCenterToastTone.Success ? "check-circle"
                    : (tone == ControlCenterToastTone.Warning ? "alert-circle" : "info-circle");
                CompactRenderer.DrawSymbol(g, icon, new RectangleF(rect.X + 12f, rect.Y + (rect.Height - 16f) / 2f, 16f, 16f), Color.FromArgb(fillAlpha, VisualDesign.HighContrast ? SystemColors.WindowText : accent));

                closeRect = new RectangleF(rect.Right - 28f, rect.Y + (rect.Height - 20f) / 2f, 20f, 20f);
                if (closeHovered && !VisualDesign.HighContrast) {
                    CompactRenderer.Fill(g, closeRect, Color.FromArgb((int)((dark ? 36 : 22) * aVal), palette.Foreground), 10f);
                }
                Color fg = Color.FromArgb(fillAlpha, VisualDesign.HighContrast ? SystemColors.WindowText : palette.Foreground);
                Color xCol = Color.FromArgb((int)((closeHovered ? 245 : 185) * aVal), VisualDesign.HighContrast ? SystemColors.WindowText : (closeHovered ? palette.Foreground : palette.Muted));
                using (var xp = new Pen(xCol, 1.4f) { StartCap = LineCap.Round }) {
                    float cx = closeRect.X + closeRect.Width / 2f, cy = closeRect.Y + closeRect.Height / 2f;
                    g.DrawLine(xp, cx - 3.2f, cy - 3.2f, cx + 3.2f, cy + 3.2f);
                    g.DrawLine(xp, cx + 3.2f, cy - 3.2f, cx - 3.2f, cy + 3.2f);
                }
                using ((transparentBackdrop || aVal < 0.99f) ? CompactRenderer.BeginOffscreenAlphaText() : CompactRenderer.BeginControlTextSurface(g)) {
                    CompactRenderer.DrawLabel(g, message, new RectangleF(rect.X + 35f, rect.Y, Math.Max(40f, closeRect.Left - rect.X - 40f), rect.Height), 12f, false, fg, StringAlignment.Near);
                }
            } finally { g.Restore(st); }
        }

        protected override void OnPaint(PaintEventArgs e) {
            if (emptyRegionApplied) return;
            var g = e.Graphics;
            Color hostBg = ControlCenterTokens.OpaqueHostColor(this, palette.WindowBackground);
            g.Clear(hostBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            PaintToastContent(g, scale, 0f, 0f, Width / scale, Height / scale, false);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                DetachHostTracking();
                autoTimer.Stop();
                autoTimer.Dispose();
                if (motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
                if (layeredPopup != null) { layeredPopup.Dispose(); layeredPopup = null; }
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class SupporterTokenDialog : ThemedDialog {
        internal readonly TextBox Input;
        readonly Label statusLabel;
        bool activating;
        internal SupporterBadgeInfo VerifiedBadge { get; private set; }
        internal string NormalizedToken { get; private set; }
        internal string ActivatedLease { get; private set; }
        internal string ActivatedOffline2faTag { get; private set; }
        internal string ActivatedOffline2faSecret { get; private set; }
        internal string ActivatedOffline2faGroupId { get; private set; }
        internal string ActivatedOffline2faGroupName { get; private set; }

        internal SupporterTokenDialog(bool dark, string existingToken = null) : base(dark) {
            Text = "激活支持者小勋章";
            ClientSize = new Size(468, 264);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var card = new ThemedSection(Theme) { Name = "SupporterTokenCard", Dock = DockStyle.Fill };
            var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var hint = Caption("请粘贴 MF-SUP1. 开头的感谢码（支持者/咖啡 3 台、核心赞助者 5 台；新码首次激活需联网绑定本机名额，绑定后纯离线生效；已发放的老码继续纯离线兼容）：", false, true);
            hint.Margin = new Padding(0, 0, 0, 8);
            Input = new TextBox {
                Name = "SupporterTokenInput",
                AccessibleName = "支持者感谢码",
                Multiline = true,
                WordWrap = true,
                ScrollBars = ScrollBars.Vertical,
                Height = 76,
                MaxLength = SupporterBadgeVerifier.MaxTokenLength,
                Text = existingToken ?? ""
            };
            var box = new ThemedTextBox(Theme, Input) { Dock = DockStyle.Fill, Margin = Padding.Empty };
            content.Controls.Add(hint, 0, 0);
            content.Controls.Add(box, 0, 1);
            card.Controls.Add(content);

            statusLabel = Caption("", false, true);
            statusLabel.Name = "SupporterTokenStatus";
            statusLabel.ForeColor = Theme.Error;
            statusLabel.Margin = new Padding(0, 6, 0, 4);
            statusLabel.Visible = false;

            var buttons = new FlowLayoutPanel {
                AutoSize = true,
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Margin = Padding.Empty
            };
            var confirm = new ThemedButton(Theme, ThemedButtonKind.Primary) { Name = "SupporterTokenConfirm", Text = "验证并激活", AutoSize = true, TabIndex = 2 };
            var cancel = new ThemedButton(Theme) { Name = "SupporterTokenCancel", Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, TabIndex = 3 };
            confirm.Click += delegate {
                if (activating) return;
                SupporterBadgeInfo badge;
                string err;
                if (!SupporterBadgeVerifier.TryVerify(Input.Text, out badge, out err)) {
                    statusLabel.ForeColor = Theme.Error;
                    statusLabel.Text = err;
                    statusLabel.Visible = true;
                    return;
                }
                string norm = SupporterBadgeVerifier.NormalizeTokenInput(Input.Text);
                if (!badge.RequiresDeviceActivation) {
                    VerifiedBadge = badge;
                    NormalizedToken = norm;
                    ActivatedLease = null;
                    ActivatedOffline2faTag = null;
                    ActivatedOffline2faSecret = null;
                    ActivatedOffline2faGroupId = null;
                    ActivatedOffline2faGroupName = null;
                    DialogResult = DialogResult.OK;
                    Close();
                    return;
                }
                activating = true;
                Input.Enabled = false;
                confirm.Enabled = false;
                cancel.Enabled = false;
                statusLabel.ForeColor = Theme.Muted;
                statusLabel.Text = "正在联网绑定本机设备名额…";
                statusLabel.Visible = true;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate {
                    SupporterActivationResult res = SupporterActivationClient.Activate(norm);
                    try {
                        if (!IsDisposed && IsHandleCreated) {
                            BeginInvoke((MethodInvoker)delegate {
                                activating = false;
                                if (IsDisposed) return;
                                Input.Enabled = true;
                                confirm.Enabled = true;
                                cancel.Enabled = true;
                                if (res != null && res.Success) {
                                    VerifiedBadge = badge.WithBinding(res.UsedDevices, res.MaxDevices);
                                    NormalizedToken = norm;
                                    ActivatedLease = res.Lease;
                                    ActivatedOffline2faTag = res.Offline2faTag;
                                    ActivatedOffline2faSecret = res.Offline2faSecret;
                                    ActivatedOffline2faGroupId = res.Offline2faGroupId;
                                    ActivatedOffline2faGroupName = res.Offline2faGroupName;
                                    DialogResult = DialogResult.OK;
                                    Close();
                                } else {
                                    statusLabel.ForeColor = Theme.Error;
                                    statusLabel.Text = res != null ? res.Message : "激活失败，请稍后重试。";
                                    statusLabel.Visible = true;
                                    if (res != null && res.ErrorCode == "revoked") {
                                        var cur = DeviceSettings.Current;
                                        if (cur != null && String.Equals(SupporterBadgeVerifier.NormalizeTokenInput(cur.SupporterToken), norm, StringComparison.Ordinal)) {
                                            var next = cur.Clone();
                                            ControlCenterForm.ClearOffline2fa(next);
                                            try { DeviceSettings.SaveConfiguration(next); } catch (Exception ex) { SafeDiagnostic.Transition("supporter_dialog", "clear_2fa:" + ex.GetType().Name); }
                                        }
                                    }
                                }
                            });
                        }
                    } catch (InvalidOperationException) {
                        activating = false;
                    }
                });
            };
            Input.TextChanged += delegate {
                if (!activating && statusLabel.Visible) statusLabel.Visible = false;
            };
            buttons.Controls.AddRange(new Control[] { confirm, cancel });

            layout.Controls.Add(card, 0, 0);
            layout.Controls.Add(statusLabel, 0, 1);
            layout.Controls.Add(buttons, 0, 2);
            Controls.Add(layout);
            AcceptButton = confirm;
            CancelButton = cancel;
            ActiveControl = Input;
            ConfigureLayout(layout, buttons, delegate(int width) { return card.Padding.Vertical + card.Margin.Vertical + 136; });
        }
    }

    // Inner AutoScroll host that eliminates Win32 ScrollWindowEx dirty-blit tearing during scroll/drag.
    internal sealed class FluentScrollInnerPanel : BufferedPanel {
        const int WM_SIZE = 0x0005;
        const int WM_SETREDRAW = 0x000B;
        const int WM_VSCROLL = 0x0115;
        const int WM_MOUSEWHEEL = 0x020A;
        const int WM_KEYUP = 0x0101;
        const int WS_CLIPCHILDREN = 0x02000000;
        const int WS_CLIPSIBLINGS = 0x04000000;
        const uint RDW_INVALIDATE = 0x0001;
        const uint RDW_ERASE = 0x0004;
        const uint RDW_ALLCHILDREN = 0x0080;
        const uint RDW_UPDATENOW = 0x0100;

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

        readonly Timer scrollRepaintTimer = new Timer { Interval = 36 };
        readonly Timer wheelScrollTimer = new Timer { Interval = 14 };
        long lastScrollRepaintMs;
        long lastWheelCommitMs;
        bool hasPendingWheelScroll;
        int pendingWheelTargetY;
        int wheelDeltaRemainder;
        bool suppressScrollRedraw;
        internal float DpiScale { get; set; }
        internal bool ExternalRedrawLocked { get; set; }
        internal int ScrollRepaintTriggerCount { get; private set; }
        internal bool IsWheelScrolling { get { return hasPendingWheelScroll || wheelScrollTimer.Enabled; } }
        internal event Action ViewportScrolled;

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.Style |= WS_CLIPSIBLINGS | WS_CLIPCHILDREN;
                return cp;
            }
        }

        static long NowMs() {
            return System.Diagnostics.Stopwatch.GetTimestamp() * 1000L / Math.Max(1L, System.Diagnostics.Stopwatch.Frequency);
        }

        internal FluentScrollInnerPanel() {
            DpiScale = 1f;
            scrollRepaintTimer.Tick += delegate {
                FlushScrollRepaint(false);
            };
            wheelScrollTimer.Tick += delegate {
                wheelScrollTimer.Stop();
                if (!hasPendingWheelScroll) return;
                int nextY = pendingWheelTargetY;
                hasPendingWheelScroll = false;
                lastWheelCommitMs = NowMs();
                ScrollToY(nextY, true);
            };
        }

        internal void CancelPendingWheelScroll() {
            wheelScrollTimer.Stop();
            hasPendingWheelScroll = false;
            wheelDeltaRemainder = 0;
        }

        internal bool HandleMouseWheelDelta(int wheelDelta) {
            if (IsDisposed || Disposing || wheelDelta == 0) return false;
            int contentH = Math.Max(DisplayRectangle.Height, AutoScrollMinSize.Height);
            int max = Math.Max(0, contentH - Math.Max(1, ClientSize.Height));
            if (max <= 0) return false;
            wheelDeltaRemainder += wheelDelta;
            int lines = SystemInformation.MouseWheelScrollLines;
            float scale = Math.Max(1f, DpiScale);
            float stepPerDetent = lines < 0 ? Math.Max(48f, ClientSize.Height * 0.85f) : Math.Max(1, lines) * 20f * scale;
            double rawPx = -(wheelDeltaRemainder / 120.0) * stepPerDetent;
            int movePx = (int)Math.Truncate(rawPx);
            if (movePx == 0) return true;
            wheelDeltaRemainder -= (int)Math.Round((-movePx / stepPerDetent) * 120.0);
            int baseY = hasPendingWheelScroll ? pendingWheelTargetY : Math.Max(0, -AutoScrollPosition.Y);
            int nextY = Math.Max(0, Math.Min(max, baseY + movePx));
            if (nextY == baseY) {
                wheelDeltaRemainder = 0;
                return true;
            }
            long now = NowMs();
            if (lastWheelCommitMs == 0 || now - lastWheelCommitMs >= 14L) {
                hasPendingWheelScroll = false;
                wheelScrollTimer.Stop();
                lastWheelCommitMs = now;
                ScrollToY(nextY, true);
            } else {
                pendingWheelTargetY = nextY;
                hasPendingWheelScroll = true;
                if (!wheelScrollTimer.Enabled) wheelScrollTimer.Start();
            }
            return true;
        }

        void FlushScrollRepaint(bool updateNow) {
            scrollRepaintTimer.Stop();
            lastScrollRepaintMs = NowMs();
            ScrollRepaintTriggerCount++;
            if (!IsDisposed && !Disposing && IsHandleCreated && Visible && !ExternalRedrawLocked) {
                uint flags = RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | (updateNow ? RDW_UPDATENOW : 0u);
                RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, flags);
            }
        }

        internal bool ScrollToY(int nextY, bool repaintNow = true) {
            if (IsDisposed || Disposing) return false;
            int contentH = Math.Max(DisplayRectangle.Height, AutoScrollMinSize.Height);
            int max = Math.Max(0, contentH - Math.Max(1, ClientSize.Height));
            int clamped = Math.Max(0, Math.Min(max, nextY));
            int curY = Math.Max(0, -AutoScrollPosition.Y);
            if (clamped == curY) return false;
            bool lockRedraw = !ExternalRedrawLocked && !suppressScrollRedraw && IsHandleCreated && Visible;
            if (lockRedraw) {
                suppressScrollRedraw = true;
                SendMessage(Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
                try {
                    AutoScrollPosition = new Point(-AutoScrollPosition.X, clamped);
                } finally {
                    SendMessage(Handle, WM_SETREDRAW, new IntPtr(1), IntPtr.Zero);
                    suppressScrollRedraw = false;
                }
            } else {
                AutoScrollPosition = new Point(-AutoScrollPosition.X, clamped);
            }
            if (repaintNow) {
                FlushScrollRepaint(true);
            } else {
                NotifyProgrammaticScroll(false);
            }
            var handler = ViewportScrolled;
            if (handler != null) handler();
            return true;
        }

        internal void NotifyProgrammaticScroll(bool immediate = false) {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            if (immediate) {
                FlushScrollRepaint(true);
                return;
            }
            long now = NowMs();
            if (lastScrollRepaintMs == 0 || now - lastScrollRepaintMs >= 80L) {
                FlushScrollRepaint(false);
                return;
            }
            if (!scrollRepaintTimer.Enabled) scrollRepaintTimer.Start();
        }

        void RaiseScrolled() {
            NotifyProgrammaticScroll(false);
            var handler = ViewportScrolled;
            if (handler != null) handler();
        }

        protected override void OnMouseWheel(MouseEventArgs e) {
            if (!ExternalRedrawLocked && !suppressScrollRedraw && e != null && e.Delta != 0 && HandleMouseWheelDelta(e.Delta)) {
                var handled = e as HandledMouseEventArgs;
                if (handled != null) handled.Handled = true;
                return;
            }
            base.OnMouseWheel(e);
        }

        protected override void WndProc(ref Message m) {
            if (m.Msg == WM_MOUSEWHEEL
                && !ExternalRedrawLocked && !suppressScrollRedraw
                && IsHandleCreated && Visible
                && (VerticalScroll.Visible || AutoScrollMinSize.Height > ClientSize.Height)) {
                int delta = unchecked((short)((long)m.WParam >> 16));
                if (delta != 0 && HandleMouseWheelDelta(delta)) {
                    m.Result = IntPtr.Zero;
                    return;
                }
            }
            if ((m.Msg == WM_VSCROLL || m.Msg == WM_MOUSEWHEEL)
                && !ExternalRedrawLocked && !suppressScrollRedraw
                && IsHandleCreated && Visible
                && (VerticalScroll.Visible || AutoScrollMinSize.Height > ClientSize.Height)) {
                Point before = AutoScrollPosition;
                suppressScrollRedraw = true;
                SendMessage(Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
                try {
                    base.WndProc(ref m);
                } finally {
                    SendMessage(Handle, WM_SETREDRAW, new IntPtr(1), IntPtr.Zero);
                    suppressScrollRedraw = false;
                }
                if (AutoScrollPosition != before) {
                    FlushScrollRepaint(true);
                    var handler = ViewportScrolled;
                    if (handler != null) handler();
                }
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == WM_VSCROLL || m.Msg == WM_MOUSEWHEEL || m.Msg == WM_SIZE || m.Msg == WM_KEYUP) {
                RaiseScrolled();
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                scrollRepaintTimer.Stop();
                scrollRepaintTimer.Dispose();
                wheelScrollTimer.Stop();
                wheelScrollTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // Minimalist auto-hiding translucent capsule scrollbar with zero permanent background track.
    internal sealed class FluentOverlayScrollBar : Control {
        const int WS_CLIPSIBLINGS = 0x04000000;
        readonly FluentScrollInnerPanel target;
        ThemePalette palette;
        bool dark;
        float dpiScale = 1f;
        readonly SpringChannel opacityT = new SpringChannel(0f, new SpringParams(260f, 0.96f, 0.008f, 0.02f));
        readonly SpringChannel widthT = new SpringChannel(0f, new SpringParams(380f, 0.88f, 0.005f, 0.02f));
        readonly Timer dragScrollTimer = new Timer { Interval = 14 };
        object motionHandle;
        bool hovered;
        bool dragging;
        bool hasPendingDragScroll;
        int pendingDragScrollY;
        long lastDragCommitMs;
        int dragStartY;
        int dragStartScrollY;
        float idleSeconds;
        bool alwaysShowScrollbar;
        RectangleF lastThumbRect;

        internal bool IsDragging { get { return dragging; } }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.Style |= WS_CLIPSIBLINGS;
                return cp;
            }
        }

        static long NowMs() {
            return System.Diagnostics.Stopwatch.GetTimestamp() * 1000L / Math.Max(1L, System.Diagnostics.Stopwatch.Frequency);
        }

        static bool ReadAlwaysShowScrollbars() {
            try {
                object val = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Accessibility", "DynamicScrollbars", 1);
                return val is int && (int)val == 0;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("overlay_scrollbar", "pref_read_err:" + ex.GetType().Name);
                return false;
            }
        }

        internal FluentOverlayScrollBar(FluentScrollInnerPanel target, ThemePalette palette, bool dark, float dpiScale) {
            this.target = target;
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.dpiScale = Math.Max(1f, dpiScale);
            this.alwaysShowScrollbar = ReadAlwaysShowScrollbars();
            TabStop = false;
            Visible = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = this.palette.WindowBackground;
            Cursor = NativeCursors.Hand;
            dragScrollTimer.Tick += delegate {
                dragScrollTimer.Stop();
                CommitPendingDragScroll();
            };
        }

        void CommitPendingDragScroll() {
            if (!hasPendingDragScroll) return;
            int nextY = pendingDragScrollY;
            hasPendingDragScroll = false;
            lastDragCommitMs = NowMs();
            SetScrollY(nextY);
        }

        void ScheduleDragScrollY(int nextY) {
            if (target == null || target.IsDisposed) return;
            int clamped = Math.Max(0, Math.Min(GetMaxScroll(), nextY));
            int baseline = hasPendingDragScroll ? pendingDragScrollY : GetCurrentScrollY();
            if (clamped == baseline) return;
            long now = NowMs();
            if (lastDragCommitMs == 0 || now - lastDragCommitMs >= 14L) {
                hasPendingDragScroll = false;
                dragScrollTimer.Stop();
                lastDragCommitMs = now;
                SetScrollY(clamped);
            } else {
                pendingDragScrollY = clamped;
                hasPendingDragScroll = true;
                if (!dragScrollTimer.Enabled) dragScrollTimer.Start();
            }
        }

        void FinishDrag(bool updateHoverFromCursor) {
            if (!dragging) return;
            dragScrollTimer.Stop();
            CommitPendingDragScroll();
            dragging = false;
            if (Capture) Capture = false;
            if (updateHoverFromCursor && !IsDisposed && IsHandleCreated) {
                bool inside = ClientRectangle.Contains(PointToClient(Cursor.Position));
                if (!inside) {
                    hovered = false;
                    widthT.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated);
                }
            } else if (!updateHoverFromCursor) {
                hovered = false;
                widthT.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated);
            }
            EnsureMotion();
            Invalidate();
        }

        internal void ApplyTheme(ThemePalette nextPalette, bool isDark, float nextScale) {
            palette = nextPalette ?? ThemePalette.Current(isDark);
            dark = isDark;
            dpiScale = Math.Max(1f, nextScale);
            alwaysShowScrollbar = ReadAlwaysShowScrollbars();
            BackColor = palette.WindowBackground;
            if (alwaysShowScrollbar && Visible && opacityT.Target < 0.48f) {
                opacityT.SetTarget(0.48f, false);
            }
            Invalidate();
        }

        internal void PokeVisible() {
            idleSeconds = 0f;
            if (!Visible || VisualDesign.HighContrast) return;
            bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated;
            opacityT.SetTarget(1f, anim);
            if (!opacityT.Settled || idleSeconds < 1.1f) EnsureMotion();
            Invalidate();
        }

        internal void SyncVisibility() {
            if (IsDisposed || Disposing || target == null || target.IsDisposed) return;
            if (VisualDesign.HighContrast) {
                if (Visible) Visible = false;
                return;
            }
            int contentH = GetContentHeight();
            int viewH = Math.Max(1, Height);
            bool need = contentH > viewH + 2;
            if (Visible != need) {
                Visible = need;
                if (!need) {
                    StopMotion();
                    opacityT.Snap(0f);
                } else if (alwaysShowScrollbar && opacityT.Value < 0.48f) {
                    opacityT.Snap(0.48f);
                }
            }
            if (need) Invalidate();
        }

        int GetContentHeight() {
            if (target == null || target.IsDisposed) return 0;
            return Math.Max(target.DisplayRectangle.Height, target.AutoScrollMinSize.Height);
        }

        int GetMaxScroll() {
            return Math.Max(0, GetContentHeight() - Math.Max(1, target != null ? target.ClientSize.Height : Height));
        }

        int GetCurrentScrollY() {
            if (target == null || target.IsDisposed) return 0;
            int raw = -target.AutoScrollPosition.Y;
            int max = GetMaxScroll();
            return Math.Max(0, Math.Min(max, raw));
        }

        void SetScrollY(int nextY) {
            if (target == null || target.IsDisposed) return;
            int max = GetMaxScroll();
            int clamped = Math.Max(0, Math.Min(max, nextY));
            if (target.ScrollToY(clamped, true)) {
                Invalidate();
                if (IsHandleCreated && Visible) Update();
            }
        }

        RectangleF ComputeThumbRect(float lw, float lh) {
            int contentH = Math.Max(1, GetContentHeight());
            int viewH = Math.Max(1, target != null ? target.ClientSize.Height : Height);
            if (contentH <= viewH + 1) return RectangleF.Empty;
            float padY = 4f;
            float trackH = Math.Max(16f, lh - padY * 2f);
            float thumbH = Math.Max(30f, trackH * (viewH / (float)contentH));
            if (thumbH > trackH) thumbH = trackH;
            int maxScroll = Math.Max(1, contentH - viewH);
            float frac = GetCurrentScrollY() / (float)maxScroll;
            float thumbY = padY + frac * (trackH - thumbH);
            float wt = Math.Max(0f, Math.Min(1f, widthT.Value));
            float thick = 4f + 2.5f * wt;
            float rightMargin = 2.5f;
            return new RectangleF(Math.Max(0.5f, lw - rightMargin - thick), thumbY, thick, thumbH);
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing || !Visible) {
                    motionHandle = null;
                    return false;
                }
                if (hovered || dragging) {
                    idleSeconds = 0f;
                    opacityT.SetTarget(1f, true);
                } else {
                    idleSeconds += Math.Min(0.05f, Math.Max(0.001f, dt));
                    if (idleSeconds >= 1.15f) {
                        opacityT.SetTarget(alwaysShowScrollbar ? 0.48f : 0f, true);
                    }
                }
                bool a1 = opacityT.Step(dt);
                bool a2 = widthT.Step(dt);
                Invalidate();
                bool keep = a1 || a2 || hovered || dragging || idleSeconds < 1.25f;
                if (!keep) motionHandle = null;
                return keep;
            });
        }

        void StopMotion() {
            if (motionHandle != null) {
                SharedMotionDriver.Unsubscribe(motionHandle);
                motionHandle = null;
            }
        }

        protected override void OnMouseEnter(EventArgs e) {
            base.OnMouseEnter(e);
            hovered = true;
            idleSeconds = 0f;
            bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated;
            opacityT.SetTarget(1f, anim);
            widthT.SetTarget(1f, anim);
            EnsureMotion();
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e) {
            base.OnMouseLeave(e);
            if (!dragging) {
                hovered = false;
                widthT.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated);
                EnsureMotion();
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (target != null && !target.IsDisposed) target.CancelPendingWheelScroll();
            float sc = Math.Max(1f, dpiScale);
            float py = e.Y / sc;
            float lw = Width / sc, lh = Height / sc;
            var thumb = ComputeThumbRect(lw, lh);
            if (thumb.IsEmpty) return;
            if (py >= thumb.Top - 4f && py <= thumb.Bottom + 4f) {
                lastDragCommitMs = 0;
                hasPendingDragScroll = false;
                dragScrollTimer.Stop();
                dragging = true;
                dragStartY = e.Y;
                dragStartScrollY = GetCurrentScrollY();
                Capture = true;
                PokeVisible();
            } else {
                float padY = 4f;
                float trackH = Math.Max(16f, lh - padY * 2f);
                float usable = Math.Max(1f, trackH - thumb.Height);
                float frac = Math.Max(0f, Math.Min(1f, (py - padY - thumb.Height / 2f) / usable));
                SetScrollY((int)Math.Round(frac * GetMaxScroll()));
                PokeVisible();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e) {
            if (target != null && !target.IsDisposed && e != null && e.Delta != 0 && target.HandleMouseWheelDelta(e.Delta)) {
                var handled = e as HandledMouseEventArgs;
                if (handled != null) handled.Handled = true;
                PokeVisible();
                return;
            }
            base.OnMouseWheel(e);
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            base.OnMouseMove(e);
            if (!dragging) return;
            float sc = Math.Max(1f, dpiScale);
            float lh = Height / sc;
            var thumb = ComputeThumbRect(Width / sc, lh);
            float padY = 4f;
            float usable = Math.Max(1f, (lh - padY * 2f) - thumb.Height);
            float deltaLogical = (e.Y - dragStartY) / sc;
            int nextScroll = dragStartScrollY + (int)Math.Round((deltaLogical / usable) * GetMaxScroll());
            ScheduleDragScrollY(nextScroll);
        }

        protected override void OnMouseUp(MouseEventArgs e) {
            base.OnMouseUp(e);
            if (dragging) {
                FinishDrag(true);
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e) {
            base.OnMouseCaptureChanged(e);
            if (dragging && !Capture) {
                FinishDrag(false);
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e) {
            // Fully drawn inside OnPaint with parent window background — zero permanent white track.
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            g.Clear(palette.WindowBackground);
            float alphaT = Math.Max(0f, Math.Min(1f, opacityT.Value));
            if (alphaT <= 0.01f || !Visible) return;
            float sc = Math.Max(1f, dpiScale);
            var st = g.Save();
            g.ScaleTransform(sc, sc);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float lw = Width / sc, lh = Height / sc;
                lastThumbRect = ComputeThumbRect(lw, lh);
                if (lastThumbRect.IsEmpty) return;
                float wt = Math.Max(0f, Math.Min(1f, widthT.Value));
                int baseAlpha = dark ? 115 : 95;
                int hovAlpha = dark ? 190 : 165;
                int alpha = Math.Max(0, Math.Min(255, (int)Math.Round((baseAlpha + (hovAlpha - baseAlpha) * wt) * alphaT)));
                Color thumbCol = Color.FromArgb(alpha, dark ? Color.FromArgb(220, 226, 238) : Color.FromArgb(90, 102, 120));
                CompactRenderer.Fill(g, lastThumbRect, thumbCol, lastThumbRect.Width / 2f);
            } finally {
                g.Restore(st);
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                dragScrollTimer.Stop();
                dragScrollTimer.Dispose();
                StopMotion();
            }
            base.Dispose(disposing);
        }
    }

    // Single-surface offscreen snapshot compositor for tear-free, ghost-free 144Hz page transitions.
    internal sealed class PageTransitionOverlay : Control {
        Bitmap oldFrame;
        Bitmap newFrame;
        Color bgColor;
        float progress;
        float slidePx;
        internal event EventHandler InteractionInterrupted;

        internal PageTransitionOverlay() {
            TabStop = false;
            Visible = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            base.OnMouseDown(e);
            var h = InteractionInterrupted;
            if (h != null) h(this, EventArgs.Empty);
        }

        protected override void OnMouseWheel(MouseEventArgs e) {
            base.OnMouseWheel(e);
            var h = InteractionInterrupted;
            if (h != null) h(this, EventArgs.Empty);
        }

        internal void BeginOldFrame(Bitmap snapshot, Color background) {
            ClearFrames();
            oldFrame = snapshot;
            bgColor = background;
            progress = 0f;
            BackColor = background;
        }

        internal void SetNewFrame(Bitmap snapshot, float slideOffsetPx) {
            if (newFrame != null) { newFrame.Dispose(); newFrame = null; }
            newFrame = snapshot;
            slidePx = slideOffsetPx;
            progress = 0f;
            Invalidate();
        }

        internal void SetProgress(float p) {
            progress = Math.Max(0f, Math.Min(1f, p));
            Invalidate();
        }

        internal void ClearFrames() {
            if (oldFrame != null) { oldFrame.Dispose(); oldFrame = null; }
            if (newFrame != null) { newFrame.Dispose(); newFrame = null; }
            progress = 0f;
        }

        protected override void OnPaintBackground(PaintEventArgs e) {
            // Paint whole frame cleanly inside OnPaint.
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            var prevComp = g.CompositingQuality;
            var prevInterp = g.InterpolationMode;
            var prevPix = g.PixelOffsetMode;
            try {
                g.CompositingQuality = CompositingQuality.HighSpeed;
                g.InterpolationMode = InterpolationMode.Low;
                g.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                g.Clear(bgColor);
                float t = Math.Max(0f, Math.Min(1f, progress));
                if (oldFrame != null && newFrame == null) {
                    g.DrawImageUnscaled(oldFrame, 0, 0);
                    return;
                }
                if (oldFrame != null) {
                    int dyOld = -(int)Math.Round(t * slidePx * 0.35f);
                    g.DrawImageUnscaled(oldFrame, 0, dyOld);
                }
                if (newFrame != null) {
                    float smoothAlpha = t * t * (3f - 2f * t);
                    if (smoothAlpha > 0.01f) {
                        using (var ia = new System.Drawing.Imaging.ImageAttributes()) {
                            var cm = new System.Drawing.Imaging.ColorMatrix();
                            cm.Matrix33 = smoothAlpha;
                            ia.SetColorMatrix(cm, System.Drawing.Imaging.ColorMatrixFlag.Default, System.Drawing.Imaging.ColorAdjustType.Bitmap);
                            int dyNew = (int)Math.Round((1f - t) * slidePx);
                            g.DrawImage(newFrame, new Rectangle(0, dyNew, newFrame.Width, newFrame.Height), 0, 0, newFrame.Width, newFrame.Height, GraphicsUnit.Pixel, ia);
                        }
                    }
                }
            } finally {
                g.CompositingQuality = prevComp;
                g.InterpolationMode = prevInterp;
                g.PixelOffsetMode = prevPix;
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing) ClearFrames();
            base.Dispose(disposing);
        }
    }

    // Strict purpose enum for 33-slider-snap magnetic detent slider:
    // ONLY allowed for discrete DPI stages and low-battery thresholds; continuous volume sliders are excluded by design.
    internal enum MagneticSnapPurpose {
        DpiStage = 0,
        LowBatteryThreshold = 1
    }

    // XiaXia 33-slider-snap magnetic detent slider:
    // - Drag updates live visual preview only (PreviewChanged) and NEVER commits mid-drag.
    // - Releasing pointer commits exactly once (Committed).
    // - Emits ceramic detent micro-sound (or free click fallback) when snapping across stops.
    // - Stops SharedMotionDriver subscription immediately once settled (0% idle CPU).
    internal sealed class MagneticSnapSlider : Control {
        readonly MagneticSnapPurpose purpose;
        readonly int[] stops;
        readonly string unitSuffix;
        readonly ThemePalette palette;
        readonly bool dark;
        readonly float dpi;
        readonly SpringChannel thumbRatio;
        readonly SpringChannel pressT = new SpringChannel(0f, SpringParams.SliderSnap);
        object motionHandle;
        int committedIndex;
        int previewIndex;
        bool dragging;
        bool hovered;
        float dragRawRatio;

        internal event EventHandler<int> PreviewChanged;
        internal event EventHandler<int> Committed;

        internal MagneticSnapPurpose Purpose { get { return purpose; } }
        internal bool IsMagneticSnapAllowed { get { return purpose == MagneticSnapPurpose.DpiStage || purpose == MagneticSnapPurpose.LowBatteryThreshold; } }
        internal int CommittedIndex { get { return committedIndex; } }
        internal int PreviewIndex { get { return previewIndex; } }
        internal int CommittedValue { get { return stops[committedIndex]; } }
        internal int PreviewValue { get { return stops[previewIndex]; } }
        internal bool IsDragging { get { return dragging; } }
        internal bool IsAnimating { get { return motionHandle != null; } }
        internal float VisualRatio { get { return thumbRatio.Value; } }

        internal MagneticSnapSlider(MagneticSnapPurpose purpose, int[] discreteStops, int initialValue, string unitSuffix, ThemePalette palette, bool dark, float dpi = 1f) {
            if (purpose != MagneticSnapPurpose.DpiStage && purpose != MagneticSnapPurpose.LowBatteryThreshold) {
                throw new ArgumentOutOfRangeException("purpose", "Magnetic snap is only permitted for DPI stages and low-battery thresholds.");
            }
            if (discreteStops == null || discreteStops.Length < 2) {
                throw new ArgumentException("MagneticSnapSlider requires at least 2 discrete stops.", "discreteStops");
            }
            this.purpose = purpose;
            this.stops = (int[])discreteStops.Clone();
            this.unitSuffix = unitSuffix ?? "";
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);

            committedIndex = NearestStopIndexForValue(this.stops, initialValue);
            previewIndex = committedIndex;
            float initRatio = StopRatio(committedIndex, this.stops.Length);
            dragRawRatio = initRatio;
            thumbRatio = new SpringChannel(initRatio, SpringParams.SliderSnap);

            TabStop = true;
            Cursor = NativeCursors.Hand;
            AccessibleRole = AccessibleRole.Slider;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            Size = ControlCenterTokens.Sz(214, 34, this.dpi);
            BackColor = VisualDesign.HighContrast ? SystemColors.Window : this.palette.Card;
        }

        internal static int NearestStopIndexForValue(int[] values, int target) {
            if (values == null || values.Length == 0) return 0;
            int bestIdx = 0;
            int bestDiff = Math.Abs(values[0] - target);
            for (int i = 1; i < values.Length; i++) {
                int diff = Math.Abs(values[i] - target);
                if (diff < bestDiff) {
                    bestDiff = diff;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        internal static float StopRatio(int index, int stopCount) {
            if (stopCount <= 1) return 0f;
            int clamped = Math.Max(0, Math.Min(stopCount - 1, index));
            return clamped / (float)(stopCount - 1);
        }

        internal static int NearestStopIndexForRatio(float ratio, int stopCount) {
            if (stopCount <= 1) return 0;
            float c = Math.Max(0f, Math.Min(1f, ratio));
            return Math.Max(0, Math.Min(stopCount - 1, (int)Math.Round(c * (stopCount - 1))));
        }

        // Pure 33-slider-snap magnetic attraction curve: pulls pointer softly toward nearest detent.
        internal static float ComputeMagneticVisualRatio(float rawRatio, int stopCount) {
            float c = Math.Max(0f, Math.Min(1f, rawRatio));
            if (stopCount <= 1) return 0f;
            float spacing = 1f / (stopCount - 1);
            int nearest = NearestStopIndexForRatio(c, stopCount);
            float center = nearest * spacing;
            float delta = c - center;
            float halfSpan = spacing * 0.5f;
            if (halfSpan <= 0.0001f) return center;
            float norm = Math.Max(-1f, Math.Min(1f, delta / halfSpan));
            // Cubic detent gravity: stays magnetically seated near stop, resists lightly until crossing midpoint
            float pulled = norm * norm * norm * 0.62f + norm * 0.14f;
            return Math.Max(0f, Math.Min(1f, center + pulled * halfSpan));
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool a1 = thumbRatio.Step(dt);
                bool a2 = pressT.Step(dt);
                Invalidate();
                bool keep = a1 || a2;
                if (!keep) motionHandle = null;
                return keep;
            });
        }

        void StopMotionImmediate() {
            if (motionHandle != null) {
                SharedMotionDriver.Unsubscribe(motionHandle);
                motionHandle = null;
            }
        }

        float RatioFromClientX(int clientX) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            float lw = Math.Max(20f, Width / scale);
            float trackLeft = 10f;
            float trackRight = Math.Max(trackLeft + 16f, lw - 54f);
            float lx = clientX / scale;
            return Math.Max(0f, Math.Min(1f, (lx - trackLeft) / (trackRight - trackLeft)));
        }

        internal void SimulateDragStart(float ratio) {
            if (!Enabled) return;
            dragging = true;
            bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            pressT.SetTarget(1f, anim);
            UpdateDragPreview(ratio);
        }

        internal void SimulateDragToRatio(float ratio) {
            if (!Enabled || !dragging) return;
            UpdateDragPreview(ratio);
        }

        internal void SimulateDragCancel() {
            if (!dragging) return;
            dragging = false;
            bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            pressT.SetTarget(0f, anim);
            previewIndex = committedIndex;
            float snappedRatio = StopRatio(committedIndex, stops.Length);
            dragRawRatio = snappedRatio;
            thumbRatio.SetTarget(snappedRatio, anim);
            if (!thumbRatio.Settled || !pressT.Settled) EnsureMotion();
            Invalidate();
        }

        internal void SimulateDragRelease() {
            if (!dragging) return;
            dragging = false;
            bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            pressT.SetTarget(0f, anim);
            float snappedRatio = StopRatio(previewIndex, stops.Length);
            thumbRatio.SetTarget(snappedRatio, anim);
            if (!thumbRatio.Settled || !pressT.Settled) EnsureMotion();
            committedIndex = previewIndex;
            Invalidate();
            if (Committed != null) Committed(this, stops[committedIndex]);
        }

        void UpdateDragPreview(float rawRatio) {
            dragRawRatio = Math.Max(0f, Math.Min(1f, rawRatio));
            int nextIdx = NearestStopIndexForRatio(dragRawRatio, stops.Length);
            float visual = ComputeMagneticVisualRatio(dragRawRatio, stops.Length);
            bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            thumbRatio.SetTarget(visual, anim);
            if (!thumbRatio.Settled || !pressT.Settled) EnsureMotion();
            if (nextIdx != previewIndex) {
                previewIndex = nextIdx;
                TactileMicroSoundEngine.TryPlayWithFallback(TactileSoundId.CeramicDetent, TactileSoundId.Click);
                if (PreviewChanged != null) PreviewChanged(this, stops[previewIndex]);
            }
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hovered = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left && Enabled) {
                Focus();
                Capture = true;
                SimulateDragStart(RatioFromClientX(e.X));
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            if (dragging && Enabled) {
                SimulateDragToRatio(RatioFromClientX(e.X));
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left && dragging) {
                if (Enabled) UpdateDragPreview(RatioFromClientX(e.X));
                SimulateDragRelease();
                if (Capture) Capture = false;
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseCaptureChanged(EventArgs e) {
            if (dragging && !Capture) {
                SimulateDragCancel();
            }
            base.OnMouseCaptureChanged(e);
        }

        protected override bool IsInputKey(Keys keyData) {
            if (keyData == Keys.Left || keyData == Keys.Right || keyData == Keys.Home || keyData == Keys.End) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (Enabled && !dragging) {
                int next = committedIndex;
                if (e.KeyCode == Keys.Left) next = Math.Max(0, committedIndex - 1);
                else if (e.KeyCode == Keys.Right) next = Math.Min(stops.Length - 1, committedIndex + 1);
                else if (e.KeyCode == Keys.Home) next = 0;
                else if (e.KeyCode == Keys.End) next = stops.Length - 1;
                if (next != committedIndex) {
                    e.Handled = true;
                    previewIndex = next;
                    committedIndex = next;
                    bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
                    thumbRatio.SetTarget(StopRatio(committedIndex, stops.Length), anim);
                    if (!thumbRatio.Settled) EnsureMotion();
                    TactileMicroSoundEngine.TryPlayWithFallback(TactileSoundId.CeramicDetent, TactileSoundId.Click);
                    Invalidate();
                    if (PreviewChanged != null) PreviewChanged(this, stops[previewIndex]);
                    if (Committed != null) Committed(this, stops[committedIndex]);
                }
            }
            base.OnKeyDown(e);
        }

        protected override void OnLostFocus(EventArgs e) {
            if (dragging) {
                SimulateDragCancel();
                if (Capture) Capture = false;
            }
            Invalidate();
            base.OnLostFocus(e);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) StopMotionImmediate();
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color hostBg = ControlCenterTokens.OpaqueHostColor(this, palette.Card);
            g.Clear(hostBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 32f || lh <= 10f) return;

                float trackLeft = 10f;
                float trackRight = Math.Max(trackLeft + 16f, lw - 54f);
                float trackW = trackRight - trackLeft;
                float trackY = lh / 2f;
                float trackH = 4f;
                var trackRect = new RectangleF(trackLeft, trackY - trackH / 2f, trackW, trackH);

                Color trackCol = VisualDesign.HighContrast ? SystemColors.ControlDark : palette.Track;
                Color accentCol = VisualDesign.HighContrast ? SystemColors.Highlight : palette.Selected;
                CompactRenderer.Fill(g, trackRect, trackCol, trackH / 2f);

                float visRatio = Math.Max(0f, Math.Min(1f, thumbRatio.Value));
                float activeW = Math.Max(0f, trackW * visRatio);
                if (activeW > 1f) {
                    CompactRenderer.Fill(g, new RectangleF(trackLeft, trackY - trackH / 2f, activeW, trackH), accentCol, trackH / 2f);
                }

                // Magnetic stop detents
                for (int i = 0; i < stops.Length; i++) {
                    float sr = StopRatio(i, stops.Length);
                    float sx = trackLeft + trackW * sr;
                    bool reached = sr <= visRatio + 0.01f;
                    bool isPrev = i == previewIndex;
                    float dotR = isPrev ? 3.1f : 2.1f;
                    Color dotCol = VisualDesign.HighContrast
                        ? (reached ? SystemColors.Highlight : SystemColors.WindowText)
                        : (reached ? accentCol : Color.FromArgb(dark ? 120 : 110, palette.Muted));
                    using (var br = new SolidBrush(dotCol)) {
                        g.FillEllipse(br, sx - dotR, trackY - dotR, dotR * 2f, dotR * 2f);
                    }
                }

                // Magnetic thumb with subtle press expand
                float pt = Math.Max(0f, Math.Min(1f, pressT.Value));
                float thumbR = 6.5f + pt * 1.4f + (hovered ? 0.5f : 0f);
                float tx = trackLeft + trackW * visRatio;
                var thumbRect = new RectangleF(tx - thumbR, trackY - thumbR, thumbR * 2f, thumbR * 2f);
                Color thumbFill = VisualDesign.HighContrast ? SystemColors.HighlightText : Color.White;
                using (var tb = new SolidBrush(thumbFill)) g.FillEllipse(tb, thumbRect);
                using (var tp = new Pen(accentCol, dragging ? 2.1f : 1.6f)) g.DrawEllipse(tp, thumbRect);

                string valText = stops[previewIndex].ToString(System.Globalization.CultureInfo.InvariantCulture) + unitSuffix;
                var valRect = new RectangleF(trackRight + 8f, 0f, Math.Max(34f, lw - trackRight - 8f), lh);
                using (CompactRenderer.BeginControlTextSurface(g)) {
                    Color valFg = dragging ? accentCol : palette.Foreground;
                    CompactRenderer.DrawLabel(g, valText, valRect, 11.5f, true, valFg, StringAlignment.Far, StringTrimming.None);
                }

                if (Focused && ShowFocusCues) {
                    CompactRenderer.Outline(g, new RectangleF(0.5f, 0.5f, lw - 1f, lh - 1f), accentCol, 1f);
                }
            } finally { g.Restore(st); }
        }
    }

    // XiaXia 28-volume-braun tactile mute button: damped vertical depression + controlled spring recovery + MuteThud sound.
    // Never optimistically flips Muted on click; enters a brief waiting state until confirmed by real audio readback.
    internal sealed class BraunTactileMuteButton : Control {
        readonly ThemePalette palette;
        readonly bool dark;
        readonly float dpi;
        readonly SpringChannel pressDepth = new SpringChannel(0f, SpringParams.BraunDetent);
        readonly System.Windows.Forms.Timer pendingTimeoutTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        object motionHandle;
        bool isMuted;
        bool isPending;
        bool hovered;
        bool pressed;

        internal event EventHandler MutedToggled;

        internal bool Muted {
            get { return isMuted; }
            set {
                bool changed = isMuted != value || isPending;
                isMuted = value;
                ClearPending();
                if (changed) Invalidate();
            }
        }

        internal bool Pending { get { return isPending; } }
        internal bool IsAnimating { get { return motionHandle != null; } }
        internal float PressDepthPixels { get { return Math.Max(0f, Math.Min(2.4f, pressDepth.Value * 2.0f)); } }

        internal BraunTactileMuteButton(string text, bool muted, ThemePalette palette, bool dark, float dpi = 1f) {
            Text = text ?? "静音"; // hygiene:allow-cjk
            this.isMuted = muted;
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            TabStop = true;
            Cursor = NativeCursors.Hand;
            AccessibleRole = AccessibleRole.PushButton;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            Size = ControlCenterTokens.Sz(96, 30, this.dpi);
            BackColor = VisualDesign.HighContrast ? SystemColors.Window : this.palette.Card;
            pendingTimeoutTimer.Tick += delegate {
                ClearPending();
                Invalidate();
            };
        }

        void ClearPending() {
            isPending = false;
            if (pendingTimeoutTimer.Enabled) pendingTimeoutTimer.Stop();
        }

        internal void ApplyConfirmedState(bool muted, string text = null) {
            isMuted = muted;
            ClearPending();
            if (!String.IsNullOrEmpty(text)) Text = text;
            Invalidate();
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool active = pressDepth.Step(dt);
                Invalidate();
                if (!active) motionHandle = null;
                return active;
            });
        }

        internal void SimulatePressForTest(bool down) {
            pressed = down;
            bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            pressDepth.SetTarget(down ? 1f : 0f, anim);
            if (!pressDepth.Settled) EnsureMotion();
            Invalidate();
        }

        internal void SimulateClickForTest() {
            TriggerToggle();
        }

        void TriggerToggle() {
            if (!Enabled || isPending) return;
            isPending = true;
            pendingTimeoutTimer.Stop();
            if (IsHandleCreated && !IsDisposed) pendingTimeoutTimer.Start();
            TactileMicroSoundEngine.TryPlayWithFallback(TactileSoundId.MuteThud, TactileSoundId.Click);
            Invalidate();
            if (MutedToggled != null) MutedToggled(this, EventArgs.Empty);
        }

        protected override void OnEnabledChanged(EventArgs e) {
            if (!Enabled) {
                pressed = false;
                hovered = false;
                ClearPending();
                pressDepth.Snap(0f);
            }
            Cursor = Enabled ? NativeCursors.Hand : Cursors.Default;
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnMouseEnter(EventArgs e) { if (Enabled) { hovered = true; Invalidate(); } base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) {
            hovered = false;
            pressed = false;
            pressDepth.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            if (!pressDepth.Settled) EnsureMotion();
            Invalidate();
            base.OnMouseLeave(e);
        }
        protected override void OnMouseDown(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left && Enabled && !isPending) {
                Focus();
                pressed = true;
                pressDepth.SetTarget(1f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
                if (!pressDepth.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseDown(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) {
            bool fire = e.Button == MouseButtons.Left && pressed && Enabled && !isPending && ClientRectangle.Contains(e.Location);
            pressed = false;
            pressDepth.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            if (!pressDepth.Settled) EnsureMotion();
            Invalidate();
            base.OnMouseUp(e);
            if (fire) TriggerToggle();
        }
        protected override void OnKeyDown(KeyEventArgs e) {
            if (Enabled && !isPending && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)) {
                e.Handled = true;
                TriggerToggle();
            }
            base.OnKeyDown(e);
        }
        protected override void Dispose(bool disposing) {
            if (disposing) {
                if (motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
                pendingTimeoutTimer.Stop();
                pendingTimeoutTimer.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color hostBg = ControlCenterTokens.OpaqueHostColor(this, palette.Card);
            g.Clear(hostBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 8f || lh <= 8f) return;

                float sinkY = Enabled ? PressDepthPixels : 0f;
                var wellRect = new RectangleF(1f, 2f, lw - 2f, lh - 3f);
                var capRect = new RectangleF(1f, 1f + sinkY, lw - 2f, lh - 3.2f);

                // Recessed Braun housing bevel beneath depressed keycap
                if (!VisualDesign.HighContrast) {
                    CompactRenderer.Fill(g, wellRect, Color.FromArgb(dark ? 90 : 48, Color.Black), 7f);
                }

                Color muteAmber = Color.FromArgb(234, 88, 12);
                Color pendingGold = Color.FromArgb(245, 158, 11);
                Color activeGreen = ThemePalette.LevelColor(90, dark);
                Color capFill;
                if (VisualDesign.HighContrast) {
                    capFill = (Enabled && isMuted) ? SystemColors.Highlight : SystemColors.Window;
                } else if (!Enabled) {
                    capFill = ThemePalette.Blend(palette.Card, palette.RaisedSurface, 45);
                } else if (isPending) {
                    capFill = ThemePalette.Blend(palette.RaisedSurface, pendingGold, dark ? 22 : 14);
                } else if (isMuted) {
                    capFill = ThemePalette.Blend(palette.RaisedSurface, muteAmber, dark ? 44 : 26);
                } else {
                    capFill = hovered ? ThemePalette.Blend(palette.RaisedSurface, palette.Foreground, dark ? 14 : 8) : palette.RaisedSurface;
                }
                if (!VisualDesign.HighContrast && Enabled && sinkY > 0.1f) {
                    capFill = ThemePalette.Blend(capFill, Color.Black, (int)Math.Round(18 * (sinkY / 2.0f)));
                }
                CompactRenderer.Fill(g, capRect, capFill, 6.5f);

                Color borderCol = VisualDesign.HighContrast
                    ? (Enabled ? SystemColors.WindowText : SystemColors.GrayText)
                    : (!Enabled ? Color.FromArgb(dark ? 90 : 80, palette.Border)
                        : isPending ? Color.FromArgb(dark ? 160 : 145, pendingGold)
                        : isMuted ? Color.FromArgb(dark ? 195 : 175, muteAmber) : palette.Border);
                using (var p = VisualDesign.RoundRect(capRect.X, capRect.Y, capRect.Width, capRect.Height, 6.5f))
                using (var pen = new Pen(borderCol, 1f)) g.DrawPath(pen, p);

                // Physical status LED dot
                float ledSz = 6f;
                var ledRect = new RectangleF(capRect.X + 10f, capRect.Y + (capRect.Height - ledSz) / 2f, ledSz, ledSz);
                Color ledCol = VisualDesign.HighContrast
                    ? (!Enabled ? SystemColors.GrayText : isMuted ? SystemColors.HighlightText : SystemColors.WindowText)
                    : (!Enabled ? Color.FromArgb(120, palette.Muted)
                        : isPending ? pendingGold
                        : isMuted ? muteAmber : activeGreen);
                using (var lb = new SolidBrush(ledCol)) g.FillEllipse(lb, ledRect);

                string displayText = isPending ? "切换中…" : Text; // hygiene:allow-cjk
                using (CompactRenderer.BeginControlTextSurface(g)) {
                    Color fg = VisualDesign.HighContrast
                        ? (!Enabled ? SystemColors.GrayText : isMuted ? SystemColors.HighlightText : SystemColors.WindowText)
                        : (!Enabled ? palette.Muted
                            : isPending ? palette.Foreground
                            : isMuted ? (dark ? Color.FromArgb(255, 224, 200) : Color.FromArgb(154, 52, 18)) : palette.Foreground);
                    CompactRenderer.DrawLabel(g, displayText, new RectangleF(ledRect.Right + 6f, capRect.Y, Math.Max(20f, capRect.Width - 28f), capRect.Height), 11.5f, Enabled && isMuted && !isPending, fg, StringAlignment.Near, StringTrimming.EllipsisCharacter);
                }
                if (Focused && ShowFocusCues) {
                    CompactRenderer.Outline(g, new RectangleF(0.5f, 0.5f, lw - 1f, lh - 1f), palette.Accent, 1f);
                }
            } finally { g.Restore(st); }
        }
    }
}
