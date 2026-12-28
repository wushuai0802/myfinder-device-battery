using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Windows.Forms;
using Microsoft.Win32;
using MyFinder.SharedUi;

namespace MyFinderSkinWidget {
    // Fluent-styled theme-aware ContextMenuStrip renderer for the standalone skin widget plugin.
    // Mirrors MyFinder's main ThemedContextMenu: the six frozen v2.3 themes (ThemeTokens6, legacy v2.2 keys
    // migrated), dark/light/auto sync, large font, Win11 rounded corners, hairline border, symmetric hover
    // pill and zero legacy left gutter. Menus opened from WS_EX_NOACTIVATE windows go through
    // NoActivateMenuHost so they dismiss on outside clicks and stay below a MyDockFinder top bar.
    internal static class PluginContextMenu {
        static readonly PluginMenuRenderer SharedRenderer = new PluginMenuRenderer();
        static readonly object FontGate = new object();
        static readonly object SettingsGate = new object();
        const int MaxSettingsFileBytes = 65536;
        static Font normalMenuFont;
        static Font largeMenuFont;

        static DateTime lastMainSettingsWriteUtc = DateTime.MinValue;
        static string cachedTheme = "auto";
        static string cachedStyle = "ocean";
        static bool cachedLargeFont;

        internal static bool? DarkOverrideForTest;
        // Set by the running plugin, so the menu always has the same tone as its windows.
        internal static Func<bool> DarkSource;
        // Set by the running plugin: the resolved ThemeTokens6 key its windows use (snapshot first, then settings file).
        internal static Func<string> ThemeKeySource;
        internal static string StyleOverrideForTest;
        internal static string SettingsPathOverrideForTest;
        internal static bool? HighContrastOverrideForTest;

        static bool IsHighContrast {
            get { return HighContrastOverrideForTest ?? SystemInformation.HighContrast; }
        }

        static PluginContextMenu() {
            AppDomain.CurrentDomain.ProcessExit += delegate { DisposeCachedFonts(); };
            AppDomain.CurrentDomain.DomainUnload += delegate { DisposeCachedFonts(); };
        }

        static void DisposeCachedFonts() {
            lock (FontGate) {
                if (normalMenuFont != null) { normalMenuFont.Dispose(); normalMenuFont = null; }
                if (largeMenuFont != null) { largeMenuFont.Dispose(); largeMenuFont = null; }
            }
        }

        internal static void ResetSettingsCacheForTest() {
            lock (SettingsGate) {
                lastMainSettingsWriteUtc = DateTime.MinValue;
                cachedTheme = "auto";
                cachedStyle = "ocean";
                cachedLargeFont = false;
            }
        }

        [DllImport("dwmapi.dll", PreserveSig = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DataContract]
        sealed class MainThemeProbeDto {
            [DataMember(Name = "Theme")] public string Theme;
            [DataMember(Name = "ThemeStyle")] public string ThemeStyle;
            [DataMember(Name = "FontSize")] public string FontSize;
        }

        internal struct MenuPalette {
            internal Color Card;
            internal Color Border;
            internal Color Foreground;
            internal Color Muted;
            internal Color Selected;
        }

        static void RefreshMainSettingsCache() {
            lock (SettingsGate) {
                try {
                    string path;
                    if (!String.IsNullOrEmpty(SettingsPathOverrideForTest)) {
                        path = SettingsPathOverrideForTest;
                    } else {
                        string dataDir = Environment.GetEnvironmentVariable("MYFINDER_DATA_DIR");
                        if (String.IsNullOrWhiteSpace(dataDir)) {
                            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                            if (String.IsNullOrWhiteSpace(localAppData)) return;
                            dataDir = Path.Combine(localAppData, "MyFinderDeviceBattery");
                        }
                        if (!Directory.Exists(dataDir)) return;
                        path = Path.Combine(dataDir, "audio-settings.json");
                    }
                    if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
                    FileAttributes attrs = File.GetAttributes(path);
                    if ((attrs & FileAttributes.Directory) != 0 || ((attrs & FileAttributes.ReparsePoint) != 0 && !SkinSecurity.IsCloudPlaceholderReparsePoint(path))) return;
                    var info = new FileInfo(path);
                    if (info.Length <= 0 || info.Length > MaxSettingsFileBytes) return;
                    DateTime wt = info.LastWriteTimeUtc;
                    if (wt == lastMainSettingsWriteUtc) return;
                    byte[] raw;
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                        if (fs.Length <= 0 || fs.Length > MaxSettingsFileBytes) return;
                        using (var ms = new MemoryStream((int)Math.Min(fs.Length, MaxSettingsFileBytes))) {
                            var buf = new byte[4096];
                            int total = 0;
                            int read;
                            while ((read = fs.Read(buf, 0, Math.Min(buf.Length, MaxSettingsFileBytes + 1 - total))) > 0) {
                                total += read;
                                if (total > MaxSettingsFileBytes) return;
                                ms.Write(buf, 0, read);
                            }
                            if (total == 0) return;
                            raw = ms.ToArray();
                        }
                    }
                    int start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                    var ser = new DataContractJsonSerializer(typeof(MainThemeProbeDto));
                    using (var ms = new MemoryStream(raw, start, raw.Length - start, false)) {
                        var dto = ser.ReadObject(ms) as MainThemeProbeDto;
                        if (dto != null) {
                            cachedTheme = !String.IsNullOrWhiteSpace(dto.Theme) ? dto.Theme.Trim().ToLowerInvariant() : "auto";
                            cachedStyle = !String.IsNullOrWhiteSpace(dto.ThemeStyle) ? dto.ThemeStyle.Trim().ToLowerInvariant() : "ocean";
                            cachedLargeFont = String.Equals(dto.FontSize, "large", StringComparison.OrdinalIgnoreCase);
                            lastMainSettingsWriteUtc = wt;
                        }
                    }
                } catch (Exception ex) {
                    Debug.WriteLine("PluginContextMenu.RefreshMainSettingsCache: " + ex.Message);
                }
            }
        }

