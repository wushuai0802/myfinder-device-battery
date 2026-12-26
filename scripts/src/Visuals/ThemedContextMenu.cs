using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;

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
        const uint GaRoot = 2;

        [StructLayout(LayoutKind.Sequential)]
        struct NativeRect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct NativePoint { public int X, Y; }

        [DllImport("dwmapi.dll", PreserveSig = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        internal static Action<IntPtr> ForegroundActivator = delegate(IntPtr hwnd) {
            if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
        };

        internal static void ShowFromNoActivateWindow(ContextMenuStrip menu, Point screenPoint) {
            if (menu == null || menu.IsDisposed || menu.Disposing) return;
            menu.AutoClose = true;
            menu.Show(screenPoint);
            if (!menu.IsDisposed && menu.IsHandleCreated) {
                try {
                    ForegroundActivator(menu.Handle);
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("context_menu", "activate:" + ex.GetType().Name);
                }
            }
        }

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr WindowFromPoint(NativePoint point);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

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
            int menuW = Math.Max(0, menuBounds.Width);
            int menuH = Math.Max(0, menuBounds.Height);
            int minX = workArea.Left + 2;
            int maxX = Math.Max(minX, workArea.Right - menuW - 2);
            int targetX = Math.Max(minX, Math.Min(menuBounds.Left, maxX));

            int hardTop = workArea.Top + 2;
            int minY = hardTop;
            if (detectedTopBar.HasValue) {
                Rectangle bar = detectedTopBar.Value;
                if (bar.Height > 0 && bar.Height <= 96 && bar.Width >= screenBounds.Width / 2 && Math.Abs(bar.Top - screenBounds.Top) <= 8) {
                    minY = Math.Max(minY, bar.Bottom + 4);
                }
            }
            if (openedNearCursor && cursorPos.Y >= screenBounds.Top && cursorPos.Y - screenBounds.Top <= 48 && menuBounds.Top <= cursorPos.Y + 2) {
                // Top-edge docks/Finder bars (e.g. MyDockFinder) may not shrink WorkingArea.Top;
                // ensure a menu opened from a top-strip icon starts below the icon strip.
                minY = Math.Max(minY, cursorPos.Y + 16);
            }
            int fitBottomMaxY = Math.Max(hardTop, workArea.Bottom - menuH - 4);
            int effectiveMinY = Math.Min(minY, fitBottomMaxY);
            int targetY = Math.Max(effectiveMinY, Math.Min(menuBounds.Top, fitBottomMaxY));
            return new Point(targetX, targetY);
        }

        static Rectangle? TryDetectTopBarBounds(IntPtr menuHwnd, Point cursorPos, Rectangle screenBounds) {
            if (cursorPos.Y < screenBounds.Top || cursorPos.Y - screenBounds.Top > 96) return null;
            int probeX = Math.Max(screenBounds.Left + 4, Math.Min(cursorPos.X, screenBounds.Right - 4));
            foreach (int probeY in new[] { screenBounds.Top + 2, cursorPos.Y }) {
                try {
                    IntPtr hit = WindowFromPoint(new NativePoint { X = probeX, Y = probeY });
                    if (hit == IntPtr.Zero) continue;
                    IntPtr root = GetAncestor(hit, GaRoot);
                    if (root == IntPtr.Zero) root = hit;
                    if (root == menuHwnd) continue;
                    NativeRect nr;
                    if (!GetWindowRect(root, out nr)) continue;
                    var rect = new Rectangle(nr.Left, nr.Top, nr.Right - nr.Left, nr.Bottom - nr.Top);
                    if (rect.Height > 0 && rect.Height <= 96 && rect.Width >= screenBounds.Width / 2 && Math.Abs(rect.Top - screenBounds.Top) <= 8) {
                        return rect;
                    }
                } catch (Exception ex) { SafeDiagnostic.Transition("context_menu", "topbar_probe:" + ex.GetType().Name); }
            }
            return null;
        }

        static void HandleTopLevelMenuOpened(object sender, EventArgs e) {
            var menu = sender as ContextMenuStrip;
            if (menu == null || menu.IsDisposed || menu.Disposing || !menu.IsHandleCreated) return;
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
                Rectangle? topBar = nearCursor ? TryDetectTopBarBounds(menu.Handle, cursor, screen.Bounds) : null;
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

        static void ApplyWin11Corners(IntPtr hwnd) {
            if (hwnd == IntPtr.Zero) return;
            try {
                if (VisualDesign.HighContrast) {
                    int defaultCorner = 0; // DWMWCP_DEFAULT
                    int defaultBorder = unchecked((int)0xFFFFFFFF); // DWMWA_COLOR_DEFAULT
                    DwmSetWindowAttribute(hwnd, 33, ref defaultCorner, 4);
                    DwmSetWindowAttribute(hwnd, 34, ref defaultBorder, 4);
                    return;
                }
                int round = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(hwnd, 33, ref round, 4);
                var pal = ThemePalette.Current(Style.Dark);
                int border = ColorTranslator.ToWin32(pal.Border);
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
                bool dark;
                var pal = CurrentPalette(out dark);
                Color bg = VisualDesign.HighContrast ? SystemColors.Menu : pal.Card;
                e.Graphics.Clear(bg);
            }

            protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) {
                // Suppress legacy Win9x/Win7 vertical left gutter bar completely.
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) {
                if (e == null || e.Graphics == null || e.ToolStrip == null || e.ToolStrip.Width < 2 || e.ToolStrip.Height < 2) return;
                bool dark;
                var pal = CurrentPalette(out dark);
                Color border = VisualDesign.HighContrast ? SystemColors.WindowText : pal.Border;
                using (var pen = new Pen(border, 1f)) {
                    e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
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
                var g = e.Graphics;
                var state = g.Save();
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    // Strictly symmetric [6px .. menuWidth - 6px] Fluent pill in menu coordinates regardless of item.Bounds.X
                    int itemX = e.Item.Bounds.X;
                    float left = Math.Max(1f, 6f - itemX);
                    float right = Math.Max(left + 12f, menuW - 6f - itemX);
                    var rect = new RectangleF(left, 1.5f, right - left, Math.Max(8f, e.Item.Height - 3f));
                    Color fill = VisualDesign.HighContrast
                        ? SystemColors.Highlight
                        : (dark ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(18, 0, 0, 0));
                    CompactRenderer.Fill(g, rect, fill, 6f);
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
                Color fg = VisualDesign.HighContrast
                    ? (active ? SystemColors.HighlightText : (e.Item.Enabled ? SystemColors.MenuText : SystemColors.GrayText))
                    : (e.Item.Enabled ? pal.Foreground : pal.Muted);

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
                    Color fg = VisualDesign.HighContrast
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
                int y = e.Item.Height / 2;
                int itemX = e.Item.Bounds.X;
                int x1 = Math.Max(4, 12 - itemX);
                int x2 = Math.Max(x1 + 8, menuW - 12 - itemX);
                Color line = VisualDesign.HighContrast ? SystemColors.GrayText : Color.FromArgb(dark ? 110 : 60, pal.Border);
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
                Color fg = VisualDesign.HighContrast
                    ? ((e.Item.Selected || e.Item.Pressed) ? SystemColors.HighlightText : SystemColors.MenuText)
                    : pal.Muted;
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
            public override Color MenuBorder { get { return VisualDesign.HighContrast ? SystemColors.WindowText : Pal.Border; } }
            public override Color ImageMarginGradientBegin { get { return ToolStripDropDownBackground; } }
            public override Color ImageMarginGradientMiddle { get { return ToolStripDropDownBackground; } }
            public override Color ImageMarginGradientEnd { get { return ToolStripDropDownBackground; } }
        }
    }
}
