using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;
using MyFinder.SharedUi;

namespace AtkBatteryTray {
    // Fluent-styled theme-aware ContextMenuStrip renderer unifying Tray, Desktop Widget,
    // and Taskbar Overlay menus with the active ThemePalette, dark/light mode, and Win11 rounded corners.
    internal static class ThemedContextMenu {
        static readonly ThemedMenuRenderer SharedRenderer = new ThemedMenuRenderer();
        static readonly object FontGate = new object();
        static Font normalMenuFont;
        static Font largeMenuFont;

        static ThemedContextMenu() {
            AppDomain.CurrentDomain.ProcessExit += delegate { DisposeSharedFonts(); };
            AppDomain.CurrentDomain.DomainUnload += delegate { DisposeSharedFonts(); };
        }

        internal static void DisposeSharedFonts() {
            lock (FontGate) {
                if (normalMenuFont != null) { normalMenuFont.Dispose(); normalMenuFont = null; }
                if (largeMenuFont != null) { largeMenuFont.Dispose(); largeMenuFont = null; }
            }
        }

        static readonly IntPtr HwndTopMost = new IntPtr(-1);
        const uint SwpNoSize = 0x0001;
        const uint SwpNoMove = 0x0002;
        const uint SwpNoActivate = 0x0010;
        const uint SwpNoOwnerZOrder = 0x0200;