        // The main app's own theme setting, or the Windows setting when it says "auto". Used while the main app is not connected.
        internal static bool ResolveMainAppDark() {
            RefreshMainSettingsCache();
            string theme;
            lock (SettingsGate) theme = cachedTheme;
            if (theme == "dark") return true;
            if (theme == "light") return false;
            return IsSystemDark();
        }

        // The raw ThemeStyle from the main app's audio-settings.json (v2.3 six-theme key or a legacy v2.2 key).
        internal static string ResolveMainAppThemeStyle() {
            RefreshMainSettingsCache();
            lock (SettingsGate) return cachedStyle;
        }

        static bool IsSystemDark() {
            try {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false)) {
                    if (key != null) {
                        object v = key.GetValue("AppsUseLightTheme") ?? key.GetValue("SystemUsesLightTheme");
                        if (v is int) return ((int)v) == 0;
                    }
                }
            } catch (Exception ex) {
                Debug.WriteLine("PluginContextMenu.IsSystemDark: " + ex.Message);
            }
            return true;
        }

        static bool ResolveDark(out string styleKey, out bool largeFont) {
            RefreshMainSettingsCache();
            string fileStyle;
            lock (SettingsGate) {
                fileStyle = cachedStyle;
                largeFont = cachedLargeFont;
            }
            var themeSource = ThemeKeySource;
            styleKey = !String.IsNullOrEmpty(StyleOverrideForTest) ? StyleOverrideForTest : themeSource != null ? themeSource() : fileStyle;
            if (DarkOverrideForTest.HasValue) return DarkOverrideForTest.Value;
            var source = DarkSource;
            return source != null ? source() : ResolveMainAppDark();
        }

        internal static int ResolveDwmCornerPreference(string themeKey, bool highContrast) {
            if (highContrast) return 0; // DWMWCP_DEFAULT
            return ThemeTokens6.Normalize(themeKey) == ThemeTokens6.Nothing ? 1 : 2; // DWMWCP_DONOTROUND : DWMWCP_ROUND
        }

        internal static Color ResolveMenuBorderColor(ThemeTokenSet tokens, bool highContrast) {
            if (highContrast) return SystemColors.WindowText;
            if (tokens == null) tokens = ThemeTokens6.Get(ThemeTokens6.DefaultKey, false);
            Color surface = tokens.OpaqueSurface;
            bool dark = tokens.IsNight;
            string key = tokens.Key;
            Color border;
            if (key == ThemeTokens6.Mica) {
                border = ThemeTokens6.Composite(dark ? Color.FromArgb(105, 118, 162, 210) : Color.FromArgb(110, 122, 160, 198), surface);
            } else if (key == ThemeTokens6.Neumorphic) {
                border = ThemeTokens6.Composite(dark ? Color.FromArgb(58, 220, 232, 246) : Color.FromArgb(58, 30, 48, 74), surface);
            } else if (key == ThemeTokens6.Nothing) {
                border = ThemeTokens6.Composite(Color.FromArgb(dark ? 88 : 135, tokens.Ink), surface);
            } else {
                border = tokens.Get(ThemeColor.WindowBorder);
                if (border.A == 0) border = tokens.Get(ThemeColor.CardBorder);
                if (border.A == 0) border = tokens.Get(ThemeColor.Rule);
                border = ThemeTokens6.Composite(border, surface);
            }
            // Glass and soft themes carry near-invisible hairlines; a menu over arbitrary windows needs a readable edge.
            if (ThemeTokens6.ContrastRatio(border, surface) < 1.25) {
                border = ThemeTokens6.Composite(Color.FromArgb(dark ? 70 : 46, tokens.Ink), surface);
            }
            return border;
        }

        static ThemeTokenSet ResolveTokens(out bool dark, out bool largeFont) {
            string styleKey;
            dark = ResolveDark(out styleKey, out largeFont);
            return ThemeTokens6.Get(ThemeTokens6.Normalize(styleKey), dark);
        }

        // Menu colours straight from the frozen S1-Style-Preview-v2 tokens of the active theme and tone.
        internal static MenuPalette PaletteFor(string themeKey, bool dark) {
            ThemeTokenSet t = ThemeTokens6.Get(ThemeTokens6.Normalize(themeKey), dark);
            Color surface = t.OpaqueSurface;
            Color border = ResolveMenuBorderColor(t, false);
            Color ink = ThemeTokens6.MeetsAa(t.Ink, surface) ? t.Ink : ThemeTokens6.BestInk(surface, Color.FromArgb(255, 20, 24, 30), Color.FromArgb(255, 245, 247, 250));
            Color muted = ThemeTokens6.MeetsAaLarge(ThemeTokens6.Composite(t.SubInk, surface), surface) ? ThemeTokens6.Composite(t.SubInk, surface) : ink;
            Color accent = ThemeTokens6.Composite(t.Accent, surface);
            if (!ThemeTokens6.MeetsAaLarge(accent, surface)) accent = ink;
            return new MenuPalette { Card = surface, Border = border, Foreground = ink, Muted = muted, Selected = accent };
        }

        internal static MenuPalette ResolvePalette(out bool dark, out bool largeFont) {
            string styleKey;
            dark = ResolveDark(out styleKey, out largeFont);
            if (IsHighContrast) {
                return new MenuPalette {
                    Card = SystemColors.Menu,
                    Border = SystemColors.WindowText,
                    Foreground = SystemColors.MenuText,
                    Muted = SystemColors.GrayText,
                    Selected = SystemColors.Highlight
                };
            }
            return PaletteFor(styleKey, dark);
        }

        static Font MenuFontFor(bool large) {
            lock (FontGate) {
                if (large) {
                    if (largeMenuFont == null) largeMenuFont = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Regular, GraphicsUnit.Point);
                    return largeMenuFont;
                }
                if (normalMenuFont == null) normalMenuFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
                return normalMenuFont;
            }
        }

        static bool HasCheckableItems(ToolStripItemCollection items) {
            if (items == null) return false;
            foreach (ToolStripItem item in items) {
                var mi = item as ToolStripMenuItem;
                if (mi != null && (mi.Checked || mi.CheckOnClick)) return true;
            }
            return false;
        }

        internal static void Apply(ContextMenuStrip menu) {
            if (menu == null || menu.IsDisposed) return;
            menu.ShowImageMargin = false;
            menu.ShowCheckMargin = HasCheckableItems(menu.Items);
            menu.Padding = new Padding(0, 5, 0, 5);
            menu.DropShadowEnabled = true;
            menu.Renderer = SharedRenderer;
            menu.Opening -= HandleMenuOpening;
            menu.Opening += HandleMenuOpening;
            menu.HandleCreated -= HandleMenuHandleCreated;
            menu.HandleCreated += HandleMenuHandleCreated;
            SyncMenuTheme(menu);
        }

        // D2 placement before the menu exists on screen: inside the work area, below the host's reported safe top
        // inset (MyDockFinder top bar, bar.Bottom + 4 px) and 16 px below a cursor in the top strip.
        internal static Point ComputeShowPoint(Point cursor, Size menuSize, Rectangle screenBounds, Rectangle workArea, int safeTopInsetPx) {
            Rectangle? reportedBar = null;
            int inset = Math.Max(0, Math.Min(NoActivateMenuHost.TopBarMaxHeight, safeTopInsetPx));
            if (inset > 0) reportedBar = new Rectangle(screenBounds.Left, screenBounds.Top, screenBounds.Width, inset);
            return NoActivateMenuHost.ComputeSafeTopLevelLocation(new Rectangle(cursor, menuSize), cursor, screenBounds, workArea, reportedBar, true);
        }

        // Opens a menu for a WS_EX_NOACTIVATE layered window: themed, safely placed, dismissed by an outside click.
        internal static void ShowFromNoActivate(ContextMenuStrip menu, Point cursor, int safeTopInsetPx) {
            if (menu == null || menu.IsDisposed || menu.Disposing) return;
            Point at = cursor;
            try {
                SyncMenuTheme(menu);
                Screen screen = Screen.FromPoint(cursor);
                if (screen != null && screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0) {
                    at = ComputeShowPoint(cursor, menu.GetPreferredSize(Size.Empty), screen.Bounds, screen.WorkingArea, safeTopInsetPx);
                }
            } catch (Exception ex) {
                Debug.WriteLine("PluginContextMenu.ShowFromNoActivate: " + ex.GetType().Name);
            }
            NoActivateMenuHost.ShowFromNoActivateWindow(menu, at);
        }

        static void HandleMenuOpening(object sender, System.ComponentModel.CancelEventArgs e) {
            var drop = sender as ToolStripDropDown;
            if (drop != null) SyncMenuTheme(drop);
        }

        static void HandleMenuHandleCreated(object sender, EventArgs e) {
            var drop = sender as ToolStripDropDown;
            if (drop != null && !drop.IsDisposed) ApplyWin11Corners(drop.Handle);
        }

        static void ApplyWin11Corners(IntPtr hwnd) {
            if (hwnd == IntPtr.Zero) return;
            try {
                if (IsHighContrast) {
                    int defaultCorner = ResolveDwmCornerPreference(null, true); // DWMWCP_DEFAULT
                    int defaultBorder = unchecked((int)0xFFFFFFFF); // DWMWA_COLOR_DEFAULT
                    DwmSetWindowAttribute(hwnd, 33, ref defaultCorner, 4);
                    DwmSetWindowAttribute(hwnd, 34, ref defaultBorder, 4);
                    return;
                }
                bool dark, large;
                var tokens = ResolveTokens(out dark, out large);
                int cornerPref = ResolveDwmCornerPreference(tokens.Key, false);
                DwmSetWindowAttribute(hwnd, 33, ref cornerPref, 4);
                int border = ColorTranslator.ToWin32(ResolveMenuBorderColor(tokens, false));
                DwmSetWindowAttribute(hwnd, 34, ref border, 4);
            } catch (Exception ex) {
                Debug.WriteLine("PluginContextMenu.ApplyWin11Corners: " + ex.Message);
            }
        }

        internal static void SyncMenuTheme(ToolStripDropDown menu) {
            if (menu == null || menu.IsDisposed) return;
            bool dark, large;
            var pal = ResolvePalette(out dark, out large);
            var dropMenu = menu as ToolStripDropDownMenu;
            bool hasChecks = HasCheckableItems(menu.Items);
            if (dropMenu != null) {
                dropMenu.ShowImageMargin = false;
                dropMenu.ShowCheckMargin = hasChecks;
                dropMenu.Padding = new Padding(0, 5, 0, 5);
            }
            menu.BackColor = IsHighContrast ? SystemColors.Menu : pal.Card;
            menu.ForeColor = IsHighContrast ? SystemColors.MenuText : pal.Foreground;
            var targetFont = MenuFontFor(large);
            if (!ReferenceEquals(menu.Font, targetFont)) {
                try { menu.Font = targetFont; } catch (Exception ex) { Debug.WriteLine("PluginContextMenu.Font: " + ex.Message); }
            }
            if (menu.IsHandleCreated) ApplyWin11Corners(menu.Handle);
            foreach (ToolStripItem item in menu.Items) {
                SyncItem(item, pal, hasChecks);
            }
        }

        static void SyncItem(ToolStripItem item, MenuPalette pal, bool parentHasChecks) {
            if (item == null || item.IsDisposed) return;
            item.ForeColor = IsHighContrast ? SystemColors.MenuText : (item.Enabled ? pal.Foreground : pal.Muted);
            var menuItem = item as ToolStripMenuItem;
            if (menuItem != null) {
                menuItem.Margin = new Padding(0, 1, 0, 1);
                menuItem.Padding = new Padding(parentHasChecks ? 2 : 8, 5, 14, 5);
                if (menuItem.HasDropDown || menuItem.HasDropDownItems) {
                    var drop = menuItem.DropDown as ToolStripDropDownMenu;
                    bool childChecks = HasCheckableItems(menuItem.DropDownItems);
                    if (drop != null && !drop.IsDisposed) {
                        drop.ShowImageMargin = false;
                        drop.ShowCheckMargin = childChecks;
                        drop.Padding = new Padding(0, 5, 0, 5);
                        drop.Renderer = SharedRenderer;
                        drop.Opening -= HandleMenuOpening;
                        drop.Opening += HandleMenuOpening;
                        drop.HandleCreated -= HandleMenuHandleCreated;
                        drop.HandleCreated += HandleMenuHandleCreated;
                    }
                    foreach (ToolStripItem child in menuItem.DropDownItems) SyncItem(child, pal, childChecks);
                }
            }
        }

        sealed class PluginMenuRenderer : ToolStripProfessionalRenderer {
            internal PluginMenuRenderer() : base(new PluginMenuColorTable()) {
                RoundedEdges = false;
            }

            static bool OwnerShowsCheckMargin(ToolStripItem item) {
                var owner = item != null ? item.Owner as ToolStripDropDownMenu : null;
                return owner != null && owner.ShowCheckMargin;
            }

            static int MenuClientWidth(ToolStripItem item) {
                if (item != null && item.Owner != null && item.Owner.ClientSize.Width > 0) return item.Owner.ClientSize.Width;
                return item != null ? item.Width : 0;
            }

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) {
                if (e == null || e.Graphics == null) return;
                if (IsHighContrast) {
                    e.Graphics.Clear(SystemColors.Menu);
                    return;
                }
                bool dark, large;
                var tokens = ResolveTokens(out dark, out large);
                Color surface = tokens.OpaqueSurface;
                string key = tokens.Key;
                Rectangle bounds = e.AffectedBounds;
                if (e.ToolStrip != null && e.ToolStrip.ClientSize.Width >= 2 && e.ToolStrip.ClientSize.Height >= 2) {
                    bounds = new Rectangle(0, 0, e.ToolStrip.ClientSize.Width, e.ToolStrip.ClientSize.Height);
                }
                if ((key == ThemeTokens6.Mica || key == ThemeTokens6.Leica || key == ThemeTokens6.Neumorphic) && bounds.Width >= 2 && bounds.Height >= 2) {
                    var grad = tokens.GradientOf(ThemeColor.CardBackground);
                    if (grad != null) {
                        Color baseBg = key == ThemeTokens6.Mica ? tokens.OpaqueWindow : surface;
                        Color c1 = ThemeTokens6.Composite(grad.Start, baseBg);
                        Color c2 = ThemeTokens6.Composite(grad.End, baseBg);
                        using (var br = new LinearGradientBrush(bounds, c1, c2, grad.AngleDegrees - 90f, false)) {
                            e.Graphics.FillRectangle(br, bounds);
                        }
                        return;
                    }
                }
                e.Graphics.Clear(surface);
            }

            protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) {
                // Suppress legacy Win9x/Win7 vertical left gutter bar completely.
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.ToolStrip == null || e.ToolStrip.Width < 2 || e.ToolStrip.Height < 2) return;
                int w = e.ToolStrip.Width;
                int h = e.ToolStrip.Height;
                if (IsHighContrast) {
                    using (var pen = new Pen(SystemColors.WindowText, 1f)) {
                        e.Graphics.DrawRectangle(pen, 0, 0, w - 1, h - 1);
                    }
                    return;
                }
                bool dark, large;
                var tokens = ResolveTokens(out dark, out large);
                string key = tokens.Key;
                var g = e.Graphics;
                if (key == ThemeTokens6.Neumorphic) {
                    Color outerLight = dark ? Color.FromArgb(52, 60, 74) : Color.FromArgb(248, 251, 255);
                    Color outerDark = dark ? Color.FromArgb(17, 21, 27) : Color.FromArgb(194, 205, 220);
                    Color innerLight = dark ? Color.FromArgb(30, 255, 255, 255) : Color.FromArgb(185, 255, 255, 255);
                    Color innerDark = dark ? Color.FromArgb(75, 0, 0, 0) : Color.FromArgb(46, 120, 138, 162);
                    using (var pOutL = new Pen(outerLight, 1f))
                    using (var pOutD = new Pen(outerDark, 1f)) {
                        g.DrawLine(pOutL, 0, 0, w - 2, 0);
                        g.DrawLine(pOutL, 0, 0, 0, h - 2);
                        g.DrawLine(pOutD, 1, h - 1, w - 1, h - 1);
                        g.DrawLine(pOutD, w - 1, 1, w - 1, h - 1);
                    }
                    if (w >= 4 && h >= 4) {
                        using (var pInL = new Pen(innerLight, 1f))
                        using (var pInD = new Pen(innerDark, 1f)) {
                            g.DrawLine(pInL, 1, 1, w - 3, 1);
                            g.DrawLine(pInL, 1, 1, 1, h - 3);
                            g.DrawLine(pInD, 2, h - 2, w - 2, h - 2);
                            g.DrawLine(pInD, w - 2, 2, w - 2, h - 2);
                        }
                    }
                    return;
                }
                Color border = ResolveMenuBorderColor(tokens, false);
                using (var pen = new Pen(border, 1f)) {
                    g.DrawRectangle(pen, 0, 0, w - 1, h - 1);
                }
                if (w >= 4 && h >= 4) {
                    if (key == ThemeTokens6.Mica || key == ThemeTokens6.Leica || key == ThemeTokens6.Retro) {
                        int hiAlpha = key == ThemeTokens6.Leica ? (dark ? 26 : 240)
                            : key == ThemeTokens6.Mica ? (dark ? 46 : 225)
                            : (dark ? 24 : 220);
                        using (var hiPen = new Pen(Color.FromArgb(hiAlpha, Color.White), 1f)) {
                            g.DrawLine(hiPen, 1, 1, w - 2, 1);
                        }
                    }
                    if (key == ThemeTokens6.Retro && h >= 5) {
                        Color lipColor = dark ? Color.FromArgb(16, 19, 22) : Color.FromArgb(157, 167, 166);
                        using (var lipPen = new Pen(lipColor, 1f)) {
                            g.DrawLine(lipPen, 1, h - 3, w - 2, h - 3);
                            g.DrawLine(lipPen, 1, h - 2, w - 2, h - 2);
                        }
                    }
                }
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.Item == null || !e.Item.Enabled) return;
                bool active = e.Item.Selected || e.Item.Pressed;
                if (!active) return;
                int menuW = MenuClientWidth(e.Item);
                if (menuW <= 0 || e.Item.Width <= 0 || e.Item.Height <= 0) return;

                bool dark, large;
                var tokens = ResolveTokens(out dark, out large);
                string key = tokens.Key;
                var g = e.Graphics;
                var state = g.Save();
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    int itemX = e.Item.Bounds.X;
                    float left = Math.Max(1f, 6f - itemX);
                    float right = Math.Max(left + 12f, menuW - 6f - itemX);
                    var rect = new RectangleF(left, 1.5f, right - left, Math.Max(8f, e.Item.Height - 3f));
                    if (IsHighContrast) {
                        using (var path = SkinRenderer.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 3f))
                        using (var br = new SolidBrush(SystemColors.Highlight)) {
                            g.FillPath(br, path);
                        }
                        return;
                    }
                    float radius = tokens.Metric(ThemeMetric.RailItemRadius);
                    if (key == ThemeTokens6.Leica) {
                        Color c1 = dark ? Color.FromArgb(45, 50, 59) : Color.FromArgb(230, 234, 241);
                        Color c2 = dark ? Color.FromArgb(35, 39, 48) : Color.FromArgb(218, 224, 234);
                        Color edge = dark ? Color.FromArgb(82, 70, 50) : Color.FromArgb(196, 204, 216);
                        using (var path = SkinRenderer.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                        using (var br = new LinearGradientBrush(rect, c1, c2, 90f, false))
                        using (var pen = new Pen(edge, 1f)) {
                            g.FillPath(br, path);
                            g.DrawPath(pen, path);
                        }
                        float barH = Math.Max(6f, rect.Height - 8f);
                        var barRect = new RectangleF(rect.X + 1.5f, rect.Y + (rect.Height - barH) / 2f, 2.5f, barH);
                        using (var barPath = SkinRenderer.RoundRect(barRect.X, barRect.Y, barRect.Width, barRect.Height, 1.2f))
                        using (var brassBr = new SolidBrush(tokens.Get(ThemeColor.Accent))) {
                            g.FillPath(brassBr, barPath);
                        }
                    } else if (key == ThemeTokens6.Retro) {
                        float lip = 1.5f;
                        var face = new RectangleF(rect.X, rect.Y, rect.Width, Math.Max(6f, rect.Height - lip));
                        var lipRect = new RectangleF(rect.X, rect.Y + lip, rect.Width, face.Height);
                        Color lipColor = dark ? Color.FromArgb(16, 19, 22) : Color.FromArgb(157, 167, 166);
                        Color faceColor = dark ? Color.FromArgb(52, 59, 68) : Color.FromArgb(230, 236, 235);
                        Color edgeColor = dark ? Color.FromArgb(72, 82, 94) : Color.FromArgb(168, 178, 177);
                        using (var lipPath = SkinRenderer.RoundRect(lipRect.X, lipRect.Y, lipRect.Width, lipRect.Height, radius))
                        using (var lipBr = new SolidBrush(lipColor)) {
                            g.FillPath(lipBr, lipPath);
                        }
                        using (var facePath = SkinRenderer.RoundRect(face.X, face.Y, face.Width, face.Height, radius))
                        using (var faceBr = new SolidBrush(faceColor))
                        using (var edgePen = new Pen(edgeColor, 1f)) {
                            g.FillPath(faceBr, facePath);
                            if (face.Width > radius * 2f + 2f) {
                                using (var hiPen = new Pen(Color.FromArgb(dark ? 28 : 210, Color.White), 1f)) {
                                    g.DrawLine(hiPen, face.X + radius, face.Y + 1f, face.Right - radius, face.Y + 1f);
                                }
                            }
                            g.DrawPath(edgePen, facePath);
                        }
                    } else if (key == ThemeTokens6.Nothing) {
                        using (var path = SkinRenderer.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                        using (var br = new SolidBrush(tokens.Get(ThemeColor.SegmentActiveBackground))) {
                            g.FillPath(br, path);
                        }
                    } else if (key == ThemeTokens6.Neumorphic) {
                        Color c1 = dark ? Color.FromArgb(40, 48, 62) : Color.FromArgb(223, 231, 241);
                        Color c2 = dark ? Color.FromArgb(31, 37, 48) : Color.FromArgb(212, 222, 233);
                        Color hiEdge = dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(215, 255, 255, 255);
                        Color shEdge = dark ? Color.FromArgb(95, 8, 10, 14) : Color.FromArgb(62, 142, 158, 180);
                        using (var path = SkinRenderer.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                        using (var br = new LinearGradientBrush(rect, c1, c2, 55f, false)) {
                            g.FillPath(br, path);
                            var clipState = g.Save();
                            try {
                                g.SetClip(path, CombineMode.Intersect);
                                using (var pHi = new Pen(hiEdge, 1.2f))
                                using (var pSh = new Pen(shEdge, 1.2f)) {
                                    g.DrawLine(pHi, rect.X + 1f, rect.Y + 1f, rect.Right - 2f, rect.Y + 1f);
                                    g.DrawLine(pHi, rect.X + 1f, rect.Y + 1f, rect.X + 1f, rect.Bottom - 2f);
                                    g.DrawLine(pSh, rect.X + 2f, rect.Bottom - 1f, rect.Right - 1f, rect.Bottom - 1f);
                                    g.DrawLine(pSh, rect.Right - 1f, rect.Y + 2f, rect.Right - 1f, rect.Bottom - 1f);
                                }
                            } finally {
                                g.Restore(clipState);
                            }
                        }
                    } else if (key == ThemeTokens6.Mica) {
                        Color c1 = dark ? Color.FromArgb(54, 124, 194, 255) : Color.FromArgb(140, 212, 232, 252);
                        Color c2 = dark ? Color.FromArgb(30, 124, 194, 255) : Color.FromArgb(110, 198, 223, 248);
                        using (var path = SkinRenderer.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                        using (var br = new LinearGradientBrush(rect, c1, c2, 72f, false)) {
                            g.FillPath(br, path);
                            if (rect.Width > radius * 2f + 2f) {
                                using (var hiPen = new Pen(Color.FromArgb(dark ? 42 : 200, Color.White), 1f)) {
                                    g.DrawLine(hiPen, rect.X + radius, rect.Y + 1f, rect.Right - radius, rect.Y + 1f);
                                }
                            }
                        }
                    } else {
                        Color fill = dark
                            ? ThemeTokens6.Composite(Color.FromArgb(28, 255, 255, 255), tokens.OpaqueSurface)
                            : tokens.Get(ThemeColor.RailActiveBackground);
                        using (var path = SkinRenderer.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                        using (var br = new SolidBrush(fill)) {
                            g.FillPath(br, path);
                        }
                    }
                } finally {
                    g.Restore(state);
                }
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.Item == null) return;
                int menuW = MenuClientWidth(e.Item);
                if (menuW <= 0 || e.Item.Width <= 0 || e.Item.Height <= 0) return;
                bool dark, large;
                var pal = ResolvePalette(out dark, out large);
                var tokens = ResolveTokens(out dark, out large);
                bool active = e.Item.Enabled && (e.Item.Selected || e.Item.Pressed);
                Color fg;
                if (IsHighContrast) {
                    fg = active ? SystemColors.HighlightText : (e.Item.Enabled ? SystemColors.MenuText : SystemColors.GrayText);
                } else if (active && tokens.Key == ThemeTokens6.Nothing) {
                    fg = tokens.Get(ThemeColor.SegmentActiveInk);
                } else {
                    fg = e.Item.Enabled ? pal.Foreground : pal.Muted;
                }

                bool hasCheck = OwnerShowsCheckMargin(e.Item);
                var mi = e.Item as ToolStripMenuItem;
                bool hasArrow = mi != null && mi.HasDropDownItems;
                int itemX = e.Item.Bounds.X;
                int left = hasCheck ? Math.Max(28 - itemX, e.TextRectangle.X) : Math.Max(4, 14 - itemX);
                int rightEdge = menuW - (hasArrow ? 26 : 14) - itemX;
                int w = Math.Max(20, rightEdge - left);
                var centeredRect = new Rectangle(left, 0, w, e.Item.Height);
                TextRenderer.DrawText(
                    e.Graphics,
                    e.Text,
                    e.TextFont,
                    centeredRect,
                    fg,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping);
            }

            protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.Item == null || e.Item.Width <= 0 || e.Item.Height <= 0) return;
                bool dark, large;
                var pal = ResolvePalette(out dark, out large);
                var tokens = ResolveTokens(out dark, out large);
                var g = e.Graphics;
                var state = g.Save();
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    Color fg;
                    if (IsHighContrast) {
                        fg = (e.Item.Selected || e.Item.Pressed) ? SystemColors.HighlightText : SystemColors.MenuText;
                    } else if (tokens.Key == ThemeTokens6.Nothing || tokens.Key == ThemeTokens6.Leica) {
                        fg = tokens.Get(ThemeColor.Accent);
                    } else {
                        fg = pal.Selected;
                    }
                    float cx = Math.Max(10f, 16f - e.Item.Bounds.X);
                    float cy = e.Item.Height / 2f;
                    using (var pen = new Pen(fg, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) {
                        g.DrawLines(pen, new[] {
                            new PointF(cx - 4f, cy),
                            new PointF(cx - 1.2f, cy + 3f),
                            new PointF(cx + 4.5f, cy - 3.2f)
                        });
                    }
                } finally {
                    g.Restore(state);
                }
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.Item == null) return;
                int menuW = MenuClientWidth(e.Item);
                if (menuW <= 0 || e.Item.Height <= 0) return;
                bool dark, large;
                var tokens = ResolveTokens(out dark, out large);
                int y = e.Item.Height / 2;
                int itemX = e.Item.Bounds.X;
                int x1 = Math.Max(4, 12 - itemX);
                int x2 = Math.Max(x1 + 8, menuW - 12 - itemX);
                Color line;
                if (IsHighContrast) {
                    line = SystemColors.GrayText;
                } else {
                    Color rule = ThemeTokens6.Composite(tokens.Get(ThemeColor.Rule), tokens.OpaqueSurface);
                    if (tokens.Key == ThemeTokens6.Mica || tokens.Key == ThemeTokens6.Neumorphic) {
                        line = Color.FromArgb(dark ? 120 : 140, rule);
                    } else {
                        line = rule;
                    }
                }
                using (var pen = new Pen(line, 1f)) {
                    e.Graphics.DrawLine(pen, x1, y, x2, y);
                }
            }

            protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.Item == null) return;
                int menuW = MenuClientWidth(e.Item);
                if (menuW <= 0 || e.Item.Width <= 0 || e.Item.Height <= 0) return;
                bool dark, large;
                var pal = ResolvePalette(out dark, out large);
                var tokens = ResolveTokens(out dark, out large);
                bool active = e.Item.Enabled && (e.Item.Selected || e.Item.Pressed);
                Color fg;
                if (IsHighContrast) {
                    fg = (e.Item.Selected || e.Item.Pressed) ? SystemColors.HighlightText : SystemColors.MenuText;
                } else if (active && tokens.Key == ThemeTokens6.Nothing) {
                    fg = tokens.Get(ThemeColor.SegmentActiveInk);
                } else {
                    fg = pal.Muted;
                }
                var g = e.Graphics;
                var state = g.Save();
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float cx = Math.Max(16f, menuW - 16f - e.Item.Bounds.X);
                    float cy = e.Item.Height / 2f;
                    using (var pen = new Pen(fg, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) {
                        g.DrawLines(pen, new[] {
                            new PointF(cx - 2.2f, cy - 3.6f),
                            new PointF(cx + 1.8f, cy),
                            new PointF(cx - 2.2f, cy + 3.6f)
                        });
                    }
                } finally {
                    g.Restore(state);
                }
            }
        }

        sealed class PluginMenuColorTable : ProfessionalColorTable {
            static MenuPalette Pal {
                get {
                    bool dark, large;
                    return ResolvePalette(out dark, out large);
                }
            }
            public override Color ToolStripDropDownBackground { get { return IsHighContrast ? SystemColors.Menu : Pal.Card; } }
            public override Color MenuBorder { get { return IsHighContrast ? SystemColors.WindowText : Pal.Border; } }
            public override Color ImageMarginGradientBegin { get { return ToolStripDropDownBackground; } }
            public override Color ImageMarginGradientMiddle { get { return ToolStripDropDownBackground; } }
            public override Color ImageMarginGradientEnd { get { return ToolStripDropDownBackground; } }
        }
    }
}
