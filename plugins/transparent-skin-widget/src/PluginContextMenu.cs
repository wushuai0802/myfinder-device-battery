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

namespace MyFinderSkinWidget {
    // Fluent-styled theme-aware ContextMenuStrip renderer for the standalone skin widget plugin.
    // Mirrors MyFinder's main ThemedContextMenu (5 palettes, dark/light/auto sync, large font,
    // Win11 rounded corners, hairline border, symmetric hover pill, and zero legacy left gutter).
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
        internal static string StyleOverrideForTest;
        internal static string SettingsPathOverrideForTest;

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

        static Color Rgb(int rgb) { return Color.FromArgb(unchecked((int)0xFF000000) | rgb); }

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
            lock (SettingsGate) {
                styleKey = !String.IsNullOrEmpty(StyleOverrideForTest) ? StyleOverrideForTest : cachedStyle;
                largeFont = cachedLargeFont;
            }
            if (DarkOverrideForTest.HasValue) return DarkOverrideForTest.Value;
            var source = DarkSource;
            return source != null ? source() : ResolveMainAppDark();
        }

        internal static MenuPalette ResolvePalette(out bool dark, out bool largeFont) {
            string styleKey;
            dark = ResolveDark(out styleKey, out largeFont);
            if (SystemInformation.HighContrast) {
                return new MenuPalette {
                    Card = SystemColors.Menu,
                    Border = SystemColors.WindowText,
                    Foreground = SystemColors.MenuText,
                    Muted = SystemColors.GrayText,
                    Selected = SystemColors.Highlight
                };
            }
            if (styleKey == "graphite") {
                return dark
                    ? new MenuPalette { Card = Rgb(0x232323), Border = Rgb(0x363636), Foreground = Rgb(0xF2F2F2), Muted = Rgb(0x9B9B9B), Selected = Rgb(0xE9E9E9) }
                    : new MenuPalette { Card = Rgb(0xFFFFFF), Border = Rgb(0xEAEAEA), Foreground = Rgb(0x1A1A1A), Muted = Rgb(0x666666), Selected = Rgb(0x1F1F1F) };
            }
            if (styleKey == "native") {
                return dark
                    ? new MenuPalette { Card = Rgb(0x2B2B2B), Border = Rgb(0x3E3E3E), Foreground = Rgb(0xFFFFFF), Muted = Rgb(0xABABAB), Selected = Rgb(0x0067C0) }
                    : new MenuPalette { Card = Rgb(0xFFFFFF), Border = Rgb(0xE5E5E5), Foreground = Rgb(0x1A1A1A), Muted = Rgb(0x666666), Selected = Rgb(0x005FB8) };
            }
            if (styleKey == "amber") {
                return dark
                    ? new MenuPalette { Card = Rgb(0x231F1C), Border = Rgb(0x38322D), Foreground = Rgb(0xF3EFEA), Muted = Rgb(0xA89E95), Selected = Rgb(0xE89150) }
                    : new MenuPalette { Card = Rgb(0xFFFDFA), Border = Rgb(0xE6DFD5), Foreground = Rgb(0x2A241F), Muted = Rgb(0x6F665C), Selected = Rgb(0xA3521E) };
            }
            if (styleKey == "mist") {
                return dark
                    ? new MenuPalette { Card = Rgb(0x242B33), Border = Rgb(0x323C47), Foreground = Rgb(0xDDE3EA), Muted = Rgb(0x98A4B3), Selected = Rgb(0x5CC2C4) }
                    : new MenuPalette { Card = Rgb(0xFAFCFD), Border = Rgb(0xD9E2EC), Foreground = Rgb(0x1E293B), Muted = Rgb(0x5A6A80), Selected = Rgb(0x1F7A7C) };
            }
            // Default: ocean
            return dark
                ? new MenuPalette { Card = Rgb(0x2C3038), Border = Rgb(0x4B535E), Foreground = Rgb(0xF4F6F8), Muted = Rgb(0xA7B1C1), Selected = Rgb(0x1F6FEB) }
                : new MenuPalette { Card = Rgb(0xFFFFFF), Border = Rgb(0xDCE2EB), Foreground = Rgb(0x1B2430), Muted = Rgb(0x5F6B7C), Selected = Rgb(0x0865D6) };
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

        static void HandleMenuOpening(object sender, System.ComponentModel.CancelEventArgs e) {
            var drop = sender as ToolStripDropDown;
            if (drop != null) SyncMenuTheme(drop);
        }

        static void HandleMenuHandleCreated(object sender, EventArgs e) {
            var drop = sender as ToolStripDropDown;
            if (drop != null && !drop.IsDisposed) ApplyWin11Corners(drop.Handle);
        }

        static void ApplyWin11Corners(IntPtr hwnd) {
            if (hwnd == IntPtr.Zero || SystemInformation.HighContrast) return;
            try {
                bool dark, large;
                var pal = ResolvePalette(out dark, out large);
                int round = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(hwnd, 33, ref round, 4);
                int border = ColorTranslator.ToWin32(pal.Border);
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
            menu.BackColor = SystemInformation.HighContrast ? SystemColors.Menu : pal.Card;
            menu.ForeColor = SystemInformation.HighContrast ? SystemColors.MenuText : pal.Foreground;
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
            item.ForeColor = SystemInformation.HighContrast ? SystemColors.MenuText : (item.Enabled ? pal.Foreground : pal.Muted);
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
                bool dark, large;
                var pal = ResolvePalette(out dark, out large);
                Color bg = SystemInformation.HighContrast ? SystemColors.Menu : pal.Card;
                e.Graphics.Clear(bg);
            }

            protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) {
                // Suppress legacy Win9x/Win7 vertical left gutter bar completely.
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.ToolStrip == null || e.ToolStrip.Width < 2 || e.ToolStrip.Height < 2) return;
                bool dark, large;
                var pal = ResolvePalette(out dark, out large);
                Color border = SystemInformation.HighContrast ? SystemColors.WindowText : pal.Border;
                using (var pen = new Pen(border, 1f)) {
                    e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
                }
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.Item == null || !e.Item.Enabled) return;
                bool active = e.Item.Selected || e.Item.Pressed;
                if (!active) return;

                bool dark, large;
                ResolvePalette(out dark, out large);
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                int menuW = MenuClientWidth(e.Item);
                int itemX = e.Item.Bounds.X;
                float left = Math.Max(1f, 6f - itemX);
                float right = Math.Max(left + 12f, menuW - 6f - itemX);
                var rect = new RectangleF(left, 1.5f, right - left, Math.Max(8f, e.Item.Height - 3f));
                Color fill = SystemInformation.HighContrast
                    ? SystemColors.Highlight
                    : (dark ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(18, 0, 0, 0));
                using (var path = SkinRenderer.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 6f))
                using (var br = new SolidBrush(fill)) {
                    g.FillPath(br, path);
                }
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.Item == null) return;
                bool dark, large;
                var pal = ResolvePalette(out dark, out large);
                bool active = e.Item.Enabled && (e.Item.Selected || e.Item.Pressed);
                Color fg = SystemInformation.HighContrast
                    ? (active ? SystemColors.HighlightText : (e.Item.Enabled ? SystemColors.MenuText : SystemColors.GrayText))
                    : (e.Item.Enabled ? pal.Foreground : pal.Muted);

                bool hasCheck = OwnerShowsCheckMargin(e.Item);
                var mi = e.Item as ToolStripMenuItem;
                bool hasArrow = mi != null && mi.HasDropDownItems;
                int menuW = MenuClientWidth(e.Item);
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
                if (e == null || e.Graphics == null || e.Item == null) return;
                bool dark, large;
                var pal = ResolvePalette(out dark, out large);
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Color fg = SystemInformation.HighContrast
                    ? ((e.Item.Selected || e.Item.Pressed) ? SystemColors.HighlightText : SystemColors.MenuText)
                    : pal.Selected;
                float cx = Math.Max(10f, 16f - e.Item.Bounds.X);
                float cy = e.Item.Height / 2f;
                using (var pen = new Pen(fg, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) {
                    g.DrawLines(pen, new[] {
                        new PointF(cx - 4f, cy),
                        new PointF(cx - 1.2f, cy + 3f),
                        new PointF(cx + 4.5f, cy - 3.2f)
                    });
                }
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.Item == null) return;
                bool dark, large;
                var pal = ResolvePalette(out dark, out large);
                int y = e.Item.Height / 2;
                int menuW = MenuClientWidth(e.Item);
                int itemX = e.Item.Bounds.X;
                int x1 = Math.Max(4, 12 - itemX);
                int x2 = Math.Max(x1 + 8, menuW - 12 - itemX);
                Color line = SystemInformation.HighContrast ? SystemColors.GrayText : Color.FromArgb(dark ? 110 : 60, pal.Border);
                using (var pen = new Pen(line, 1f)) {
                    e.Graphics.DrawLine(pen, x1, y, x2, y);
                }
            }

            protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.Item == null) return;
                bool dark, large;
                var pal = ResolvePalette(out dark, out large);
                Color fg = SystemInformation.HighContrast
                    ? ((e.Item.Selected || e.Item.Pressed) ? SystemColors.HighlightText : SystemColors.MenuText)
                    : pal.Muted;
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int menuW = MenuClientWidth(e.Item);
                float cx = Math.Max(16f, menuW - 16f - e.Item.Bounds.X);
                float cy = e.Item.Height / 2f;
                using (var pen = new Pen(fg, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) {
                    g.DrawLines(pen, new[] {
                        new PointF(cx - 2.2f, cy - 3.6f),
                        new PointF(cx + 1.8f, cy),
                        new PointF(cx - 2.2f, cy + 3.6f)
                    });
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
            public override Color ToolStripDropDownBackground { get { return SystemInformation.HighContrast ? SystemColors.Menu : Pal.Card; } }
            public override Color MenuBorder { get { return SystemInformation.HighContrast ? SystemColors.WindowText : Pal.Border; } }
            public override Color ImageMarginGradientBegin { get { return ToolStripDropDownBackground; } }
            public override Color ImageMarginGradientMiddle { get { return ToolStripDropDownBackground; } }
            public override Color ImageMarginGradientEnd { get { return ToolStripDropDownBackground; } }
        }
    }
}