        [DllImport("dwmapi.dll", PreserveSig = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        internal static Action<IntPtr> ForegroundActivator {
            get { return NoActivateMenuHost.ForegroundActivator; }
            set { NoActivateMenuHost.ForegroundActivator = value; }
        }

        internal static void ShowFromNoActivateWindow(ContextMenuStrip menu, Point screenPoint) {
            NoActivateMenuHost.ShowFromNoActivateWindow(menu, screenPoint);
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
            if (menu == null || menu.IsDisposed || menu.Disposing) return;
            menu.ShowImageMargin = false;
            menu.ShowCheckMargin = HasCheckableItems(menu.Items);
            menu.Padding = new Padding(0, 5, 0, 5);
            menu.DropShadowEnabled = true;
            menu.Renderer = SharedRenderer;
            menu.Opening -= HandleSubMenuOpening;
            menu.Opening += HandleSubMenuOpening;
            menu.Opened -= HandleTopLevelMenuOpened;
            menu.Opened += HandleTopLevelMenuOpened;
            menu.HandleCreated -= HandleSubMenuHandleCreated;
            menu.HandleCreated += HandleSubMenuHandleCreated;
            SyncMenuTheme(menu);
        }

        internal static Point ComputeSafeTopLevelLocation(
            Rectangle menuBounds,
            Point cursorPos,
            Rectangle screenBounds,
            Rectangle workArea,
            Rectangle? detectedTopBar,
            bool openedNearCursor) {
            return NoActivateMenuHost.ComputeSafeTopLevelLocation(menuBounds, cursorPos, screenBounds, workArea, detectedTopBar, openedNearCursor);
        }

        static void HandleTopLevelMenuOpened(object sender, EventArgs e) {
            var menu = sender as ContextMenuStrip;
            if (menu == null || menu.IsDisposed || menu.Disposing || !menu.IsHandleCreated) return;
            // A no-activate host already owns clamping, topmost and the outside-click watcher.
            if (NoActivateMenuHost.IsAttached(menu)) return;
            try {
                Point cursor = Cursor.Position;
                Rectangle menuBounds = menu.Bounds;
                bool nearCursor = Math.Abs(menuBounds.Top - cursor.Y) <= 56 &&
                    cursor.X >= menuBounds.Left - 64 && cursor.X <= menuBounds.Right + 64;
                Point anchor = nearCursor ? cursor : menuBounds.Location;
                Screen screen = Screen.FromPoint(anchor);
                if (screen == null) return;
                Rectangle workArea = TrayPanelPlacement.WorkingArea(screen);
                if (workArea.Width <= 0 || workArea.Height <= 0) return;
                Rectangle? topBar = nearCursor ? NoActivateMenuHost.TryDetectTopBarBounds(menu.Handle, cursor, screen.Bounds) : null;
                Point safe = ComputeSafeTopLevelLocation(menuBounds, cursor, screen.Bounds, workArea, topBar, nearCursor);
                uint flags = SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder;
                if (safe.X == menuBounds.Left && safe.Y == menuBounds.Top) flags |= SwpNoMove;
                SetWindowPos(menu.Handle, HwndTopMost, safe.X, safe.Y, 0, 0, flags);
                menu.BeginInvoke((MethodInvoker)delegate {
                    if (!menu.IsDisposed && !menu.Disposing && menu.Visible && menu.IsHandleCreated) {
                        try {
                            SetWindowPos(menu.Handle, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder);
                        } catch (Exception ex) { SafeDiagnostic.Transition("context_menu", "topmost_reassert:" + ex.GetType().Name); }
                    }
                });
            } catch (Exception ex) { SafeDiagnostic.Transition("context_menu", "opened_clamp:" + ex.GetType().Name); }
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
                border = tokens[ThemeColor.WindowBorder];
                if (border.A == 0) border = tokens[ThemeColor.CardBorder];
                if (border.A == 0) border = tokens[ThemeColor.Rule];
                border = ThemeTokens6.Composite(border, surface);
            }
            if (ThemeTokens6.ContrastRatio(border, surface) < 1.25) {
                border = ThemeTokens6.Composite(Color.FromArgb(dark ? 70 : 46, tokens.Ink), surface);
            }
            return border;
        }

        static void ApplyWin11Corners(IntPtr hwnd) {
            if (hwnd == IntPtr.Zero) return;
            try {
                if (VisualDesign.HighContrast) {
                    int defaultCorner = ResolveDwmCornerPreference(null, true); // DWMWCP_DEFAULT
                    int defaultBorder = unchecked((int)0xFFFFFFFF); // DWMWA_COLOR_DEFAULT
                    DwmSetWindowAttribute(hwnd, 33, ref defaultCorner, 4);
                    DwmSetWindowAttribute(hwnd, 34, ref defaultBorder, 4);
                    return;
                }
                var pal = ThemePalette.Current(Style.Dark);
                int cornerPref = ResolveDwmCornerPreference(pal.ThemeKey, false);
                DwmSetWindowAttribute(hwnd, 33, ref cornerPref, 4);
                int border = ColorTranslator.ToWin32(ResolveMenuBorderColor(pal.Tokens, false));
                DwmSetWindowAttribute(hwnd, 34, ref border, 4);
            } catch (Exception ex) { SafeDiagnostic.Transition("context_menu", "style:" + ex.GetType().Name); }
        }

        internal static void SyncMenuTheme(ToolStripDropDown menu) {
            if (menu == null || menu.IsDisposed || menu.Disposing) return;
            bool dark = Style.Dark;
            var pal = ThemePalette.Current(dark);
            var dropMenu = menu as ToolStripDropDownMenu;
            bool hasChecks = HasCheckableItems(menu.Items);
            if (dropMenu != null) {
                dropMenu.ShowImageMargin = false;
                dropMenu.ShowCheckMargin = hasChecks;
                dropMenu.Padding = new Padding(0, 5, 0, 5);
            }
            menu.BackColor = VisualDesign.HighContrast ? SystemColors.Menu : pal.Card;
            menu.ForeColor = VisualDesign.HighContrast ? SystemColors.MenuText : pal.Foreground;
            var targetFont = MenuFontFor(VisualDesign.LargeFont);
            if (!ReferenceEquals(menu.Font, targetFont)) {
                try { menu.Font = targetFont; } catch (Exception ex) { SafeDiagnostic.Transition("context_menu", "font:" + ex.GetType().Name); }
            }
            if (menu.IsHandleCreated) ApplyWin11Corners(menu.Handle);
            foreach (ToolStripItem item in menu.Items) {
                SyncItem(item, pal, hasChecks);
            }
        }

        static void SyncItem(ToolStripItem item, ThemePalette pal, bool parentHasChecks) {
            if (item == null || item.IsDisposed) return;
            item.ForeColor = VisualDesign.HighContrast ? SystemColors.MenuText : (item.Enabled ? pal.Foreground : pal.Muted);
            var menuItem = item as ToolStripMenuItem;
            if (menuItem != null) {
                menuItem.Margin = new Padding(0, 1, 0, 1);
                menuItem.Padding = new Padding(parentHasChecks ? 2 : 8, 5, 14, 5);
                if (menuItem.HasDropDownItems || menuItem.HasDropDown) {
                    var drop = menuItem.DropDown as ToolStripDropDownMenu;
                    bool childChecks = HasCheckableItems(menuItem.DropDownItems);
                    if (drop != null && !drop.IsDisposed) {
                        drop.ShowImageMargin = false;
                        drop.ShowCheckMargin = childChecks;
                        drop.Padding = new Padding(0, 5, 0, 5);
                        drop.Renderer = SharedRenderer;
                        drop.Opening -= HandleSubMenuOpening;
                        drop.Opening += HandleSubMenuOpening;
                        drop.HandleCreated -= HandleSubMenuHandleCreated;
                        drop.HandleCreated += HandleSubMenuHandleCreated;
                    }
                    foreach (ToolStripItem child in menuItem.DropDownItems) SyncItem(child, pal, childChecks);
                }
            }
        }

        static void HandleSubMenuOpening(object sender, System.ComponentModel.CancelEventArgs e) {
            var drop = sender as ToolStripDropDown;
            if (drop != null) SyncMenuTheme(drop);
        }

        static void HandleSubMenuHandleCreated(object sender, EventArgs e) {
            var drop = sender as ToolStripDropDown;
            if (drop != null && !drop.IsDisposed) ApplyWin11Corners(drop.Handle);
        }

        sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer {
            internal ThemedMenuRenderer() : base(new ThemedMenuColorTable()) {
                RoundedEdges = false;
            }

            static ThemePalette CurrentPalette(out bool dark) {
                dark = Style.Dark;
                return ThemePalette.Current(dark);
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
                if (VisualDesign.HighContrast) {
                    e.Graphics.Clear(SystemColors.Menu);
                    return;
                }
                bool dark;
                var pal = CurrentPalette(out dark);
                var tokens = pal.Tokens;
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
                if (VisualDesign.HighContrast) {
                    using (var pen = new Pen(SystemColors.WindowText, 1f)) {
                        e.Graphics.DrawRectangle(pen, 0, 0, w - 1, h - 1);
                    }
                    return;
                }
                bool dark;
                var pal = CurrentPalette(out dark);
                var tokens = pal.Tokens;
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

                bool dark;
                var pal = CurrentPalette(out dark);
                var tokens = pal.Tokens;
                string key = tokens.Key;
                var g = e.Graphics;
                var state = g.Save();
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    // Strictly symmetric [6px .. menuWidth - 6px] pill in menu coordinates regardless of item.Bounds.X
                    int itemX = e.Item.Bounds.X;
                    float left = Math.Max(1f, 6f - itemX);
                    float right = Math.Max(left + 12f, menuW - 6f - itemX);
                    var rect = new RectangleF(left, 1.5f, right - left, Math.Max(8f, e.Item.Height - 3f));
                    if (VisualDesign.HighContrast) {
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 3f))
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
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                        using (var br = new LinearGradientBrush(rect, c1, c2, 90f, false))
                        using (var pen = new Pen(edge, 1f)) {
                            g.FillPath(br, path);
                            g.DrawPath(pen, path);
                        }
                        float barH = Math.Max(6f, rect.Height - 8f);
                        var barRect = new RectangleF(rect.X + 1.5f, rect.Y + (rect.Height - barH) / 2f, 2.5f, barH);
                        using (var barPath = VisualDesign.RoundRect(barRect.X, barRect.Y, barRect.Width, barRect.Height, 1.2f))
                        using (var brassBr = new SolidBrush(tokens[ThemeColor.Accent])) {
                            g.FillPath(brassBr, barPath);
                        }
                    } else if (key == ThemeTokens6.Retro) {
                        float lip = 1.5f;
                        var face = new RectangleF(rect.X, rect.Y, rect.Width, Math.Max(6f, rect.Height - lip));
                        var lipRect = new RectangleF(rect.X, rect.Y + lip, rect.Width, face.Height);
                        Color lipColor = dark ? Color.FromArgb(16, 19, 22) : Color.FromArgb(157, 167, 166);
                        Color faceColor = dark ? Color.FromArgb(52, 59, 68) : Color.FromArgb(230, 236, 235);
                        Color edgeColor = dark ? Color.FromArgb(72, 82, 94) : Color.FromArgb(168, 178, 177);
                        using (var lipPath = VisualDesign.RoundRect(lipRect.X, lipRect.Y, lipRect.Width, lipRect.Height, radius))
                        using (var lipBr = new SolidBrush(lipColor)) {
                            g.FillPath(lipBr, lipPath);
                        }
                        using (var facePath = VisualDesign.RoundRect(face.X, face.Y, face.Width, face.Height, radius))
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
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                        using (var br = new SolidBrush(tokens[ThemeColor.SegmentActiveBackground])) {
                            g.FillPath(br, path);
                        }
                    } else if (key == ThemeTokens6.Neumorphic) {
                        Color c1 = dark ? Color.FromArgb(40, 48, 62) : Color.FromArgb(223, 231, 241);
                        Color c2 = dark ? Color.FromArgb(31, 37, 48) : Color.FromArgb(212, 222, 233);
                        Color hiEdge = dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(215, 255, 255, 255);
                        Color shEdge = dark ? Color.FromArgb(95, 8, 10, 14) : Color.FromArgb(62, 142, 158, 180);
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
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
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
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
                            : tokens[ThemeColor.RailActiveBackground];
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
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
                bool dark;
                var pal = CurrentPalette(out dark);
                bool active = e.Item.Enabled && (e.Item.Selected || e.Item.Pressed);
                Color fg;
                if (VisualDesign.HighContrast) {
                    fg = active ? SystemColors.HighlightText : (e.Item.Enabled ? SystemColors.MenuText : SystemColors.GrayText);
                } else if (active && pal.ThemeKey == ThemeTokens6.Nothing) {
                    fg = pal.Tokens[ThemeColor.SegmentActiveInk];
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
                bool rightAligned = (e.TextFormat & TextFormatFlags.Right) != 0;
                // Align text vertically to exact item center so text and pill highlight share the exact midline
                var centeredRect = new Rectangle(left, 0, w, e.Item.Height);
                TextFormatFlags align = rightAligned ? TextFormatFlags.Right : TextFormatFlags.Left;
                TextRenderer.DrawText(
                    e.Graphics,
                    e.Text,
                    e.TextFont,
                    centeredRect,
                    fg,
                    align | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping);
            }

            protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.Item == null || e.Item.Width <= 0 || e.Item.Height <= 0) return;
                bool dark;
                var pal = CurrentPalette(out dark);
                var g = e.Graphics;
                var state = g.Save();
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    Color fg;
                    if (VisualDesign.HighContrast) {
                        fg = (e.Item.Selected || e.Item.Pressed) ? SystemColors.HighlightText : SystemColors.MenuText;
                    } else if (pal.ThemeKey == ThemeTokens6.Nothing || pal.ThemeKey == ThemeTokens6.Leica) {
                        fg = pal.Tokens[ThemeColor.Accent];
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
                bool dark;
                var pal = CurrentPalette(out dark);
                var tokens = pal.Tokens;
                int y = e.Item.Height / 2;
                int itemX = e.Item.Bounds.X;
                int x1 = Math.Max(4, 12 - itemX);
                int x2 = Math.Max(x1 + 8, menuW - 12 - itemX);
                Color line;
                if (VisualDesign.HighContrast) {
                    line = SystemColors.GrayText;
                } else {
                    Color rule = ThemeTokens6.Composite(tokens[ThemeColor.Rule], tokens.OpaqueSurface);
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
                bool dark;
                var pal = CurrentPalette(out dark);
                bool active = e.Item.Enabled && (e.Item.Selected || e.Item.Pressed);
                Color fg;
                if (VisualDesign.HighContrast) {
                    fg = (e.Item.Selected || e.Item.Pressed) ? SystemColors.HighlightText : SystemColors.MenuText;
                } else if (active && pal.ThemeKey == ThemeTokens6.Nothing) {
                    fg = pal.Tokens[ThemeColor.SegmentActiveInk];
                } else {
                    fg = pal.Muted;
                }
                var g = e.Graphics;
                var state = g.Save();
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float cy = e.ArrowRectangle.Height > 0 ? (e.ArrowRectangle.Top + e.ArrowRectangle.Height / 2f) : (e.Item.Height / 2f);
                    using (var pen = new Pen(fg, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) {
                        if (e.Direction == ArrowDirection.Up) {
                            float cx = e.ArrowRectangle.Width > 0 ? (e.ArrowRectangle.Left + e.ArrowRectangle.Width / 2f) : (e.Item.Width / 2f);
                            g.DrawLines(pen, new[] {
                                new PointF(cx - 3.6f, cy + 1.8f),
                                new PointF(cx, cy - 2.0f),
                                new PointF(cx + 3.6f, cy + 1.8f)
                            });
                        } else if (e.Direction == ArrowDirection.Down) {
                            float cx = e.ArrowRectangle.Width > 0 ? (e.ArrowRectangle.Left + e.ArrowRectangle.Width / 2f) : (e.Item.Width / 2f);
                            g.DrawLines(pen, new[] {
                                new PointF(cx - 3.6f, cy - 1.8f),
                                new PointF(cx, cy + 2.0f),
                                new PointF(cx + 3.6f, cy - 1.8f)
                            });
                        } else if (e.Direction == ArrowDirection.Left) {
                            float cx = e.ArrowRectangle.Width > 0 ? (e.ArrowRectangle.Left + e.ArrowRectangle.Width / 2f) : 14f;
                            g.DrawLines(pen, new[] {
                                new PointF(cx + 2.0f, cy - 3.6f),
                                new PointF(cx - 2.0f, cy),
                                new PointF(cx + 2.0f, cy + 3.6f)
                            });
                        } else {
                            float cx = Math.Max(16f, menuW - 16f - e.Item.Bounds.X);
                            g.DrawLines(pen, new[] {
                                new PointF(cx - 2.2f, cy - 3.6f),
                                new PointF(cx + 1.8f, cy),
                                new PointF(cx - 2.2f, cy + 3.6f)
                            });
                        }
                    }
                } finally {
                    g.Restore(state);
                }
            }
        }

        sealed class ThemedMenuColorTable : ProfessionalColorTable {
            static ThemePalette Pal { get { return ThemePalette.Current(Style.Dark); } }
            public override Color ToolStripDropDownBackground { get { return VisualDesign.HighContrast ? SystemColors.Menu : Pal.Card; } }
            public override Color MenuBorder { get { return ResolveMenuBorderColor(Pal.Tokens, VisualDesign.HighContrast); } }
            public override Color ImageMarginGradientBegin { get { return ToolStripDropDownBackground; } }
            public override Color ImageMarginGradientMiddle { get { return ToolStripDropDownBackground; } }
            public override Color ImageMarginGradientEnd { get { return ToolStripDropDownBackground; } }
        }
    }
}
