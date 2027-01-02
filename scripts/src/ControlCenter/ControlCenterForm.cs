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
    internal sealed partial class ControlCenterForm : Form {
        const int WS_CLIPCHILDREN = 0x02000000;
        const int WS_CLIPSIBLINGS = 0x04000000;
        const int WS_EX_COMPOSITED = 0x02000000;

        sealed class ViewportHostPanel : BufferedPanel {
            protected override CreateParams CreateParams {
                get {
                    var cp = base.CreateParams;
                    cp.Style |= WS_CLIPCHILDREN | WS_CLIPSIBLINGS;
                    return cp;
                }
            }
        }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.Style |= WS_CLIPCHILDREN;
                cp.ExStyle |= WS_EX_COMPOSITED;
                return cp;
            }
        }

        readonly TrayContext owner;
        readonly Action<string> copyText;
        readonly Action<string> openLink;
        readonly ControlCenterRail rail;
        readonly Panel pageViewport;
        readonly Panel pageHost;
        Bitmap micaBackdrop;
        readonly FluentOverlayScrollBar overlayScrollBar;
        readonly PageTransitionOverlay pageTransitionOverlay;
        readonly ControlCenterToast noticeBar;
        readonly Label noticeLabel;
        readonly Timer noticeTimer = new Timer { Interval = 3600 };
        readonly SpringChannel pageSlideT = new SpringChannel(0f, new SpringParams(460f, 0.96f, 0.008f, 0.05f));
        object pageMotionHandle;
        Control pageSlideContent;
        int pendingPageSwitchEpoch;
        bool pendingSupportScroll, pendingSupportHighlight, pendingSupportDialog;
        bool cardDragActive;
        Action cancelActiveCardDrag;
        readonly ContextMenuStrip pickerMenu = new ContextMenuStrip();
        readonly Timer skinStateTimer = new Timer { Interval = 650 };
        readonly Timer deferredRefreshTimer = new Timer { Interval = 120 };
        readonly bool ownsWindowIcon;
        readonly Icon windowIcon;
        bool windowIconDisposed;
        InlineDpiEditPopup activeInlineDpiPopup;
        ControlCenterLivePreview appearanceLivePreview;

        internal Func<string> ChooseAdaptationExportPath { get; set; }
        internal Func<System.Diagnostics.ProcessStartInfo, bool> AdaptationExportRunner { get; set; }
        internal Func<bool> PointerPressedReader { get; set; }

        ThemePalette palette;
        DialogTheme dialogTheme;
        bool dark;
        ControlCenterPage currentPage;
        string selectedDeviceKey;
        string inspectedNoBatteryKey;
        bool userSelectedNoBattery;
        bool cardHideAnimating;
        int selectedPlacementCard;
        int selectedPlacementPreset = -1;
        bool showNoBatteryDevices;
        bool showHiddenDevices;
        bool showHiddenNoBatteryDevices;
        bool loadingBounds, closing, rebuilding, deferredDataRefresh, inSizeMove;
        string lastDataSignature;

        Font titleFont, headingFont, bodyFont, subFont, boldFont, subBoldFont;
        Color secondary;
        float uiScale = 1f;
        float currentFontScale;

        internal float CurrentDpiScale { get { return uiScale; } }
        int S(int px) { return ControlCenterTokens.Px(px, uiScale); }
        Size Sz(int w, int h) { return ControlCenterTokens.Sz(w, h, uiScale); }
        Padding Sp(int all) { return ControlCenterTokens.Pad(all, uiScale); }
        Padding Sp(int l, int t, int r, int b) { return ControlCenterTokens.Pad(l, t, r, b, uiScale); }

        internal ControlCenterForm(TrayContext owner, ControlCenterPage initialPage, Action<string> copyText, Action<string> openLink) {
            this.owner = owner;
            this.copyText = copyText;
            this.openLink = openLink;
            currentPage = initialPage;

            Text = Localization.T("app.title", "MyFinder 控制中心");
            Name = "MyFinderControlCenterForm";
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            MinimizeBox = true;
            ShowInTaskbar = true;
            ShowIcon = true;
            KeyPreview = true;
            AutoScaleMode = AutoScaleMode.None;

            windowIcon = ControlCenterIconLoader.LoadWindowIcon(out ownsWindowIcon);
            if (windowIcon != null) Icon = windowIcon;

            uiScale = ResolveInitialDpiScale();
            LoadTheme();
            RebuildFonts();
            MinimumSize = Sz(MinLogicalWidth, MinLogicalHeight);
            ApplyInitialBounds();

            rail = new ControlCenterRail(palette, dark, uiScale);
            rail.SelectedPage = currentPage;
            rail.PageSelected += delegate(object sender, ControlCenterPage page) { SelectPage(page); };
            rail.SupporterBadgeClicked += delegate { OpenSupporterHonorDialog(); };

            noticeBar = new ControlCenterToast(palette, dark, uiScale);
            ThemedContextMenu.Apply(pickerMenu);
            noticeLabel = new Label { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Visible = false };
            noticeBar.Controls.Add(noticeLabel);
            noticeTimer.Tick += delegate { noticeTimer.Stop(); if (!IsDisposed) noticeBar.BeginDismiss(true); };
            skinStateTimer.Tick += delegate {
                skinStateTimer.Stop();
                if (!IsDisposed && !Disposing && !closing && (currentPage == ControlCenterPage.DesktopPlugins || currentPage == ControlCenterPage.Settings)) RebuildCurrentPage();
            };
            deferredRefreshTimer.Tick += delegate {
                if (IsDisposed || Disposing || closing || !deferredDataRefresh) {
                    deferredRefreshTimer.Stop();
                    return;
                }
                if (ShouldDeferDataRefresh()) return;
                deferredRefreshTimer.Stop();
                RefreshData();
            };

            pageViewport = new ViewportHostPanel {
                Name = "PageViewportHost",
                Dock = DockStyle.Fill,
                BackColor = palette.WindowBackground,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };
            var innerHost = new FluentScrollInnerPanel {
                AutoScroll = true,
                Padding = Sp(30, 14, 30, 24),
                BackColor = palette.WindowBackground,
                DpiScale = uiScale
            };
            pageHost = innerHost;
            pageHost.Paint += delegate(object sender, PaintEventArgs e) { DrawMicaBackdrop(e.Graphics, pageHost); };
            DialogScrollbars.Track(pageHost, dialogTheme);
            overlayScrollBar = new FluentOverlayScrollBar(innerHost, palette, dark, uiScale);
            pageTransitionOverlay = new PageTransitionOverlay { Name = "PageTransitionOverlay" };
            pageTransitionOverlay.InteractionInterrupted += delegate { EndPageSlideAnimation(); };
            innerHost.ViewportScrolled += delegate {
                if (IsDisposed || Disposing || closing) return;
                CloseInlineDpiPopup();
                overlayScrollBar.PokeVisible();
            };
            pageViewport.Resize += delegate {
                if (IsDisposed || Disposing || closing) return;
                CloseInlineDpiPopup();
                SyncPageViewportLayout();
            };
            pageHost.MouseDown += delegate { if (globalSearchExpanded) CollapseGlobalSearch(); };
            rail.MouseDown += delegate { if (globalSearchExpanded) CollapseGlobalSearch(); };
            pageViewport.Controls.Add(pageHost);
            pageViewport.Controls.Add(overlayScrollBar);
            pageViewport.Controls.Add(pageTransitionOverlay);
            overlayScrollBar.BringToFront();

            InitializeGlobalSearch();

            pageViewport.Controls.Add(globalSearchDropdown);
            Controls.Add(pageViewport);
            Controls.Add(globalSearchTopStrip);
            Controls.Add(rail);
            Controls.Add(noticeBar);
            noticeBar.BringToFront();
            globalSearchDropdown.BringToFront();

            SyncResponsiveLayout();
            ApplyChromeColors();
            RebuildCurrentPage(true);
            LayoutGlobalSearch();
            LayoutToast();
            Resize += delegate {
                if (IsDisposed || Disposing || closing) return;
                CloseInlineDpiPopup();
                EndPageSlideAnimation();
                SyncResponsiveLayout();
                LayoutGlobalSearch();
                LayoutToast();
            };
            LocationChanged += delegate {
                if (IsDisposed || Disposing || closing) return;
                CloseInlineDpiPopup();
            };
            Deactivate += delegate {
                if (IsDisposed || Disposing || closing) return;
                CloseInlineDpiPopup();
                if (capturingHotkeySlot != null) StopHotkeyCapture(true);
                if (globalSearchExpanded) CollapseGlobalSearch();
            };
        }

        internal static float NormalizeDpiScale(float scale) {
            if (Single.IsNaN(scale) || Single.IsInfinity(scale) || scale < 1f) return 1f;
            return scale > 5f ? 5f : scale;
        }

        float ResolveInitialDpiScale() {
            var saved = DeviceSettings.Current.ControlCenterBounds;
            if (DialogDpi.DeviceDpiReader == DialogDpi.DefaultDeviceDpi && saved != null && saved.HasPosition && saved.Width >= 600 && saved.Height >= 420) {
                int dpi = NativeDisplay.DpiAt(new Point(saved.X + saved.Width / 2, saved.Y + saved.Height / 2));
                if (dpi >= 96) return NormalizeDpiScale(dpi / 96f);
            }
            return NormalizeDpiScale(DialogDpi.Scale(this));
        }

        internal ControlCenterPage CurrentPage { get { return currentPage; } }
        internal string SelectedDeviceKey { get { return selectedDeviceKey; } }
        internal Func<string, string> BrowseInstallDirectory { get; set; }
        internal static Func<SupportDonationAssets> SupportAssetsLoaderOverride { get; set; }
        SupportDonationAssets supportAssets;
        readonly ToolTip installTip = new ToolTip();
        string capturingHotkeySlot;
        ControlCenterButton capturingHotkeyButton;
        bool historyShowWeek;
        bool updateBannerDismissed;
        string compatibilitySearchQuery = "";
        string audioBindingScopeKey;

        // Global top-pinned smart search strip & floating results dropdown
        sealed class GlobalSearchOutsideClickFilter : IMessageFilter {
            readonly ControlCenterForm owner;
            internal GlobalSearchOutsideClickFilter(ControlCenterForm owner) { this.owner = owner; }
            public bool PreFilterMessage(ref Message m) {
                if ((m.Msg == 0x0201 || m.Msg == 0x0204) && owner != null && !owner.IsDisposed && owner.globalSearchExpanded) {
                    Point pt = Cursor.Position;
                    bool inBar = owner.globalSearchBar != null && !owner.globalSearchBar.IsDisposed && owner.globalSearchBar.RectangleToScreen(owner.globalSearchBar.ClientRectangle).Contains(pt);
                    bool inDd = owner.globalSearchDropdown != null && !owner.globalSearchDropdown.IsDisposed && owner.globalSearchDropdown.Visible && owner.globalSearchDropdown.RectangleToScreen(owner.globalSearchDropdown.ClientRectangle).Contains(pt);
                    if (!inBar && !inDd) {
                        owner.CollapseGlobalSearch();
                    }
                }
                return false;
            }
        }

        BufferedPanel globalSearchTopStrip;
        BufferedPanel globalSearchBar;
        TextBox globalSearchInput;
        Panel globalSearchDropdown;
        Panel globalSearchHeader;
        BufferedPanel globalSearchScrollHost;
        FlowLayoutPanel globalSearchResults;
        Label globalSearchCatalogBadge;
        Action layoutGlobalSearchHeader;
        GlobalSearchOutsideClickFilter globalSearchFilter;
        sealed class AutoHeightPagePanel : BufferedPanel {
            bool syncingPageLayout;
            internal AutoHeightPagePanel() {
                AutoSize = true;
                AutoSizeMode = AutoSizeMode.GrowAndShrink;
            }
            protected override void OnLayout(LayoutEventArgs levent) {
                base.OnLayout(levent);
                if (syncingPageLayout || !AutoSize || AutoSizeMode != AutoSizeMode.GrowAndShrink || IsDisposed || Disposing || Controls.Count == 0) return;
                syncingPageLayout = true;
                try {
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
                    int exactH = Math.Max(Padding.Vertical, maxBottom + Padding.Bottom);
                    if (Math.Abs(Height - exactH) >= 1) Height = exactH;
                } finally {
                    syncingPageLayout = false;
                }
            }
        }

        readonly SpringChannel searchExpandT = new SpringChannel(0f, new SpringParams(320f, 0.96f, 0.002f, 0.01f));
        readonly SpringChannel searchDropT = new SpringChannel(0f, new SpringParams(340f, 0.94f, 0.002f, 0.01f));
        object searchMotionHandle;
        bool globalSearchExpanded;
        bool globalSearchHovered;
        bool globalSearchClearHovered;
        int cachedSearchContentH = 116;
        Action globalSearchFirstAction;

        internal bool GlobalSearchExpanded { get { return globalSearchExpanded; } }

        static string SearchCatalogText() {
            int readers = CompatibilityCatalog.ReaderCount;
            return readers > 0
                ? Localization.Format("search.readers", "已内置 {0} 个读取器 · {1} 个方案族（断网可用）", readers, CompatibilityCatalog.FamilyCount)
                : Localization.T("search.title", "全局智能检索（设备 · 设置 · 离线兼容库）");
        }

        void InitializeGlobalSearch() {
            globalSearchTopStrip = new BufferedPanel {
                Name = "GlobalSearchTopStrip",
                Dock = DockStyle.Top,
                Height = S(48),
                BackColor = palette.WindowBackground
            };
            globalSearchTopStrip.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                PaintSearchBackdrop(g, globalSearchTopStrip);
                Color div = VisualDesign.HighContrast ? SystemColors.WindowText : palette.Tokens[ThemeColor.BarDivider];
                using (var pen = new Pen(div, 1f)) {
                    g.DrawLine(pen, 0, globalSearchTopStrip.Height - 1, globalSearchTopStrip.Width, globalSearchTopStrip.Height - 1);
                }
            };
            globalSearchTopStrip.MouseDown += delegate { if (globalSearchExpanded) CollapseGlobalSearch(); };

            globalSearchBar = new BufferedPanel {
                Name = "GlobalSearchBar",
                Cursor = NativeCursors.Hand
            };
            globalSearchInput = new TextBox {
                Name = "CompatibilitySearchTextBox",
                BorderStyle = BorderStyle.None,
                ShortcutsEnabled = true,
                Visible = false
            };
            globalSearchInput.HandleCreated += delegate {
                SendMessageCueBanner(globalSearchInput.Handle, EM_SETCUEBANNER, new IntPtr(1), "输入设备名、型号或设置项… 按 Esc 收起");
            };
            globalSearchInput.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Control && e.KeyCode == Keys.A) {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    globalSearchInput.SelectAll();
                    return;
                }
                if (e.KeyCode == Keys.Escape) {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    CollapseGlobalSearch();
                    return;
                }
                if (e.KeyCode == Keys.Enter) {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    if (globalSearchFirstAction != null) {
                        var act = globalSearchFirstAction;
                        act();
                    }
                }
            };
            globalSearchInput.TextChanged += delegate {
                compatibilitySearchQuery = globalSearchInput.Text ?? "";
                if (!globalSearchExpanded && compatibilitySearchQuery.Length > 0) {
                    ExpandGlobalSearch(false);
                }
                RenderGlobalSearchResults(compatibilitySearchQuery);
                globalSearchBar.Invalidate();
            };
            globalSearchBar.Controls.Add(globalSearchInput);

            globalSearchBar.MouseEnter += delegate { globalSearchHovered = true; globalSearchBar.Invalidate(); };
            globalSearchBar.MouseLeave += delegate { globalSearchHovered = false; globalSearchClearHovered = false; globalSearchBar.Invalidate(); };
            globalSearchBar.MouseMove += delegate(object sender, MouseEventArgs e) {
                bool overClear = globalSearchExpanded && !String.IsNullOrEmpty(globalSearchInput.Text) && e.X >= globalSearchBar.Width - S(34);
                if (overClear != globalSearchClearHovered) {
                    globalSearchClearHovered = overClear;
                    globalSearchBar.Invalidate();
                }
            };
            globalSearchBar.MouseDown += delegate(object sender, MouseEventArgs e) {
                if (e.Button != MouseButtons.Left) return;
                if (!globalSearchExpanded) {
                    ExpandGlobalSearch(true);
                    return;
                }
                if (!String.IsNullOrEmpty(globalSearchInput.Text) && e.X >= globalSearchBar.Width - S(34)) {
                    globalSearchInput.Text = "";
                    globalSearchInput.Focus();
                    return;
                }
                if (e.X <= S(34)) {
                    CollapseGlobalSearch();
                    return;
                }
                globalSearchInput.Focus();
            };
            globalSearchBar.Paint += delegate(object sender, PaintEventArgs e) { PaintGlobalSearchBar(e.Graphics); };
            globalSearchTopStrip.Controls.Add(globalSearchBar);

            globalSearchDropdown = new BufferedPanel {
                Name = "GlobalSearchDropdown",
                Visible = false,
                Padding = Sp(10, 8, 10, 10)
            };
            globalSearchDropdown.SizeChanged += delegate { UpdateGlobalSearchDropdownRegion(); };
            globalSearchDropdown.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                DrawMicaBackdrop(g, globalSearchDropdown);
                var state = g.Save();
                try {
                    g.ScaleTransform(uiScale, uiScale);
                    var rect = new RectangleF(.5f, .5f, globalSearchDropdown.Width / uiScale - 1f, globalSearchDropdown.Height / uiScale - 1f);
                    ThemeSurfaceRenderer.DrawSearch(g, rect, palette, dropdown: true);
                } finally { g.Restore(state); }
            };

            globalSearchHeader = new Panel { Name = "GlobalSearchHeader", Dock = DockStyle.Top, Height = S(30), BackColor = palette.Card, Margin = Padding.Empty };
            globalSearchCatalogBadge = new Label {
                Name = "GlobalSearchCatalogBadge",
                Text = SearchCatalogText(),
                Font = subFont,
                ForeColor = secondary,
                BackColor = palette.Card,
                AutoSize = true,
                AutoEllipsis = true,
                Location = new Point(S(4), S(6))
            };
            var reqBtn = new ThemedLinkLabel {
                Name = "RequestDeviceSupportButton",
                Text = Localization.T("search.request", "申请新设备适配 →"),
                Font = subFont,
                AutoSize = true,
                BackColor = palette.Card,
                LinkBehavior = LinkBehavior.HoverUnderline
            };
            reqBtn.Click += delegate {
                CollapseGlobalSearch();
                OpenDeviceSupportFeedback();
            };
            globalSearchHeader.Controls.Add(globalSearchCatalogBadge);
            globalSearchHeader.Controls.Add(reqBtn);
            layoutGlobalSearchHeader = delegate {
                if (globalSearchHeader == null || globalSearchHeader.IsDisposed) return;
                int cw = globalSearchHeader.ClientSize.Width;
                if (cw <= 0) return;
                int reqW = Math.Max(reqBtn.Width, reqBtn.GetPreferredSize(Size.Empty).Width);
                reqBtn.Location = new Point(Math.Max(S(140), cw - reqW - S(4)), S(6));
                globalSearchCatalogBadge.Location = new Point(S(4), S(6));
                globalSearchCatalogBadge.MaximumSize = new Size(Math.Max(S(120), reqBtn.Left - S(12)), S(22));
            };
            globalSearchHeader.Resize += delegate { layoutGlobalSearchHeader(); };
            layoutGlobalSearchHeader();

            globalSearchScrollHost = new FluentScrollInnerPanel {
                Name = "GlobalSearchScrollHost",
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = palette.Card,
                Padding = Sp(0, 4, 0, 0)
            };
            DialogScrollbars.Track(globalSearchScrollHost, dialogTheme);

            globalSearchResults = new FlowLayoutPanel {
                Name = "CompatibilityResultsPanel",
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = palette.Card,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            globalSearchScrollHost.Controls.Add(globalSearchResults);

            globalSearchDropdown.Controls.Add(globalSearchScrollHost);
            globalSearchDropdown.Controls.Add(globalSearchHeader);
        }

        void EnsureSearchOutsideFilter(bool active) {
            if (active) {
                if (globalSearchFilter == null) {
                    globalSearchFilter = new GlobalSearchOutsideClickFilter(this);
                    Application.AddMessageFilter(globalSearchFilter);
                }
            } else if (globalSearchFilter != null) {
                Application.RemoveMessageFilter(globalSearchFilter);
                globalSearchFilter = null;
            }
        }

        void OpenDeviceSupportFeedback() {
            owner.OpenFeedbackFromHost(this, true, ControlCenterTokens.SafeCopyToClipboard, ControlCenterTokens.SafeOpenWebUrl);
        }

        void EnsureSearchMotion() {
            if (searchMotionHandle != null || IsDisposed) return;
            searchMotionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing || closing) { searchMotionHandle = null; return false; }
                bool a1 = searchExpandT.Step(dt);
                bool a2 = searchDropT.Step(dt);
                LayoutGlobalSearch();
                if (globalSearchBar != null && !globalSearchBar.IsDisposed) globalSearchBar.Invalidate();
                if (!globalSearchExpanded && globalSearchDropdown != null && !globalSearchDropdown.IsDisposed && globalSearchDropdown.Visible && searchDropT.Value <= 0.02f) {
                    globalSearchDropdown.Visible = false;
                }
                bool keep = a1 || a2;
                if (!keep) searchMotionHandle = null;
                return keep;
            });
        }

        internal void ExpandGlobalSearch(bool focusInput = true) {
            if (IsDisposed || Disposing || closing || globalSearchBar == null || globalSearchBar.IsDisposed) return;
            globalSearchExpanded = true;
            globalSearchBar.Cursor = Cursors.IBeam;
            globalSearchInput.Visible = true;
            if (globalSearchInput.IsHandleCreated) {
                SendMessageCueBanner(globalSearchInput.Handle, EM_SETCUEBANNER, new IntPtr(1), "输入设备名、型号或设置项… 按 Esc 收起");
            }
            EnsureSearchOutsideFilter(true);
            bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            searchExpandT.SetTarget(1f, anim);
            searchDropT.SetTarget(1f, anim);
            // Position and size the dropdown BEFORE rendering rows and showing it, so ReducedMotion
            // (and frame 0 of animated open) never displays WinForms' default 200x100 panel at (0,0).
            LayoutGlobalSearch();
            RenderGlobalSearchResults(globalSearchInput.Text);
            globalSearchDropdown.Visible = true;
            globalSearchDropdown.BringToFront();
            LayoutGlobalSearch();
            if (layoutGlobalSearchHeader != null) layoutGlobalSearchHeader();
            if (!searchExpandT.Settled || !searchDropT.Settled) EnsureSearchMotion();
            globalSearchBar.Invalidate();
            if (focusInput && globalSearchInput.CanFocus) {
                globalSearchInput.Focus();
                globalSearchInput.SelectionStart = globalSearchInput.Text.Length;
                globalSearchInput.SelectionLength = 0;
            }
        }

        internal void CollapseGlobalSearch() {
            if (IsDisposed || Disposing || closing || globalSearchBar == null || globalSearchBar.IsDisposed) return;
            bool wasExpanded = globalSearchExpanded;
            globalSearchExpanded = false;
            globalSearchClearHovered = false;
            EnsureSearchOutsideFilter(false);
            globalSearchBar.Cursor = NativeCursors.Hand;
            if (globalSearchInput.Focused && ContainsFocus && Form.ActiveForm == this) pageHost.Focus();
            globalSearchInput.Visible = false;
            bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            searchExpandT.SetTarget(0f, anim);
            searchDropT.SetTarget(0f, anim);
            if (!anim || searchDropT.Value <= 0.02f) {
                globalSearchDropdown.Visible = false;
            }
            if (!searchExpandT.Settled || !searchDropT.Settled) EnsureSearchMotion();
            LayoutGlobalSearch();
            globalSearchBar.Invalidate();
            if (wasExpanded && deferredDataRefresh) {
                if (!ShouldDeferDataRefresh()) {
                    deferredRefreshTimer.Stop();
                    RefreshData();
                } else {
                    EnsureDeferredRefreshPoll();
                }
            }
        }

        void ApplyGlobalSearchTheme() {
            if (globalSearchBar == null || globalSearchBar.IsDisposed) return;
            if (globalSearchTopStrip != null && !globalSearchTopStrip.IsDisposed) {
                globalSearchTopStrip.BackColor = palette.WindowBackground;
                globalSearchTopStrip.Height = S(48);
                globalSearchTopStrip.Invalidate();
            }
            globalSearchBar.BackColor = palette.WindowBackground;
            AssignFont(globalSearchInput, subFont);
            globalSearchInput.BackColor = ThemeSurfaceRenderer.SearchFill(palette);
            globalSearchInput.ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : palette.Foreground;
            globalSearchDropdown.BackColor = palette.Card;
            globalSearchDropdown.Padding = Sp(10, 8, 10, 10);
            UpdateGlobalSearchDropdownRegion();
            if (globalSearchHeader != null && !globalSearchHeader.IsDisposed) {
                globalSearchHeader.BackColor = palette.Card;
                globalSearchHeader.Height = S(30);
                globalSearchHeader.Invalidate();
            }
            if (globalSearchScrollHost != null && !globalSearchScrollHost.IsDisposed) {
                globalSearchScrollHost.BackColor = palette.Card;
                globalSearchScrollHost.Padding = Sp(0, 4, 0, 0);
                globalSearchScrollHost.Invalidate();
            }
            globalSearchResults.BackColor = palette.Card;
            if (globalSearchCatalogBadge != null) {
                AssignFont(globalSearchCatalogBadge, subFont);
                globalSearchCatalogBadge.Text = SearchCatalogText();
                globalSearchCatalogBadge.ForeColor = secondary;
                globalSearchCatalogBadge.BackColor = palette.Card;
            }
            var reqControls = globalSearchDropdown.Controls.Find("RequestDeviceSupportButton", true);
            if (reqControls != null && reqControls.Length > 0 && reqControls[0] is LinkLabel) {
                var lnk = (LinkLabel)reqControls[0];
                AssignFont(lnk, subFont);
                lnk.Text = Localization.T("search.request", "申请新设备适配 →");
                lnk.BackColor = palette.Card;
                lnk.LinkColor = VisualDesign.HighContrast ? SystemColors.HotTrack : palette.Accent;
                lnk.ActiveLinkColor = palette.Selected;
                lnk.VisitedLinkColor = lnk.LinkColor;
            }
            if (layoutGlobalSearchHeader != null) layoutGlobalSearchHeader();
            LayoutGlobalSearch();
            if (globalSearchDropdown.Visible) {
                RenderGlobalSearchResults(globalSearchInput.Text);
            } else if (globalSearchResults != null && !globalSearchResults.IsDisposed) {
                while (globalSearchResults.Controls.Count > 0) {
                    var old = globalSearchResults.Controls[0];
                    globalSearchResults.Controls.RemoveAt(0);
                    old.Dispose();
                }
            }
            globalSearchBar.Invalidate();
            globalSearchDropdown.Invalidate();
        }

        void UpdateGlobalSearchDropdownRegion() {
            if (globalSearchDropdown == null || globalSearchDropdown.IsDisposed) return;
            int w = globalSearchDropdown.Width;
            int h = globalSearchDropdown.Height;
            if (w <= 4 || h <= 4) return;
            float rad = Math.Min(uiScale * ThemeSurfaceRenderer.SearchRadius(palette), Math.Min(w, h) / 2f);
            Region oldRegion = globalSearchDropdown.Region;
            using (var gp = VisualDesign.RoundRect(0f, 0f, w, h, rad)) {
                globalSearchDropdown.Region = new Region(gp);
            }
            if (oldRegion != null) oldRegion.Dispose();
        }

        internal static Rectangle ComputeSearchDropdownBoundsInViewport(Size viewportSize, int searchBarWidth, int cachedContentHeight, float dropT, float dpiScale) {
            float s = NormalizeDpiScale(dpiScale);
            int vpW = Math.Max(ControlCenterTokens.Px(200, s), viewportSize.Width);
            int vpH = Math.Max(ControlCenterTokens.Px(140, s), viewportSize.Height);
            int minPad = ControlCenterTokens.Px(8, s);
            int idealPad = ControlCenterTokens.Px(16, s);
            int pad = Math.Max(minPad, Math.Min(idealPad, Math.Max(minPad, (vpW - ControlCenterTokens.Px(220, s)) / 2)));
            int maxSafeW = Math.Max(ControlCenterTokens.Px(180, s), vpW - pad * 2);
            int preferredW = Math.Max(searchBarWidth, Math.Min(ControlCenterTokens.Px(500, s), maxSafeW));
            int ddW = Math.Min(ControlCenterTokens.Px(500, s), Math.Min(maxSafeW, preferredW));
            int ddX = Math.Max(pad, Math.Min(vpW - pad - ddW, (vpW - ddW) / 2));
            int baseDdY = ControlCenterTokens.Px(4, s);
            float t = Math.Max(0f, Math.Min(1f, dropT));
            int ddY = Math.Max(0, baseDdY - (int)Math.Round((1f - t) * ControlCenterTokens.Px(8, s)));
            int maxH = Math.Max(ControlCenterTokens.Px(120, s), Math.Min(ControlCenterTokens.Px(400, s), vpH - baseDdY - ControlCenterTokens.Px(16, s)));
            int contentH = Math.Max(ControlCenterTokens.Px(116, s), cachedContentHeight);
            int targetDdH = Math.Max(ControlCenterTokens.Px(116, s), Math.Min(maxH, contentH));
            int ddH = Math.Max(ControlCenterTokens.Px(24, s), (int)Math.Round(targetDdH * (0.25f + 0.75f * t)));
            if (ddY + ddH > vpH - ControlCenterTokens.Px(8, s)) {
                ddH = Math.Max(ControlCenterTokens.Px(24, s), vpH - ControlCenterTokens.Px(8, s) - ddY);
            }
            return new Rectangle(ddX, ddY, ddW, ddH);
        }

        internal static int ComputeRailOverlapPx(Rectangle railBoundsOnForm, Rectangle dropdownBoundsOnForm) {
            int overlap = Math.Min(railBoundsOnForm.Right, dropdownBoundsOnForm.Right) - Math.Max(railBoundsOnForm.Left, dropdownBoundsOnForm.Left);
            return overlap > 0 ? overlap : 0;
        }

        void LayoutGlobalSearch() {
            if (globalSearchBar == null || globalSearchBar.IsDisposed || rail == null || globalSearchTopStrip == null) return;
            int contentLeft = rail.Right;
            int contentW = Math.Max(S(240), ClientSize.Width - contentLeft);
            int stripW = Math.Max(S(240), globalSearchTopStrip.ClientSize.Width > 0 ? globalSearchTopStrip.ClientSize.Width : contentW);
            int stripH = globalSearchTopStrip.Height > 0 ? globalSearchTopStrip.Height : S(48);
            int collapsedW = Math.Min(S(280), Math.Max(S(180), stripW - S(120)));
            int expandedW = Math.Min(S(480), Math.Max(S(220), stripW - S(32)));
            float expandT = Math.Max(0f, Math.Min(1f, searchExpandT.Value));
            float dropT = Math.Max(0f, Math.Min(1f, searchDropT.Value));
            int barW = Math.Max(S(160), Math.Min(stripW - S(24), (int)Math.Round(collapsedW + (expandedW - collapsedW) * expandT)));
            int barH = S(34);
            int barX = Math.Max(S(12), (stripW - barW) / 2);
            int barY = Math.Max(S(4), (stripH - barH) / 2);
            var targetBarBounds = new Rectangle(barX, barY, barW, barH);
            if (globalSearchBar.Bounds != targetBarBounds) {
                globalSearchBar.SetBounds(barX, barY, barW, barH);
            }

            if (globalSearchInput.Visible) {
                int inputLeft = S(34);
                int inputRightPad = S(32);
                int ih = Math.Max(S(16), globalSearchInput.PreferredHeight);
                int iy = Math.Max(S(5), (barH - ih) / 2);
                var targetInputBounds = new Rectangle(inputLeft, iy, Math.Max(S(80), barW - inputLeft - inputRightPad), ih);
                if (globalSearchInput.Bounds != targetInputBounds) {
                    globalSearchInput.SetBounds(targetInputBounds.X, targetInputBounds.Y, targetInputBounds.Width, targetInputBounds.Height);
                }
            }

            if (globalSearchDropdown != null && !globalSearchDropdown.IsDisposed && (globalSearchDropdown.Visible || globalSearchExpanded)) {
                Size vpSz = (pageViewport != null && !pageViewport.IsDisposed && pageViewport.ClientSize.Width > 0 && pageViewport.ClientSize.Height > 0)
                    ? pageViewport.ClientSize
                    : new Size(contentW, Math.Max(S(180), ClientSize.Height - globalSearchTopStrip.Bottom));
                var targetDdBounds = ComputeSearchDropdownBoundsInViewport(vpSz, barW, cachedSearchContentH, dropT, uiScale);
                if (globalSearchDropdown.Bounds != targetDdBounds) {
                    globalSearchDropdown.SetBounds(targetDdBounds.X, targetDdBounds.Y, targetDdBounds.Width, targetDdBounds.Height);
                }
                if (globalSearchDropdown.Visible) globalSearchDropdown.BringToFront();
                if (layoutGlobalSearchHeader != null) layoutGlobalSearchHeader();
            }
        }

        void PaintSearchBackdrop(Graphics g, Control target) {
            g.Clear(palette.WindowBackground);
            if (VisualDesign.HighContrast) return;
            DrawMicaBackdrop(g, target);
            using (var brush = new SolidBrush(palette.Tokens[ThemeColor.BarBackground]))
                g.FillRectangle(brush, target.ClientRectangle);
        }

        void PaintGlobalSearchBar(Graphics g) {
            PaintSearchBackdrop(g, globalSearchBar);
            float scale = Math.Max(1f, uiScale);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                using (CompactRenderer.BeginControlTextSurface(g)) {
                float lw = globalSearchBar.Width / scale;
                float lh = globalSearchBar.Height / scale;
                float et = Math.Max(0f, Math.Min(1f, searchExpandT.Value));
                var rect = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                ThemeSurfaceRenderer.DrawSearch(g, rect, palette, globalSearchHovered, et);

                // Crisp search magnifying glass icon with smooth focus tint
                Color idleIconCol = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(globalSearchHovered ? 245 : 205, secondary);
                Color focusIconCol = VisualDesign.HighContrast ? SystemColors.Highlight : palette.Accent;
                Color iconCol = SharedMotionDriver.LerpColor(idleIconCol, focusIconCol, et);
                VectorIconRegistry.Draw(g, "search", new RectangleF(8f, (lh - 20f) / 2f, 20f, 20f), iconCol, IconRenderMode.Outline);

                if (!globalSearchExpanded && et < 0.7f) {
                    float hintFade = Math.Max(0f, Math.Min(1f, 1f - et * 1.45f));
                    int txtAlpha = (int)Math.Round((globalSearchHovered ? 255 : 215) * hintFade);
                    if (txtAlpha > 8) {
                        Color baseTxt = VisualDesign.HighContrast ? SystemColors.WindowText : (globalSearchHovered ? palette.Foreground : secondary);
                        Color txtCol = Color.FromArgb(txtAlpha, baseTxt);
                        string hint = String.IsNullOrWhiteSpace(compatibilitySearchQuery) ? Localization.T("search.hint", "搜索设备、型号或设置…") : compatibilitySearchQuery.Trim();
                        CompactRenderer.DrawLabel(g, hint, new RectangleF(30f, 0f, Math.Max(40f, lw - 84f), lh), 12f, false, txtCol, StringAlignment.Near);
                        // Clean keycap badge fades smoothly as bar expands
                        var kbdRect = new RectangleF(lw - 50f, (lh - 18f) / 2f, 38f, 18f);
                        if (!VisualDesign.HighContrast) {
                            CompactRenderer.Fill(g, kbdRect, Color.FromArgb((int)Math.Round((dark ? 34 : 18) * hintFade), palette.Foreground), 4.5f);
                            using (var kp = VisualDesign.RoundRect(kbdRect.X, kbdRect.Y, kbdRect.Width, kbdRect.Height, 4.5f))
                            using (var kpen = new Pen(Color.FromArgb((int)Math.Round((dark ? 52 : 34) * hintFade), palette.Border), 0.9f)) g.DrawPath(kpen, kp);
                        }
                        CompactRenderer.DrawLabel(g, "Ctrl+K", kbdRect, 10f, false, Color.FromArgb((int)Math.Round((globalSearchHovered ? 235 : 185) * hintFade), secondary), StringAlignment.Center);
                    }
                } else if (globalSearchExpanded && !String.IsNullOrEmpty(globalSearchInput.Text)) {
                    var clrRect = new RectangleF(lw - 29f, (lh - 20f) / 2f, 20f, 20f);
                    if (globalSearchClearHovered && !VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, clrRect, Color.FromArgb(dark ? 32 : 20, palette.Foreground), 10f);
                    }
                    Color xCol = globalSearchClearHovered ? palette.Foreground : secondary;
                    VectorIconRegistry.Draw(g, "close", clrRect, xCol, IconRenderMode.Outline);
                }
                }
            } finally { g.Restore(st); }
        }

        void RenderGlobalSearchResults(string query) {
            if (globalSearchResults == null || globalSearchResults.IsDisposed) return;
            globalSearchFirstAction = null;
            string trimmed = (query ?? "").Trim();
            int contentLeft = rail != null ? rail.Right : S(210);
            int contentW = Math.Max(S(320), ClientSize.Width - contentLeft);
            int fallbackDdW = Math.Min(S(500), contentW - S(48));
            int actualDdW = (globalSearchDropdown != null && globalSearchDropdown.Width >= S(280)) ? globalSearchDropdown.Width : Math.Max(S(320), fallbackDdW);
            int scrollPad = SystemInformation.VerticalScrollBarWidth + S(28);
            int rowW = Math.Max(S(240), actualDdW - scrollPad);

            globalSearchResults.SuspendLayout();
            try {
                while (globalSearchResults.Controls.Count > 0) {
                    var old = globalSearchResults.Controls[0];
                    globalSearchResults.Controls.RemoveAt(0);
                    old.Dispose();
                }

                // 1. Live local devices matching query
                var liveItems = BuildDeviceItems();
                if (trimmed.Length > 0 && liveItems.Count > 0) {
                    string lower = trimmed.ToLowerInvariant();
                    var matchedDevices = new List<ControlCenterDeviceItem>();
                    for (int i = 0; i < liveItems.Count && matchedDevices.Count < 4; i++) {
                        var it = liveItems[i];
                        string devDesc = String.Join(" · ", new[] { it.Transport, it.StateText, it.VerificationText }).Trim(' ', '·');
                        string hay = ((it.Name ?? "") + " " + devDesc + " " + (it.Kind ?? "") + " " + (it.Key ?? "")).ToLowerInvariant();
                        if (hay.IndexOf(lower, StringComparison.Ordinal) >= 0) matchedDevices.Add(it);
                    }
                    if (matchedDevices.Count > 0) {
                        AddGlobalSearchSectionHeading("本机已识别设备");
                        for (int i = 0; i < matchedDevices.Count; i++) {
                            var dev = matchedDevices[i];
                            string pct = dev.Battery != null && dev.Battery.Percent.HasValue ? (" · " + dev.Battery.Percent.Value + "%") : "";
                            string sub = !String.IsNullOrEmpty(dev.StateText)
                                ? ((String.IsNullOrEmpty(dev.Transport) ? "" : dev.Transport + " · ") + dev.StateText)
                                : (dev.NoBatteryReason ?? dev.Transport ?? "设备详情");
                            Action goDev = delegate {
                                CollapseGlobalSearch();
                                if (dev.HiddenFromNoBatteryList) {
                                    showHiddenNoBatteryDevices = true;
                                    showNoBatteryDevices = true;
                                }
                                SelectDeviceKey(dev.Key);
                                SelectPage(ControlCenterPage.Devices);
                                ShowNotice("已定位到设备：" + dev.Name);
                            };
                            if (globalSearchFirstAction == null) globalSearchFirstAction = goDev;
                            globalSearchResults.Controls.Add(CreateGlobalSearchRow(dev.Name + pct, sub, "设备", rowW, goDev));
                        }
                    }
                }

                // 2. Fuzzy setting & feature recommendations + command palette actions
                var settingMatches = ControlCenterSearchIndex.Search(trimmed, trimmed.Length == 0 ? 5 : 6);
                if (settingMatches.Count > 0) {
                    AddGlobalSearchSectionHeading(trimmed.Length == 0 ? "常用命令与设置推荐" : "命令、设置与功能推荐");
                    for (int i = 0; i < settingMatches.Count; i++) {
                        var sItem = settingMatches[i];
                        bool isCmd = !String.IsNullOrEmpty(sItem.ActionId);
                        Action goSetting = delegate {
                            CollapseGlobalSearch();
                            if (!String.IsNullOrEmpty(sItem.ActionId)) {
                                ExecuteSearchCommand(sItem.ActionId);
                            } else if (sItem.OpenFeedback) {
                                OpenDeviceSupportFeedback();
                            } else {
                                SelectPage(sItem.Page);
                                ShowNotice("已定位到设置：" + sItem.Title);
                            }
                        };
                        if (globalSearchFirstAction == null) globalSearchFirstAction = goSetting;
                        globalSearchResults.Controls.Add(CreateGlobalSearchRow(sItem.Title, sItem.Subtitle, isCmd ? "命令" : "设置", rowW, goSetting));
                    }
                }

                // 3. Offline hardware compatibility catalog search
                if (trimmed.Length > 0) {
                    var compatMatches = CompatibilityCatalog.Search(trimmed, 6);
                    if (compatMatches.Count > 0) {
                        AddGlobalSearchSectionHeading("离线硬件兼容库（断网可用）");
                        for (int i = 0; i < compatMatches.Count; i++) {
                            var m = compatMatches[i];
                            string subLine = m.Kind + " · " + m.TransportSummary + " · " + m.VerificationText +
                                (!String.IsNullOrEmpty(m.MatchSummary) ? " · " + TruncateWithEllipsis(m.MatchSummary, 42) : "");
                            Action showCompat = delegate {
                                CollapseGlobalSearch();
                                ShowNotice("已支持硬件：" + m.Name + "（" + m.VerificationText + "）");
                            };
                            if (globalSearchFirstAction == null) globalSearchFirstAction = showCompat;
                            globalSearchResults.Controls.Add(CreateGlobalSearchRow(m.Name, subLine, "兼容库", rowW, showCompat));
                        }
                    } else if (globalSearchResults.Controls.Count == 0) {
                        var noneLbl = new Label {
                            Name = "CompatibilityNoMatchLabel",
                            Text = "未找到「" + trimmed + "」相关的设置或已适配硬件 — 点击右上角「申请新设备适配」可一键附带脱敏 VID:PID 提交支持请求。",
                            Font = subFont,
                            ForeColor = secondary,
                            BackColor = palette.Card,
                            AutoSize = true,
                            MaximumSize = new Size(rowW - S(8), S(52)),
                            Margin = Sp(4, 8, 4, 6)
                        };
                        globalSearchResults.Controls.Add(noneLbl);
                    }
                } else {
                    int noBatCount = 0;
                    for (int i = 0; i < liveItems.Count; i++) {
                        if (liveItems[i].Capability == DeviceBatteryCapability.NoBatteryPlaceholder && !liveItems[i].IsAudioOnly) noBatCount++;
                    }
                    string tip = noBatCount > 0
                        ? ("提示：可输入品牌/型号/VID:PID（如 迈从、ATK、258A:002F）或设置关键词（如 开机自启、微动效、任务栏）。检测到 " + noBatCount + " 台未读到电量外设。")
                        : "提示：可输入品牌/型号/VID:PID（如 迈从、ATK、罗技、258A:002F）或设置关键词（如 开机自启、微动效、任务栏、提醒）。";
                    globalSearchResults.Controls.Add(new Label {
                        Text = tip,
                        Font = subFont,
                        ForeColor = secondary,
                        BackColor = palette.Card,
                        AutoSize = true,
                        MaximumSize = new Size(rowW - S(8), S(48)),
                        Margin = Sp(4, 6, 4, 4)
                    });
                }
            } finally {
                globalSearchResults.ResumeLayout(true);
            }
            cachedSearchContentH = globalSearchResults.PreferredSize.Height + S(52);
            LayoutGlobalSearch();
        }

        void ExecuteSearchCommand(string actionId) {
            if (String.IsNullOrEmpty(actionId) || closing || IsDisposed) return;
            if (actionId == "action:poster") {
                OpenDeskSetupPosterDialog(BuildVisiblePosterItems());
            } else if (actionId == "action:health") {
                OpenBatteryHealthReportDialog();
            } else if (actionId == "action:backup") {
                ExportConfigBackupFromHost();
            } else if (actionId == "action:match_images") {
                OpenCardImageBatchMatchFlow();
            } else if (actionId == "action:refresh") {
                owner.RefreshBattery(true);
                ShowNotice("正在刷新全部设备电量…");
            } else if (actionId == "action:scene_gaming" || actionId == "action:scene_meeting" || actionId == "action:scene_daily") {
                string ruleId = actionId.Substring("action:scene_".Length);
                string toggledName = ruleId;
                bool turningOff = false;
                if (UpdatePreference(delegate(AudioBindings p) {
                    p.SceneAutomation.EnsurePresets();
                    var rule = p.SceneAutomation.Presets.Find(delegate(ScenePresetRule r) {
                        return r != null && String.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase);
                    });
                    if (rule != null) toggledName = rule.Name;
                    turningOff = p.SceneAutomation.Enabled && String.Equals(p.SceneAutomation.ActiveManualSceneId, ruleId, StringComparison.OrdinalIgnoreCase);
                    if (turningOff) {
                        p.SceneAutomation.ActiveManualSceneId = null;
                    } else {
                        p.SceneAutomation.Enabled = true;
                        p.SceneAutomation.ActiveManualSceneId = ruleId;
                    }
                })) {
                    ShowNotice(turningOff ? ("已退出场景「" + toggledName + "」") : ("已开启场景「" + toggledName + "」"));
                }
            }
        }

        List<ControlCenterDeviceItem> BuildVisiblePosterItems() {
            var allItems = BuildDeviceItems();
            var list = new List<ControlCenterDeviceItem>();
            for (int i = 0; i < allItems.Count; i++) {
                var it = allItems[i];
                if (it != null && !it.Hidden && (it.IsShowcase || it.Capability == DeviceBatteryCapability.Supported)) {
                    list.Add(it);
                }
            }
            return list;
        }

        internal static string TruncateWithEllipsis(string text, int maxChars) {
            if (String.IsNullOrEmpty(text) || maxChars <= 0) return "";
            if (text.Length <= maxChars) return text;
            int cut = maxChars;
            if (cut > 0 && Char.IsHighSurrogate(text[cut - 1])) cut--;
            return cut > 0 ? text.Substring(0, cut) + "…" : "…";
        }

        void AddGlobalSearchSectionHeading(string text) {
            globalSearchResults.Controls.Add(new Label {
                Text = text,
                Font = subBoldFont,
                ForeColor = secondary,
                BackColor = palette.Card,
                AutoSize = true,
                Margin = Sp(4, 6, 4, 2)
            });
        }

        Control CreateGlobalSearchRow(string title, string subtitle, string tagText, int rowW, Action onClick) {
            bool rowHovered = false;
            var row = new BufferedPanel {
                Width = rowW,
                Height = S(44),
                BackColor = palette.Card,
                Margin = Sp(0, 1, 0, 1),
                Cursor = NativeCursors.Hand
            };
            row.MouseEnter += delegate { rowHovered = true; row.Invalidate(); };
            row.MouseLeave += delegate { rowHovered = false; row.Invalidate(); };
            row.MouseUp += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Left && onClick != null) onClick();
            };
            row.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.Card);
                float scale = Math.Max(1f, uiScale);
                var st = g.Save();
                g.ScaleTransform(scale, scale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    using (CompactRenderer.BeginControlTextSurface(g)) {
                    float lw = row.Width / scale, lh = row.Height / scale;
                    if (rowHovered) {
                        Color hoverFill = VisualDesign.HighContrast ? SystemColors.Highlight : ThemePalette.Blend(palette.Card, palette.Foreground, dark ? 18 : 10);
                        CompactRenderer.Fill(g, new RectangleF(1f, 1f, lw - 2f, lh - 2f), hoverFill, 7f);
                    }
                    Color fg = VisualDesign.HighContrast && rowHovered ? SystemColors.HighlightText : palette.Foreground;
                    Color subFg = VisualDesign.HighContrast && rowHovered ? SystemColors.HighlightText : secondary;
                    // Crisp vector right-arrow chevron instead of squished tiny text tag
                    float arrowCx = lw - 14f;
                    float arrowCy = lh / 2f;
                    Color arrowCol = VisualDesign.HighContrast && rowHovered
                        ? SystemColors.HighlightText
                        : (rowHovered ? palette.Selected : Color.FromArgb(dark ? 150 : 135, secondary));
                    using (var ap = new Pen(arrowCol, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) {
                        g.DrawLines(ap, new[] {
                            new PointF(arrowCx - 2.6f, arrowCy - 4.4f),
                            new PointF(arrowCx + 2.0f, arrowCy),
                            new PointF(arrowCx - 2.6f, arrowCy + 4.4f)
                        });
                    }
                    float textW = Math.Max(40f, lw - 34f);
                    CompactRenderer.DrawLabel(g, title, new RectangleF(8f, 4f, textW, 18f), 12.5f, true, fg, StringAlignment.Near);
                    CompactRenderer.DrawLabel(g, subtitle, new RectangleF(8f, 22f, textW, 16f), 11f, false, subFg, StringAlignment.Near);
                    }
                } finally { g.Restore(st); }
            };
            return row;
        }

        internal void SelectDeviceKey(string key) {
            if (!String.IsNullOrEmpty(key)) {
                if (key.StartsWith("unadapted:", StringComparison.Ordinal)) {
                    inspectedNoBatteryKey = key;
                    userSelectedNoBattery = true;
                    selectedDeviceKey = key;
                } else {
                    selectedDeviceKey = key;
                    userSelectedNoBattery = false;
                }
            }
        }

        void ClearMicaBackdrop() {
            if (micaBackdrop == null) return;
            micaBackdrop.Dispose();
            micaBackdrop = null;
        }

        // One opaque field per viewport. A rounded child copies just its portion before
        // painting glass, so neither its corners nor the gaps between cards form seams.
        internal void DrawMicaBackdrop(Graphics g, Control target) {
            if (closing || !ThemeSurfaceRenderer.Mica(palette) || pageHost == null) return;
            int x = 0, y = 0;
            // The search strip and dropdown are siblings of the scroll host. Sample the
            // same field in their own viewport coordinates, independent of page scroll.
            for (Control c = target; c != pageHost && c != pageViewport && c != globalSearchTopStrip; c = c.Parent) {
                if (c == null) return;
                x += c.Left;
                y += c.Top;
            }
            Size size = pageHost.ClientSize;
            if (size.Width < 1 || size.Height < 1) return;
            if (micaBackdrop == null || micaBackdrop.Size != size) {
                ClearMicaBackdrop();
                var field = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
                try {
                    using (var bg = Graphics.FromImage(field))
                        ThemeSurfaceRenderer.DrawCanvas(bg, new Rectangle(Point.Empty, size), palette);
                    micaBackdrop = field;
                } catch {
                    field.Dispose();
                    throw;
                }
            }
            g.DrawImageUnscaled(micaBackdrop, -x, -y);
        }

        void RevealBackdrop(Control node, bool onCard = false) {
            // The picker and onboarding banner have opaque layout panels over the
            // card. Other custom surfaces (including donation art) own their fill.
            if (node is ControlCenterCard) {
                if (currentPage != ControlCenterPage.Appearance && node.Name != "OnboardingBannerCard") return;
                onCard = true;
            } else {
                if (node is SurfacePanel || !(node is Panel || node is Label)) return;
                Color background = onCard ? palette.Card : palette.WindowBackground;
                if (node.BackColor.A != 0 && node.BackColor != background) return;
                if (onCard || ThemeSurfaceRenderer.Mica(palette)) node.BackColor = Color.Transparent;
            }
            foreach (Control child in node.Controls) RevealBackdrop(child, onCard);
        }

        void LoadTheme() {
            ClearMicaBackdrop();
            dark = Style.Dark;
            palette = ThemePalette.Current(dark);
            dialogTheme = new DialogTheme(dark);
            secondary = ControlCenterTokens.SecondaryText(palette, dark);
        }

        static void AssignFont(Control control, Font font) {
            if (control == null || control.IsDisposed || font == null) return;
            if (ReferenceEquals(control.Font, font)) return;
            if (control.Font != null && control.Font.Equals(font)) control.Font = null;
            control.Font = font;
        }

        Font[] RebuildFonts() {
            float scale = uiScale * (VisualDesign.LargeFont ? 1.12f : 1f);
            if (titleFont != null && Math.Abs(scale - currentFontScale) < 0.0001f) {
                return null;
            }
            var oldFonts = new[] { titleFont, headingFont, bodyFont, subFont, boldFont, subBoldFont };
            currentFontScale = scale;
            titleFont = new Font("Microsoft YaHei UI", (float)Math.Round(21f * scale), FontStyle.Bold, GraphicsUnit.Pixel);
            headingFont = new Font("Microsoft YaHei UI", (float)Math.Round(16f * scale), FontStyle.Bold, GraphicsUnit.Pixel);
            bodyFont = new Font("Microsoft YaHei UI", (float)Math.Round(13f * scale), FontStyle.Regular, GraphicsUnit.Pixel);
            // Three body tiers: heading 16 bold / body + label 13 (regular or bold) / caption 12 (regular or bold).
            boldFont = new Font("Microsoft YaHei UI", (float)Math.Round(13f * scale), FontStyle.Bold, GraphicsUnit.Pixel);
            subFont = new Font("Microsoft YaHei UI", (float)Math.Round(12f * scale), FontStyle.Regular, GraphicsUnit.Pixel);
            subBoldFont = new Font("Microsoft YaHei UI", (float)Math.Round(12f * scale), FontStyle.Bold, GraphicsUnit.Pixel);
            return oldFonts;
        }

        static void DisposeFonts(Font[] fonts) {
            if (fonts == null) return;
            for (int i = 0; i < fonts.Length; i++) {
                if (fonts[i] != null) fonts[i].Dispose();
            }
        }

        void SyncPageViewportLayout() {
            if (pageViewport == null || pageViewport.IsDisposed || pageHost == null || pageHost.IsDisposed) return;
            int vw = pageViewport.ClientSize.Width;
            int vh = pageViewport.ClientSize.Height;
            if (vw <= 0 || vh <= 0) return;
            if (pageHost.Controls.Count > 0) {
                var pageContent = pageHost.Controls[0];
                if (pageContent != null && !pageContent.IsDisposed) {
                    int maxInnerBottom = 0;
                    for (int i = 0; i < pageContent.Controls.Count; i++) {
                        var child = pageContent.Controls[i];
                        if (child == null || !child.Visible) continue;
                        int b = child.Bottom + child.Margin.Bottom;
                        if (b > maxInnerBottom) maxInnerBottom = b;
                    }
                    int innerH = Math.Max(pageContent.Height, maxInnerBottom + pageContent.Padding.Bottom);
                    if (pageContent.Height < innerH) pageContent.Height = innerH;
                    int requiredScrollH = pageHost.Padding.Top + pageContent.Height + Math.Max(pageHost.Padding.Bottom, S(24));
                    var desiredMin = requiredScrollH > vh ? new Size(0, requiredScrollH) : Size.Empty;
                    if (pageHost.AutoScrollMinSize != desiredMin) pageHost.AutoScrollMinSize = desiredMin;
                }
            }
            if (VisualDesign.HighContrast) {
                var hcRect = new Rectangle(0, 0, vw, vh);
                if (pageHost.Bounds != hcRect) pageHost.Bounds = hcRect;
                if (overlayScrollBar != null && !overlayScrollBar.IsDisposed && overlayScrollBar.Visible) overlayScrollBar.Visible = false;
                if (pageTransitionOverlay != null && !pageTransitionOverlay.IsDisposed && pageTransitionOverlay.Bounds != hcRect) pageTransitionOverlay.Bounds = hcRect;
                return;
            }
            int contentH = Math.Max(pageHost.DisplayRectangle.Height, pageHost.AutoScrollMinSize.Height);
            bool needV = pageHost.VerticalScroll.Visible || contentH > vh + 1;
            int clipW = needV ? Math.Max(SystemInformation.VerticalScrollBarWidth, (int)Math.Ceiling(17.0 * uiScale)) : 0;
            var hostRect = new Rectangle(0, 0, vw + clipW, vh);
            if (pageHost.Bounds != hostRect) pageHost.Bounds = hostRect;
            if (overlayScrollBar != null && !overlayScrollBar.IsDisposed) {
                int barW = S(11);
                var barRect = new Rectangle(Math.Max(0, vw - barW - S(2)), 0, barW, vh);
                if (overlayScrollBar.Bounds != barRect) overlayScrollBar.Bounds = barRect;
                overlayScrollBar.SyncVisibility();
                if (overlayScrollBar.Visible && (pageTransitionOverlay == null || !pageTransitionOverlay.Visible) && pageViewport.Controls.GetChildIndex(overlayScrollBar) != 0) overlayScrollBar.BringToFront();
            }
            if (pageTransitionOverlay != null && !pageTransitionOverlay.IsDisposed) {
                var ovRect = new Rectangle(0, 0, vw, vh);
                if (pageTransitionOverlay.Bounds != ovRect) pageTransitionOverlay.Bounds = ovRect;
            }
            if (globalSearchDropdown != null && !globalSearchDropdown.IsDisposed && globalSearchDropdown.Visible) {
                globalSearchDropdown.BringToFront();
            }
        }

        void ApplyChromeColors() {
            BackColor = palette.WindowBackground;
            ForeColor = palette.Foreground;
            if (pageViewport != null && !pageViewport.IsDisposed) {
                pageViewport.BackColor = palette.WindowBackground;
                pageViewport.ForeColor = palette.Foreground;
            }
            pageHost.BackColor = palette.WindowBackground;
            pageHost.ForeColor = palette.Foreground;
            var scrollHost = pageHost as FluentScrollInnerPanel;
            if (scrollHost != null) scrollHost.DpiScale = uiScale;
            if (overlayScrollBar != null && !overlayScrollBar.IsDisposed) {
                overlayScrollBar.ApplyTheme(palette, dark, uiScale);
            }
            noticeBar.ApplyTheme(palette, dark, uiScale);
            AssignFont(noticeLabel, subFont);
            AssignFont(pickerMenu, subFont);
            rail.ApplyTheme(palette, dark);
            SyncSupporterRail();
            ApplyGlobalSearchTheme();
            LayoutToast();
            SyncPageViewportLayout();
            if (IsHandleCreated) ThemedTitleBar.Apply(Handle, dialogTheme, palette.WindowBackground);
        }

        void LayoutToast() {
            if (noticeBar == null || noticeBar.IsDisposed || rail == null) return;
            int contentLeft = rail.Right;
            int contentW = Math.Max(S(260), ClientSize.Width - contentLeft);
            int maxW = Math.Min(S(540), contentW - S(48));
            int toastW = Math.Max(S(240), maxW);
            int toastH = S(40);
            int x = contentLeft + Math.Max(S(16), (contentW - toastW) / 2);
            int y = Math.Max(S(60), ClientSize.Height - toastH - S(18));
            noticeBar.SetBounds(x, y, toastW, toastH);
        }

        internal const int MinLogicalWidth = 560;
        internal const int MinLogicalHeight = 500;
        internal const int CompactBreakpointLogicalWidth = 780;
        internal const int WideBreakpointLogicalWidth = 960;

        internal static string ResolveLayoutBreakpoint(int logicalWidth) {
            if (logicalWidth < CompactBreakpointLogicalWidth) return "compact";
            if (logicalWidth < WideBreakpointLogicalWidth) return "standard";
            return "wide";
        }

        internal static int ResolveSidebarLogicalWidth(int logicalWidth) {
            return logicalWidth < CompactBreakpointLogicalWidth
                ? ControlCenterRail.CollapsedSidebarWidth
                : ControlCenterTokens.SidebarWidth;
        }

        internal static int ResolvePageHorizontalPadding(int logicalWidth) {
            if (logicalWidth < CompactBreakpointLogicalWidth) return 16;
            if (logicalWidth < WideBreakpointLogicalWidth) return 22;
            return 28;
        }

        void SyncResponsiveLayout() {
            if (IsDisposed || Disposing || rail == null || rail.IsDisposed) return;
            float scale = NormalizeDpiScale(uiScale);
            int refPx = ClientSize.Width > 0 ? ClientSize.Width : Width;
            int logicalW = Math.Max(MinLogicalWidth, (int)Math.Round(refPx / scale));
            bool nextCompact = logicalW < CompactBreakpointLogicalWidth;
            if (rail.CompactMode != nextCompact) {
                rail.CompactMode = nextCompact;
            }
            if (pageHost != null && !pageHost.IsDisposed) {
                int padX = ResolvePageHorizontalPadding(logicalW);
                Padding nextPad = Sp(padX, 14, padX, 24);
                if (pageHost.Padding != nextPad) {
                    pageHost.Padding = nextPad;
                }
            }
        }

        internal static Size ResolveMinimumSize(Rectangle workArea) {
            return ResolveMinimumSize(workArea, 1f);
        }

        internal static Size ResolveMinimumSize(Rectangle workArea, float dpiScale) {
            float s = NormalizeDpiScale(dpiScale);
            int maxW = Math.Min(Math.Max(ControlCenterTokens.Px(480, s), workArea.Width - ControlCenterTokens.Px(24, s)), Math.Max(320, workArea.Width - 24));
            int maxH = Math.Min(Math.Max(ControlCenterTokens.Px(360, s), workArea.Height - ControlCenterTokens.Px(24, s)), Math.Max(240, workArea.Height - 24));
            return new Size(Math.Min(ControlCenterTokens.Px(MinLogicalWidth, s), maxW), Math.Min(ControlCenterTokens.Px(MinLogicalHeight, s), maxH));
        }

        internal static Rectangle ResolveDpiChangedSuggestedBounds(Rectangle suggested, Rectangle targetWorkArea, float dpiScale, out Size minSize) {
            minSize = ResolveMinimumSize(targetWorkArea, dpiScale);
            return ClampToWorkArea(suggested, targetWorkArea, minSize);
        }

        internal static Rectangle ClampToWorkArea(Rectangle requested, Rectangle workArea, Size minSize) {
            int w = Math.Max(Math.Min(minSize.Width, workArea.Width), Math.Min(requested.Width, workArea.Width));
            int h = Math.Max(Math.Min(minSize.Height, workArea.Height), Math.Min(requested.Height, workArea.Height));
            int x = Math.Max(workArea.Left, Math.Min(requested.X, workArea.Right - w));
            int y = Math.Max(workArea.Top, Math.Min(requested.Y, workArea.Bottom - h));
            return new Rectangle(x, y, w, h);
        }

        void ApplyInitialBounds() {
            loadingBounds = true;
            try {
                var saved = DeviceSettings.Current.ControlCenterBounds;
                var initialScreen = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen;
                Rectangle area = initialScreen != null ? initialScreen.WorkingArea : new Rectangle(0, 0, 1280, 720);
                Rectangle target;
                if (saved != null && saved.HasPosition && saved.Width >= MinLogicalWidth && saved.Height >= 420) {
                    var savedRect = new Rectangle(saved.X, saved.Y, saved.Width, saved.Height);
                    var savedScreen = Screen.FromRectangle(savedRect) ?? initialScreen;
                    if (savedScreen != null) area = savedScreen.WorkingArea;
                    MinimumSize = ResolveMinimumSize(area, uiScale);
                    target = ClampToWorkArea(savedRect, area, MinimumSize);
                } else {
                    MinimumSize = ResolveMinimumSize(area, uiScale);
                    int w = Math.Min(S(1040), area.Width - Math.Min(S(40), Math.Max(0, area.Width / 10)));
                    int h = Math.Min(S(680), area.Height - Math.Min(S(40), Math.Max(0, area.Height / 10)));
                    target = ClampToWorkArea(new Rectangle(area.Left + (area.Width - w) / 2, area.Top + (area.Height - h) / 2, w, h), area, MinimumSize);
                }
                Bounds = target;
            } finally {
                loadingBounds = false;
            }
        }

        void PersistBounds() {
            if (loadingBounds || WindowState != FormWindowState.Normal || Width < S(MinLogicalWidth) || Height < S(420)) return;
            bool defaults;
            var pref = DeviceSettings.ReadSnapshot(out defaults);
            if (defaults) return;
            var next = new WindowBoundsState { X = Left, Y = Top, Width = Width, Height = Height, HasPosition = true };
            if (pref.ControlCenterBounds != null && pref.ControlCenterBounds.HasPosition &&
                pref.ControlCenterBounds.X == next.X && pref.ControlCenterBounds.Y == next.Y &&
                pref.ControlCenterBounds.Width == next.Width && pref.ControlCenterBounds.Height == next.Height) return;
            pref.ControlCenterBounds = next;
            owner.SavePreferencesIfLoaded(pref);
        }

        // A DPI change that lands while the page is rebuilding must not dispose live fonts,
        // but it must not be lost either: keep the latest request and apply it afterwards.
        float? pendingDpiScale;
        bool pendingDpiRescaleBounds;

        void FlushPendingDpiScale() {
            if (rebuilding || !pendingDpiScale.HasValue) return;
            float scale = pendingDpiScale.Value;
            bool rescale = pendingDpiRescaleBounds;
            pendingDpiScale = null;
            ApplyDpiScale(scale, rescale);
        }

        internal void ApplyDpiScale(float nextScale, bool rescaleBounds) {
            if (IsDisposed || Disposing || closing) return;
            nextScale = NormalizeDpiScale(nextScale);
            if (rebuilding) {
                pendingDpiScale = nextScale;
                pendingDpiRescaleBounds = rescaleBounds;
                return;
            }
            pendingDpiScale = null;
            if (Math.Abs(nextScale - uiScale) < 0.01f) return;
            StopHotkeyCapture(false);
            float ratio = nextScale / uiScale;
            uiScale = nextScale;
            Font[] oldFonts = RebuildFonts();
            try {
                if (rail != null && !rail.IsDisposed) rail.ApplyDpi(uiScale);
                if (noticeBar != null && !noticeBar.IsDisposed) {
                    noticeBar.ApplyTheme(palette, dark, uiScale);
                    LayoutToast();
                }
                SyncResponsiveLayout();
                if (IsHandleCreated) {
                    var curScreen = Screen.FromHandle(Handle) ?? Screen.PrimaryScreen;
                    if (curScreen != null) {
                        var area = curScreen.WorkingArea;
                        MinimumSize = ResolveMinimumSize(area, uiScale);
                        if (rescaleBounds && WindowState == FormWindowState.Normal) {
                            var scaled = new Rectangle(Left, Top, (int)Math.Round(Width * ratio), (int)Math.Round(Height * ratio));
                            Bounds = ClampToWorkArea(scaled, area, MinimumSize);
                        }
                    } else {
                        MinimumSize = Sz(MinLogicalWidth, MinLogicalHeight);
                    }
                } else {
                    MinimumSize = Sz(MinLogicalWidth, MinLogicalHeight);
                }
                SyncResponsiveLayout();
                ApplyChromeColors();
                lastDataSignature = null;
                RebuildCurrentPage();
                LayoutGlobalSearch();
            } finally {
                DisposeFonts(oldFonts);
            }
        }

        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);
            ThemedTitleBar.Apply(Handle, dialogTheme, palette.WindowBackground);
            float actual = NormalizeDpiScale(DialogDpi.Scale(this));
            if (Math.Abs(actual - uiScale) >= 0.01f) {
                ApplyDpiScale(actual, true);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct NativeSuggestedRect { internal int Left, Top, Right, Bottom; }

        protected override void WndProc(ref Message m) {
            base.WndProc(ref m);
            if (m.Msg == 0x02E0 && IsHandleCreated && !IsDisposed && !Disposing && !closing) {
                int msgDpi = (int)(m.WParam.ToInt64() & 0xFFFF);
                float nextScale = (DialogDpi.DeviceDpiReader == DialogDpi.DefaultDeviceDpi && msgDpi >= 96)
                    ? NormalizeDpiScale(msgDpi / 96f)
                    : NormalizeDpiScale(DialogDpi.Scale(this));
                bool hasSuggested = m.LParam != IntPtr.Zero && WindowState == FormWindowState.Normal;
                ApplyDpiScale(nextScale, !hasSuggested);
                bool appliedSuggested = false;
                if (hasSuggested) {
                    var sr = (NativeSuggestedRect)Marshal.PtrToStructure(m.LParam, typeof(NativeSuggestedRect));
                    int sw = sr.Right - sr.Left, sh = sr.Bottom - sr.Top;
                    if (sw > 0 && sh > 0) {
                        var req = new Rectangle(sr.Left, sr.Top, sw, sh);
                        var targetScreen = Screen.FromRectangle(req) ?? Screen.FromHandle(Handle) ?? Screen.PrimaryScreen;
                        if (targetScreen != null) {
                            Size nextMin;
                            Rectangle nextBounds = ResolveDpiChangedSuggestedBounds(req, targetScreen.WorkingArea, nextScale, out nextMin);
                            MinimumSize = nextMin;
                            Bounds = nextBounds;
                            appliedSuggested = true;
                        }
                    }
                }
                if (!appliedSuggested) {
                    var curScreen = Screen.FromHandle(Handle) ?? Screen.PrimaryScreen;
                    if (curScreen != null) {
                        var area = curScreen.WorkingArea;
                        MinimumSize = ResolveMinimumSize(area, nextScale);
                        if (WindowState == FormWindowState.Normal && (Width > area.Width || Height > area.Height || Width < MinimumSize.Width || Height < MinimumSize.Height)) {
                            Bounds = ClampToWorkArea(Bounds, area, MinimumSize);
                        }
                    }
                }
            }
            if (m.Msg == 0x001F && inSizeMove) { // WM_CANCELMODE
                inSizeMove = false;
                if (deferredDataRefresh && !ShouldDeferDataRefresh()) {
                    deferredRefreshTimer.Stop();
                    RefreshData();
                }
            }
            if (m.Msg == 0x0231) {
                inSizeMove = true;
            }
            if (m.Msg == 0x0232) {
                inSizeMove = false;
                if (IsHandleCreated && !IsDisposed && !Disposing && !closing) {
                    float actual = NormalizeDpiScale(DialogDpi.Scale(this));
                    if (Math.Abs(actual - uiScale) >= 0.01f) ApplyDpiScale(actual, true);
                    var curScreen = Screen.FromHandle(Handle) ?? Screen.PrimaryScreen;
                    if (curScreen != null) {
                        var area = curScreen.WorkingArea;
                        MinimumSize = ResolveMinimumSize(area, uiScale);
                        if (WindowState == FormWindowState.Normal && (Width > area.Width || Height > area.Height)) {
                            Bounds = ClampToWorkArea(Bounds, area, MinimumSize);
                        }
                    }
                }
                PersistBounds();
                if (deferredDataRefresh && !ShouldDeferDataRefresh()) {
                    deferredRefreshTimer.Stop();
                    RefreshData();
                }
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e) {
            StopHotkeyCapture(false);
            EndPageSlideAnimation();
            PersistBounds();
            closing = true;
            CancelCardImageScan();
            inSizeMove = false;
            noticeTimer.Stop();
            skinStateTimer.Stop();
            deferredRefreshTimer.Stop();
            base.OnFormClosing(e);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
            if (capturingHotkeySlot != null) {
                return HandleHotkeyCaptureKey(keyData, NativeDisplay.IsWinKeyPressed());
            }
            if (keyData == (Keys.Control | Keys.K)) {
                if (globalSearchExpanded) CollapseGlobalSearch();
                else ExpandGlobalSearch(true);
                return true;
            }
            if (keyData == Keys.Escape && cardDragActive && cancelActiveCardDrag != null) {
                cancelActiveCardDrag();
                return true;
            }
            if (keyData == Keys.Escape && globalSearchExpanded) {
                CollapseGlobalSearch();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (capturingHotkeySlot != null) {
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Escape) {
                if (globalSearchExpanded) {
                    e.Handled = true;
                    CollapseGlobalSearch();
                    return;
                }
                e.Handled = true;
                Close();
                return;
            }
            base.OnKeyDown(e);
        }

        Bitmap CapturePageSnapshot(Control source) {
            if (source == null || source.IsDisposed || pageViewport == null || pageViewport.IsDisposed) return null;
            int w = pageViewport.ClientSize.Width;
            int h = pageViewport.ClientSize.Height;
            if (w <= 2 || h <= 2) return null;
            var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            try {
                using (var g = Graphics.FromImage(bmp)) {
                    g.Clear(palette.WindowBackground);
                }
                int srcW = Math.Max(w, source.Width);
                int srcH = Math.Max(h, source.Height);
                if (ReferenceEquals(source, pageTransitionOverlay)) {
                    source.DrawToBitmap(bmp, new Rectangle(0, 0, w, h));
                } else {
                    using (var full = new Bitmap(srcW, srcH, System.Drawing.Imaging.PixelFormat.Format32bppPArgb)) {
                        source.DrawToBitmap(full, new Rectangle(0, 0, srcW, srcH));
                        using (var g = Graphics.FromImage(bmp)) {
                            g.DrawImage(full, new Rectangle(0, 0, w, h), new Rectangle(0, 0, w, h), GraphicsUnit.Pixel);
                        }
                    }
                }
                return bmp;
            } catch (Exception ex) {
                bmp.Dispose();
                SafeDiagnostic.Transition("control_center", "page_snap_err:" + ex.GetType().Name);
                return null;
            }
        }

        internal const float PageFloatSlideLogicalPx = 6f;

        // Opens Diagnostics with the support card (tiers and prices) at the top of the viewport.
        // upgradeMode highlights the card for existing supporters; openUpgradeDialog also opens the upgrade form.
        internal void OpenSupportSection(bool upgradeMode = false, bool openUpgradeDialog = false) {
            if (IsDisposed || Disposing || closing) return;
            pendingSupportScroll = true;
            pendingSupportHighlight = upgradeMode;
            pendingSupportDialog = openUpgradeDialog;
            SelectPage(ControlCenterPage.Diagnostics);
        }

        // Called at the end of a page rebuild that starts from the top.
        void ApplyPendingSupportScroll() {
            if (!pendingSupportScroll) return;
            bool highlight = pendingSupportHighlight, openDialog = pendingSupportDialog;
            pendingSupportScroll = pendingSupportHighlight = pendingSupportDialog = false;
            if (currentPage != ControlCenterPage.Diagnostics) return;
            ScrollSupportCardToTop();
            if (highlight && SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current) != null) {
                var card = FindSupportCard() as ControlCenterCard;
                if (card != null) { card.AccentBorderColor = palette.Accent; card.Invalidate(); }
            }
            if (!IsHandleCreated) return;
            int epoch = pendingPageSwitchEpoch;
            BeginInvoke((MethodInvoker)delegate {
                if (IsDisposed || Disposing || closing || epoch != pendingPageSwitchEpoch || currentPage != ControlCenterPage.Diagnostics) return;
                // Wrapped labels can change the page height once more after the first layout pass.
                ScrollSupportCardToTop();
                if (openDialog) OpenSupporterClaimDialog(true);
            });
        }

        Control FindSupportCard() {
            var found = pageHost.Controls.Find("SupportDonationCard", true);
            return found.Length > 0 ? found[0] : null;
        }

        void ScrollSupportCardToTop() {
            var card = FindSupportCard();
            if (card == null) return;
            SyncPageViewportLayout();
            int top = -pageHost.AutoScrollPosition.Y;
            for (Control c = card; c != null && c != pageHost; c = c.Parent) top += c.Top;
            int max = Math.Max(0, pageHost.AutoScrollMinSize.Height - pageHost.ClientSize.Height);
            pageHost.AutoScrollPosition = new Point(0, Math.Max(0, Math.Min(top - S(4), max)));
            if (overlayScrollBar != null && !overlayScrollBar.IsDisposed) overlayScrollBar.SyncVisibility();
        }

        internal void SelectPage(ControlCenterPage page) {
            bool changed = currentPage != page;
            pendingPageSwitchEpoch++;
            int switchEpoch = pendingPageSwitchEpoch;
            CloseInlineDpiPopup();
            StopHotkeyCapture(false);
            Bitmap oldSnap = null;
            bool playFloatSettle = changed && IsHandleCreated && Visible && Opacity > 0.01
                && SharedMotionDriver.MotionEnabled && !PopupPages.Reduced && !VisualDesign.HighContrast
                && pageViewport != null && !pageViewport.IsDisposed
                && pageTransitionOverlay != null && !pageTransitionOverlay.IsDisposed;
            if (playFloatSettle) {
                Control snapSource = pageTransitionOverlay.Visible ? (Control)pageTransitionOverlay : (Control)pageHost;
                oldSnap = CapturePageSnapshot(snapSource);
                if (oldSnap == null) playFloatSettle = false;
            }
            EndPageSlideAnimation();
            if (globalSearchExpanded) CollapseGlobalSearch();
            currentPage = page;
            rail.SelectedPage = page;

            bool asyncDefer = changed && IsHandleCreated && Visible && Opacity > 0.01 && SharedMotionDriver.MotionEnabled
                && pageViewport != null && !pageViewport.IsDisposed;
            if (!asyncDefer) {
                if (oldSnap != null) oldSnap.Dispose();
                RebuildCurrentPage(true);
                return;
            }
            if (playFloatSettle && oldSnap != null) {
                pageTransitionOverlay.Bounds = pageViewport.ClientRectangle;
                pageTransitionOverlay.BeginOldFrame(oldSnap, palette.WindowBackground);
                pageTransitionOverlay.Visible = true;
                pageTransitionOverlay.BringToFront();
            }
            // Flush the sidebar spring immediately so click feedback starts at 0ms,
            // then build the target page on the next message-loop frame under WM_SETREDRAW.
            if (!rail.IsDisposed) rail.Update();
            try {
                BeginInvoke((MethodInvoker)delegate {
                    if (IsDisposed || Disposing || closing || switchEpoch != pendingPageSwitchEpoch) return;
                    RebuildCurrentPageCore(true, false);
                    if (playFloatSettle) StartPageFloatSettle();
                });
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "page_defer_err:" + ex.GetType().Name);
                EndPageSlideAnimation();
                RebuildCurrentPage(true);
            }
        }

        void StartPageFloatSettle() {
            if (IsDisposed || Disposing || closing || !Visible || !SharedMotionDriver.MotionEnabled || PopupPages.Reduced
                || pageTransitionOverlay == null || pageTransitionOverlay.IsDisposed || pageHost == null || pageHost.IsDisposed) {
                EndPageSlideAnimation();
                return;
            }
            var newSnap = CapturePageSnapshot(pageHost);
            if (newSnap == null) {
                EndPageSlideAnimation();
                return;
            }
            float slidePx = PageFloatSlideLogicalPx * ControlCenterTokens.ScaleFor(this, uiScale);
            pageTransitionOverlay.Bounds = pageViewport.ClientRectangle;
            pageTransitionOverlay.SetNewFrame(newSnap, slidePx);
            pageTransitionOverlay.Visible = true;
            pageTransitionOverlay.BringToFront();
            pageSlideT.Snap(0f);
            pageSlideT.SetTarget(1f, true);
            pageSlideContent = pageHost.Controls.Count > 0 ? pageHost.Controls[0] : null;
            if (pageMotionHandle != null) {
                SharedMotionDriver.Unsubscribe(pageMotionHandle);
                pageMotionHandle = null;
            }
            pageMotionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing || closing || !Visible || pageTransitionOverlay == null || pageTransitionOverlay.IsDisposed || !pageTransitionOverlay.Visible) {
                    pageMotionHandle = null;
                    EndPageSlideAnimation();
                    return false;
                }
                bool active = pageSlideT.Step(dt);
                pageTransitionOverlay.SetProgress(pageSlideT.Value);
                if (!active || pageSlideT.Settled) {
                    pageMotionHandle = null;
                    EndPageSlideAnimation();
                    return false;
                }
                return true;
            });
        }

        void EndPageSlideAnimation() {
            if (pageMotionHandle != null) {
                SharedMotionDriver.Unsubscribe(pageMotionHandle);
                pageMotionHandle = null;
            }
            pageSlideContent = null;
            if (pageTransitionOverlay != null && !pageTransitionOverlay.IsDisposed) {
                pageTransitionOverlay.Visible = false;
                pageTransitionOverlay.ClearFrames();
            }
            if (overlayScrollBar != null && !overlayScrollBar.IsDisposed && overlayScrollBar.Visible) {
                overlayScrollBar.BringToFront();
            }
        }

        bool IsPointerButtonHeld() {
            if (PointerPressedReader != null) return PointerPressedReader();
            return Visible && Opacity > 0.01 && IsHandleCreated && ContainsFocus && ((Control.MouseButtons & MouseButtons.Left) != 0) && (Capture || Bounds.Contains(Cursor.Position));
        }

        bool ShouldDeferDataRefresh() {
            bool scrollDragging = overlayScrollBar != null && !overlayScrollBar.IsDisposed && overlayScrollBar.IsDragging;
            bool wheelScrolling = pageHost is FluentScrollInnerPanel && ((FluentScrollInnerPanel)pageHost).IsWheelScrolling;
            return cardDragActive || inSizeMove || scrollDragging || wheelScrolling || ActiveControl is TextBox || capturingHotkeySlot != null || IsPointerButtonHeld();
        }

        void EnsureDeferredRefreshPoll() {
            if (IsDisposed || Disposing || closing) return;
            // Only poll for pointer/size-move release; TextBox and hotkey capture flush on their own exit events.
            bool scrollDragging = overlayScrollBar != null && !overlayScrollBar.IsDisposed && overlayScrollBar.IsDragging;
            bool wheelScrolling = pageHost is FluentScrollInnerPanel && ((FluentScrollInnerPanel)pageHost).IsWheelScrolling;
            bool needsReleasePoll = (IsPointerButtonHeld() || inSizeMove || scrollDragging || wheelScrolling) && !(ActiveControl is TextBox) && capturingHotkeySlot == null;
            if (needsReleasePoll && !deferredRefreshTimer.Enabled) deferredRefreshTimer.Start();
        }

        internal bool HasDeferredDataRefresh { get { return deferredDataRefresh; } }

        internal void RefreshData() {
            if (IsDisposed || Disposing || closing) return;
            if (InvokeRequired) {
                if (!IsHandleCreated) return;
                try { BeginInvoke((MethodInvoker)RefreshData); }
                catch (InvalidOperationException ex) { SafeDiagnostic.Transition("control_center", "invoke_data_err:" + ex.GetType().Name); }
                return;
            }
            if (rebuilding) return;
            if (cardHideAnimating) {
                deferredDataRefresh = true;
                return;
            }
            if (ShouldDeferDataRefresh()) {
                deferredDataRefresh = true;
                EnsureDeferredRefreshPoll();
                return;
            }
            string sig = ComputeDataSignature();
            if (sig == lastDataSignature) {
                deferredDataRefresh = false;
                // Volatile readings (battery percent, wireless freshness, DPI stages) are excluded
                // from the Appearance signature so polls no longer rebuild its swatch grid. Repaint
                // only the live preview control so it still shows the newest readings.
                if (currentPage == ControlCenterPage.Appearance) {
                    var livePreview = appearanceLivePreview;
                    if (livePreview != null && !livePreview.IsDisposed && !livePreview.Disposing) livePreview.Invalidate();
                }
                return;
            }
            RebuildCurrentPage();
        }

        internal void RefreshTheme() {
            if (IsDisposed || Disposing || closing) return;
            if (InvokeRequired) {
                if (!IsHandleCreated) return;
                try { BeginInvoke((MethodInvoker)RefreshTheme); }
                catch (InvalidOperationException ex) { SafeDiagnostic.Transition("control_center", "invoke_theme_err:" + ex.GetType().Name); }
                return;
            }
            if (rebuilding) return;
            StopHotkeyCapture(false);
            LoadTheme();
            Font[] oldFonts = RebuildFonts();
            try {
                ApplyChromeColors();
                lastDataSignature = null;
                RebuildCurrentPage();
                LayoutGlobalSearch();
            } finally {
                DisposeFonts(oldFonts);
            }
        }

        string ComputeDataSignature() {
            var pref = DeviceSettings.Current;
            if (pref == null) return "";
            var sb = new System.Text.StringBuilder();
            sb.Append(currentPage).Append('|').Append(selectedDeviceKey ?? "").Append('|').Append(inspectedNoBatteryKey ?? "").Append('|').Append(selectedPlacementCard).Append('|');
            sb.Append(pref.Theme).Append('|').Append(pref.ThemeStyle).Append('|').Append(pref.PanelLayout).Append('|').Append(pref.FontSize).Append('|');
            sb.Append(pref.ReducedMotion).Append('|').Append(pref.HideTrayIcon).Append('|').Append(pref.TrayIconStyle).Append('|').Append(pref.TraySource).Append('|').Append(pref.TrayDeviceId ?? "").Append('|');
            if (pref.TrayGroups != null) {
                foreach (var tg in pref.TrayGroups) {
                    if (tg == null) continue;
                    sb.Append("grp:").Append(tg.Id ?? "").Append(':').Append(tg.Name ?? "").Append(':').Append(tg.IconStyle ?? "").Append(':').Append(tg.Source ?? "").Append(':').Append(tg.DeviceId ?? "");
                    if (tg.Members != null) {
                        foreach (string mid in tg.Members) sb.Append(',').Append(mid);
                    }
                    sb.Append(';');
                }
            }
            sb.Append(pref.LowBatteryNotifications).Append('|').Append(pref.WarningThreshold).Append('|')
              .Append(pref.CriticalBatteryNotifications).Append('|').Append(pref.CriticalThreshold).Append('|')
              .Append(pref.ChargingNotifications).Append('|').Append(pref.FullChargeNotifications).Append('|')
              .Append(pref.DeviceSortMode ?? "manual").Append('|').Append(pref.DevicesOverviewLayout ?? "grid").Append('|');
            if (pref.DeviceThresholds != null && pref.DeviceThresholds.Count > 0) {
                var thKeys = new List<string>(pref.DeviceThresholds.Keys);
                thKeys.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (string tk in thKeys) sb.Append("th:").Append(tk).Append('=').Append(pref.DeviceThresholds[tk]).Append(';');
            }
            if (pref.MutedNotificationDeviceIds != null && pref.MutedNotificationDeviceIds.Count > 0) {
                var muteKeys = new List<string>(pref.MutedNotificationDeviceIds);
                muteKeys.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (string mk in muteKeys) sb.Append("pm:").Append(mk).Append(';');
            }
            sb.Append('|').Append(owner.MuteStateSignature()).Append('|').Append(owner.BatteryHistoryVersion).Append('|').Append(pref.BackgroundSeconds).Append('|').Append(pref.BatteryEstimateMode ?? "").Append('|');
            sb.Append(pref.RememberReadings).Append('|').Append(pref.AutoDetectMoreDevices).Append('|').Append(pref.DpiControlEnabled).Append('|').Append(pref.AutoCheckUpdates).Append('|');
            sb.Append(pref.ShowUpdateBadge).Append('|').Append(pref.IncludeBetaUpdates).Append('|').Append(pref.CheckFeedbackReplies).Append('|');
            sb.Append(pref.SkinPluginAutoStart).Append('|').Append(StartupDiagnostics.StateVersion).Append('|');
            sb.Append(pref.SupporterToken ?? "").Append('|').Append(pref.SupporterActivationLease ?? "").Append('|').Append(pref.SupporterBadgeStyle ?? "").Append('|').Append(pref.SupporterBadgeTheme ?? "").Append('|').Append(pref.HideSupporterBadge).Append('|').Append(pref.PopupSupporterMode ?? "card").Append('|');
            sb.Append(owner.UpdateStatus ?? "").Append('|').Append(owner.UpdateAvailable).Append('|').Append(owner.ShouldOfferUpdateCloudMirrors).Append('|').Append(updateBannerDismissed).Append('|').Append(owner.UpdateFailure ?? "").Append('|').Append(owner.IsAdaptationExportBusy).Append('|');
            sb.Append(pref.SpeakerEndpointId ?? "").Append('|').Append(pref.HeadsetEndpointId ?? "").Append('|').Append(pref.MicrophoneEndpointId ?? "").Append('|').Append(pref.AutoSwitchHeadsetAudio ?? "").Append('|');
            if (pref.AudioHotkeys != null) {
                sb.Append("hk:").Append(pref.AudioHotkeys.ToggleOutput ?? "").Append('|')
                  .Append(pref.AudioHotkeys.SwitchSpeaker ?? "").Append('|')
                  .Append(pref.AudioHotkeys.SwitchHeadset ?? "").Append('|')
                  .Append(pref.AudioHotkeys.ToggleMicMute ?? "").Append('|')
                  .Append(owner.AudioHotkeyError("toggle") ?? "").Append('|')
                  .Append(owner.AudioHotkeyError("speaker") ?? "").Append('|')
                  .Append(owner.AudioHotkeyError("headset") ?? "").Append('|')
                  .Append(owner.AudioHotkeyError("mic_mute") ?? "").Append('|')
                  .Append(owner.AudioHotkeyReadinessWarning("toggle") ?? "").Append('|');
            }
            if (owner.Audio != null) {
                sb.Append("aout:").Append(owner.Audio.ActiveOutput ?? "").Append('|').Append(owner.Audio.ConsoleOutputId ?? "").Append('|')
                  .Append(owner.Audio.MultimediaOutputId ?? "").Append('|')
                  .Append(owner.Audio.ConsoleInputId ?? "").Append('|').Append(owner.Audio.MultimediaInputId ?? "").Append('|')
                  .Append(owner.Audio.MicrophoneMuted.HasValue ? owner.Audio.MicrophoneMuted.Value.ToString() : "?").Append('|')
                  .Append(owner.Audio.SpeakerAvailable).Append('|').Append(owner.Audio.HeadsetAvailable).Append('|')
                  .Append(owner.Audio.SpeakerId ?? "").Append('|').Append(owner.Audio.SpeakerName ?? "").Append('|')
                  .Append(owner.Audio.HeadsetId ?? "").Append('|').Append(owner.Audio.HeadsetName ?? "").Append('|');
            }
            if (owner.Audio != null && owner.Audio.Devices != null) {
                sb.Append("aud:").Append(owner.Audio.Devices.Length).Append(':');
                foreach (var ad in owner.Audio.Devices) {
                    if (ad == null) continue;
                    sb.Append(ad.Id ?? "").Append(':').Append(ad.Name ?? "").Append(':').Append(ad.Flow).Append(':').Append(ad.FormFactor).Append(':').Append(ad.Muted.HasValue ? ad.Muted.Value.ToString() : "?").Append(';');
                }
            }
            if (pref.ShowcaseDevices != null && pref.ShowcaseDevices.Count > 0) {
                sb.Append("sc:").Append(pref.ShowcaseDevices.Count).Append(':');
                foreach (var sd in pref.ShowcaseDevices) {
                    if (sd == null) continue;
                    sb.Append(sd.Id ?? "").Append(':').Append(sd.Name ?? "").Append(':').Append(sd.Kind ?? "").Append(':').Append(sd.Subtitle ?? "").Append(':').Append(sd.AudioRole ?? "").Append(':').Append(sd.OutputEndpointId ?? "").Append(':').Append(sd.InputEndpointId ?? "").Append(':').Append(sd.ShowInTrayPanel).Append(':').Append(sd.Hidden).Append(';');
                }
            }
            if (currentPage == ControlCenterPage.Settings) {
                if (pref.AppAudioRoutes != null && pref.AppAudioRoutes.Count > 0) {
                    var rKeys = new List<string>(pref.AppAudioRoutes.Keys);
                    rKeys.Sort(StringComparer.OrdinalIgnoreCase);
                    foreach (string rk in rKeys) sb.Append("ar:").Append(rk).Append('=').Append(pref.AppAudioRoutes[rk] ?? "").Append(';');
                }
                if (owner.Audio != null && owner.Audio.AppSessions != null) {
                    sb.Append("asess:").Append(owner.Audio.AppSessionsLoaded).Append(':').Append(owner.Audio.AppSessions.Length).Append(':');
                    foreach (var s in owner.Audio.AppSessions) {
                        if (s == null) continue;
                        sb.Append(s.Key ?? "").Append('=').Append(s.EndpointId ?? "").Append('/').Append(s.RoutedEndpointId ?? "").Append(';');
                    }
                }
            }
            if (pref.DeviceCustomDpiStages != null && pref.DeviceCustomDpiStages.Count > 0) {
                var dKeys = new List<string>(pref.DeviceCustomDpiStages.Keys);
                dKeys.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (string dk in dKeys) {
                    int[] arr = pref.DeviceCustomDpiStages[dk];
                    sb.Append("cdpi:").Append(dk).Append('=').Append(arr == null ? "" : String.Join(",", Array.ConvertAll(arr, delegate(int v) { return v.ToString(); }))).Append(';');
                }
            }
            sb.Append(pref.UpdateInstallDirectory ?? "").Append('|').Append(owner.IsStableInstalled).Append('|');
            if (pref.DesktopWidget != null) {
                var w = pref.DesktopWidget;
                sb.Append(w.Enabled).Append('|').Append(w.Style).Append('|').Append(w.DockEdge).Append('|').Append(w.AutoHideOnEdge).Append('|').Append(w.HiddenStyle ?? "").Append('|').Append(w.TopMost).Append('|').Append(w.FullscreenPolicy).Append('|').Append(w.CompactOnMaximized).Append('|').Append(w.MaxDevices).Append('|').Append(w.BackgroundOpacityPercent).Append('|').Append(w.ClickThrough).Append('|').Append(w.TransparentTextTone ?? "").Append('|').Append(w.SurfaceMode ?? "").Append('|').Append(w.CustomBackgroundColor ?? "").Append('|').Append(w.CustomTextColor ?? "").Append('|');
            }
            sb.Append(pref.LocalApi != null && pref.LocalApi.Enabled).Append('|').Append(owner.LocalApiRunning).Append('|').Append(owner.LocalApiPort).Append('|');
            if (currentPage == ControlCenterPage.DesktopPlugins) {
                sb.Append(owner.SkinWatchdogStatus).Append('|').Append(SkinPluginLauncher.IsRunning()).Append('|').Append(SkinPluginLauncher.ReadOptionsSignature()).Append('|');
            } else if (currentPage == ControlCenterPage.Settings) {
                sb.Append(SkinPluginLauncher.IsRunning()).Append('|');
            }
            if (pref.TaskbarOverlay != null) {
                var tb = pref.TaskbarOverlay;
                if (tb.MonitorOverrides != null) {
                    foreach (var ov in tb.MonitorOverrides) {
                        if (ov != null) sb.Append("tbm:").Append(ov.MonitorDeviceName).Append(':').Append(ov.OffsetX).Append(':').Append(ov.DockSide).Append(':').Append(ov.LayoutMode).Append(';');
                    }
                }
                sb.Append(tb.Enabled).Append('|').Append(tb.ShowIcons).Append('|').Append(tb.MaxDevices).Append('|').Append(tb.PrioritizeLowestBattery).Append('|').Append(tb.DockSide ?? "").Append('|').Append(tb.OffsetX).Append('|').Append(tb.HideOfflineDevices).Append('|').Append(tb.OfflineDisplayMode ?? "").Append('|').Append(tb.SurfaceMode ?? "").Append('|').Append(tb.OpacityPercent).Append('|').Append(tb.ScaleMode ?? "").Append('|').Append(tb.LayoutMode ?? "").Append('|').Append(tb.EarbudsDisplayMode ?? "").Append('|').Append(tb.AutoCrowdFallback).Append('|').Append(tb.MirrorOtherMonitors).Append('|').Append(tb.MonitorOverrides != null ? tb.MonitorOverrides.Count : 0).Append('|').Append(tb.MonitorDeviceName ?? "").Append('|').Append(tb.CustomBackgroundColor ?? "").Append('|').Append(tb.CustomTextColor ?? "").Append('|').Append(tb.ShowNetworkSpeed).Append('|').Append(tb.ShowDiskRead).Append('|');
            }
            sb.Append(pref.AlwaysShowAudioSwitchCard).Append('|').Append(pref.HideMainPanelVolume).Append('|');
            sb.Append(pref.SuggestDuplicateMerge).Append('|').Append(pref.ManualMergedPairs != null ? pref.ManualMergedPairs.Count : 0).Append('|').Append(pref.DismissedMergePromptKeys != null ? pref.DismissedMergePromptKeys.Count : 0).Append('|');
            if (pref.GamepadVibrationAlert != null) {
                var gv = pref.GamepadVibrationAlert;
                sb.Append("gv:").Append(gv.Enabled).Append(':').Append(gv.PulseCount).Append(':').Append(gv.IntensityPercent).Append(':').Append(gv.DurationMs).Append('|');
            }
            if (pref.LowBatterySoundAlert != null) {
                var ls = pref.LowBatterySoundAlert;
                sb.Append("ls:").Append(ls.Enabled).Append(':').Append(ls.Mode ?? "").Append(':').Append(ls.CustomWavPath ?? "").Append(':').Append(ls.TriggerAtWarning).Append(':').Append(ls.TriggerAtCritical).Append('|');
            }
            sb.Append(pref.PrimaryTrayGroupName ?? "").Append('|');
            sb.Append(pref.TaskbarOverlayStyle ?? "").Append('|').Append(pref.BatterySemanticColorMode ?? "").Append('|').Append(pref.EnableMicroAnimations).Append('|');
            sb.Append(pref.PausePollingInFullscreen).Append('|').Append(pref.OnboardingDismissed).Append('|').Append(audioBindingScopeKey ?? "").Append('|');
            // Appearance shows preferences only; its live preview paints from the owner without a
            // rebuild. Leaving volatile readings and overlay status in its signature made every
            // background poll or DPI/overlay status change rebuild (and visibly flash) the page.
            if (currentPage != ControlCenterPage.Appearance) {
                sb.Append(owner.TaskbarOverlayStatusCode).Append('|').Append(owner.TaskbarOverlayStatusMessage ?? "").Append('|').Append(owner.TaskbarOverlayDiagnostic ?? "").Append('|');
                sb.Append(owner.StoppedFamilyDeviceCount).Append('|').Append(owner.IsProbeToggleBusy).Append('|').Append(owner.IsFamilyOpBusy).Append('|');
                sb.Append(owner.GenericReady).Append('|').Append(owner.GenericError ?? "").Append('|').Append(owner.GenericHealthSummary ?? "").Append('|').Append(VendorStepAsideHelper.BuildSignature(VendorStepAsideHelper.Collect(owner.GenericHealth))).Append('|');
                sb.Append(owner.Current != null ? owner.Current.Percent.ToString() + ":" + owner.Current.Charging : "-").Append('|');
                sb.Append(owner.Dpi != null ? owner.Dpi.ActiveStage.ToString() + ":" + (owner.Dpi.Stages != null ? owner.Dpi.Stages.Count : 0) : "-").Append('|');
                sb.Append(owner.IsDpiRefreshing).Append('|').Append(owner.DpiError ?? "").Append('|');
                if (owner.WirelessDevices != null) {
                    foreach (var d in owner.WirelessDevices) {
                        if (d == null) continue;
                        sb.Append(d.Key).Append(':').Append(d.Percent.HasValue ? d.Percent.Value.ToString() : "-").Append(':').Append(d.Fresh).Append(':').Append(d.Charging);
                        if (d.Dpi != null) sb.Append(':').Append(d.Dpi.Current.HasValue ? d.Dpi.Current.Value.ToString() : "-");
                        sb.Append(';');
                    }
                }
            }
            if (pref.HiddenDeviceIds != null) {
                foreach (string hid in pref.HiddenDeviceIds) sb.Append("hid:").Append(hid).Append(';');
            }
            if (pref.HiddenNoBatteryDeviceIds != null) {
                foreach (string hnb in pref.HiddenNoBatteryDeviceIds) sb.Append("hnb:").Append(hnb).Append(';');
            }
            sb.Append("shd:").Append(showHiddenDevices).Append('|');
            sb.Append("shnb:").Append(showHiddenNoBatteryDevices).Append('|');
            if (pref.DeviceOrder != null) {
                foreach (string oid in pref.DeviceOrder) sb.Append("ord:").Append(oid).Append(';');
            }
            return sb.ToString();
        }

        internal void ShowExternalNotice(string text) {
            ShowNotice(text);
        }

        internal void ShowToast(string text) {
            ShowNotice(text, ControlCenterToast.InferTone(text));
        }

        internal void ShowToast(string text, ControlCenterToastTone tone) {
            ShowNotice(text, tone);
        }

        internal void ShowNotice(string text) {
            ShowNotice(text, ControlCenterToast.InferTone(text));
        }

        internal void ShowNotice(string text, ControlCenterToastTone tone) {
            if (IsDisposed || Disposing || closing || String.IsNullOrEmpty(text)) return;
            noticeLabel.Text = text;
            LayoutToast();
            noticeBar.ShowMessage(text, tone, 3600);
            noticeBar.BringToFront();
            if (globalSearchDropdown != null && globalSearchDropdown.Visible) globalSearchDropdown.BringToFront();
            noticeTimer.Stop();
        }

        internal static string BuildNoBatteryHideKey(UnadaptedDevice u) {
            if (u == null) return null;
            string baseKey = String.Format("unadapted:{0:X4}:{1:X4}", u.VendorId & 0xFFFF, u.ProductId & 0xFFFF);
            string clean = UnadaptedDevice.CleanProduct(u.Product);
            if (String.IsNullOrEmpty(clean)) return baseKey;
            uint hash = 2166136261u;
            byte[] utf8 = Encoding.UTF8.GetBytes(clean.ToLowerInvariant());
            for (int i = 0; i < utf8.Length; i++) {
                hash ^= utf8[i];
                hash *= 16777619u;
            }
            return baseKey + ":" + hash.ToString("X8");
        }

        internal List<ControlCenterDeviceItem> BuildDeviceItems() {
            var list = new List<ControlCenterDeviceItem>();
            var pref = DeviceSettings.Current;
            var layout = WirelessLayout.Build(owner, 0, 100000, true);
            var unadapted = owner.UnadaptedDevicesSnapshot;
            Func<int?, int?, UnadaptedDevice> findSameVendorUnadapted = delegate(int? vid, int? excludePid) {
                if (!vid.HasValue || unadapted == null) return null;
                for (int ui = 0; ui < unadapted.Length; ui++) {
                    var u = unadapted[ui];
                    if (u == null || u.VendorId != vid.Value) continue;
                    if (excludePid.HasValue && u.ProductId == excludePid.Value) continue;
                    string prod = (u.Product ?? "").ToLowerInvariant();
                    if (prod.Contains("receiver") || prod.Contains("dongle") || prod.Contains("接收器") || prod.Contains("2.4g") || prod.Contains("wireless")) continue;
                    return u;
                }
                return null;
            };
            foreach (var card in layout.All) {
                if (card == null || card.Id == "empty" || card.ShowcaseAudio || AudioBindings.IsShowcaseDeviceKey(card.Id)) continue;
                bool isNoBat = card.AudioOnly;
                var item = new ControlCenterDeviceItem {
                    Key = card.Id,
                    Name = card.Name,
                    Kind = card.Kind ?? "other",
                    Battery = card.Battery,
                    Card = card,
                    IsNativeMouse = card.NativeMouse,
                    IsNativeHeadset = card.NativeHeadset,
                    IsAudioOnly = card.AudioOnly,
                    Hidden = pref != null && pref.HiddenDeviceIds != null && pref.HiddenDeviceIds.Contains(card.Id),
                    PinnedTray = pref != null && pref.TrayDeviceId == card.Id,
                    CanRename = !card.AudioOnly && (card.NativeMouse || card.NativeHeadset || card.Device != null),
                    CanHide = true,
                    CanPinTray = !card.AudioOnly,
                    Capability = isNoBat ? DeviceBatteryCapability.NoBatteryPlaceholder : DeviceBatteryCapability.Supported
                };
                if (card.AudioOnly) {
                    item.Transport = "仅音频控制";
                    string audioState = card.Subtitle ?? "不提供电池读数";
                    item.StateText = item.Hidden ? audioState + " · 已隐藏" : audioState;
                    item.NoBatteryReason = item.Hidden ? "已隐藏" : "仅音频";
                    item.VerificationText = "系统音频通道";
                } else if (card.NativeMouse) {
                    item.Transport = "2.4 GHz 接收器";
                    var reading = owner.Current ?? owner.LastGood;
                    if (reading != null) item.LastReadingUtc = reading.TimestampUtc;
                    if (card.Battery != null && card.Battery.Fresh) {
                        item.StateText = card.Battery.ExternalChargeSpike
                            ? Localization.T("devices.state.external_charge_spike", "外接充电中 · 电压虚高（拔线后更新真实电量）")
                            : (card.Battery.Charging ? card.Battery.ChargingLabel + " · " + card.Battery.TimeText : "在线 · " + card.Battery.TimeText);
                    } else {
                        string offlineText = FormatOfflineState("mouse", item.LastReadingUtc, "暂未取得读数");
                        var wiredCandidate = findSameVendorUnadapted(0x373B, 0x1278);
                        item.StateText = wiredCandidate != null
                            ? offlineText + " · " + Localization.Format("devices.state.wired_candidate", "检测到同品牌有线接入 ({0:X4}:{1:X4})，暂未适配有线协议", wiredCandidate.VendorId, wiredCandidate.ProductId)
                            : offlineText;
                    }
                    item.VerificationText = Localization.T("devices.verify.a", "本项目已实机验证（A 级）");
                    if (pref != null && pref.DpiControlEnabled && owner.Dpi != null && owner.Dpi.Stages != null && owner.Dpi.Stages.Count > 0) {
                        var arr = new int[owner.Dpi.Stages.Count];
                        for (int i = 0; i < owner.Dpi.Stages.Count; i++) arr[i] = owner.Dpi.Stages[i].XDpi;
                        item.DpiStages = arr;
                        item.ActiveDpiIndex = owner.Dpi.ActiveStage;
                        item.CurrentDpi = owner.Dpi.ActiveStage >= 0 && owner.Dpi.ActiveStage < arr.Length ? (int?)arr[owner.Dpi.ActiveStage] : null;
                        item.HasWritableDpi = owner.CanSetNativeDpi;
                        item.DpiTargetToken = owner.NativeDpiToken;
                    }
                } else if (card.NativeHeadset) {
                    item.Transport = "2.4 GHz 接收器";
                    if (owner.Headset != null) item.LastReadingUtc = owner.Headset.BatteryTimestampUtc;
                    item.StateText = card.Battery != null && card.Battery.Fresh
                        ? (card.Battery.Charging ? "充电中 · " + card.Battery.TimeText : "在线 · " + card.Battery.TimeText)
                        : FormatOfflineState("headset", item.LastReadingUtc, "暂未取得读数");
                    item.VerificationText = Localization.T("devices.verify.a", "本项目已实机验证（A 级）");
                } else if (card.Device != null) {
                    var dev = card.Device;
                    item.Transport = String.IsNullOrEmpty(dev.Transport) ? "无线设备" : dev.Transport;
                    if (dev.ConfirmedTime != DateTime.MinValue) item.LastReadingUtc = dev.ConfirmedTime;
                    if (card.Battery != null && card.Battery.Fresh && card.Battery.ExternalChargeSpike) {
                        item.StateText = Localization.T("devices.state.external_charge_spike", "外接充电中 · 电压虚高（拔线后更新真实电量）");
                    } else if (card.Battery != null && !card.Battery.Fresh && card.Battery.Percent.HasValue) {
                        string offlineText = FormatOfflineState(item.Kind, item.LastReadingUtc, WirelessLayout.Subtitle(dev, card.Battery));
                        var wiredCandidate = (item.Kind == "mouse" || item.Kind == "keyboard") ? findSameVendorUnadapted(dev.VendorId, dev.ProductId) : null;
                        item.StateText = wiredCandidate != null
                            ? offlineText + " · " + Localization.Format("devices.state.wired_candidate", "检测到同品牌有线接入 ({0:X4}:{1:X4})，暂未适配有线协议", wiredCandidate.VendorId, wiredCandidate.ProductId)
                            : offlineText;
                    } else {
                        item.StateText = WirelessLayout.Subtitle(dev, card.Battery);
                    }
                    item.VerificationText = dev.FamilyProbe ? Localization.T("devices.verify.probe", "自动识别（实验），待确认") :
                        dev.VerificationLevel == "A" ? Localization.T("devices.verify.a", "本项目已实机验证（A 级）") :
                        dev.VerificationLevel == "B" ? Localization.T("devices.verify.b", "多方验证（B 级）") : Localization.T("devices.verify.c", "C 级，待实机验证");
                    if (card.Battery != null && card.Battery.Approximate && !card.Battery.ExternalChargeSpike) {
                        item.VerificationText += " · " + Localization.T("devices.verify.estimated", "硬件按档位/电压估算");
                    }
                    item.CanStopFamily = dev.CanDisable;
                    item.Buds = dev.Buds;
                    if (pref != null && pref.DpiControlEnabled && dev.Dpi != null && dev.Dpi.Supported && dev.Dpi.Stages != null && dev.Dpi.Stages.Length > 0) {
                        int[] effectiveStages = WirelessLayout.EffectiveDpiStages(dev, pref);
                        item.DpiStages = effectiveStages.Length > 0 ? effectiveStages : dev.Dpi.Stages;
                        item.HardwareDpiStages = dev.Dpi.Stages;
                        item.HasCustomDpiStages = WirelessLayout.HasCustomDpiStages(dev, pref);
                        item.CurrentDpi = dev.Dpi.Current;
                        item.ActiveDpiIndex = item.HasCustomDpiStages
                            ? (dev.Dpi.Current.HasValue ? Array.IndexOf(item.DpiStages, dev.Dpi.Current.Value) : -1)
                            : ((dev.Dpi.ActiveStageIndex.HasValue && dev.Dpi.ActiveStageIndex.Value >= 0 && dev.Dpi.ActiveStageIndex.Value < item.DpiStages.Length)
                                ? dev.Dpi.ActiveStageIndex.Value
                                : (dev.Dpi.Current.HasValue ? Array.IndexOf(item.DpiStages, dev.Dpi.Current.Value) : -1));
                        item.HasWritableDpi = owner.CanSetWirelessDpi(dev.Id, dev.Dpi.TargetToken);
                        item.CanEditDpiValue = owner.CanEditWirelessDpiValue(dev.Id, dev.Dpi.TargetToken);
                        item.DpiMin = dev.Dpi.EffectiveMinDpi;
                        item.DpiMax = dev.Dpi.EffectiveMaxDpi;
                        item.DpiStep = dev.Dpi.EffectiveStepDpi;
                        item.DpiTargetToken = dev.Dpi.TargetToken;
                    }
                } else {
                    item.Transport = "已隐藏 / 离线";
                    item.StateText = card.Subtitle ?? "设备未连接";
                    item.VerificationText = "—";
                }
                list.Add(item);
            }
            if (pref != null && pref.ShowcaseDevices != null && pref.ShowcaseDevices.Count > 0) {
                for (int si = 0; si < pref.ShowcaseDevices.Count; si++) {
                    var sd = pref.ShowcaseDevices[si];
                    if (sd == null || String.IsNullOrEmpty(sd.Id)) continue;
                    string role = ShowcaseDeviceEntry.NormalizeAudioRole(sd.AudioRole);
                    var outDev = !String.IsNullOrWhiteSpace(sd.OutputEndpointId) ? WirelessLayout.FindAudioEndpoint(owner.Audio, sd.OutputEndpointId, 0) : null;
                    var inDev = !String.IsNullOrWhiteSpace(sd.InputEndpointId) ? WirelessLayout.FindAudioEndpoint(owner.Audio, sd.InputEndpointId, 1) : null;
                    bool isDefOut = outDev != null && owner.Audio != null && AudioControl.SameId(owner.Audio.ConsoleOutputId, sd.OutputEndpointId);
                    bool isDefIn = inDev != null && owner.Audio != null && AudioControl.SameId(owner.Audio.ConsoleInputId, sd.InputEndpointId);
                    string matchedKey = WirelessLayout.FindMatchedActiveDeviceForShowcase(sd, owner, pref);
                    if (!String.IsNullOrEmpty(matchedKey)) {
                        var activeTarget = list.Find(delegate(ControlCenterDeviceItem it) { return it != null && String.Equals(it.Key, matchedKey, StringComparison.Ordinal); });
                        if (activeTarget != null && String.IsNullOrEmpty(activeTarget.AudioRole) && sd.HasAudioCapability) {
                            activeTarget.AudioRole = role;
                            activeTarget.AudioOutputEndpointId = sd.OutputEndpointId;
                            activeTarget.AudioInputEndpointId = sd.InputEndpointId;
                            activeTarget.AudioOutputAvailable = outDev != null;
                            activeTarget.AudioInputAvailable = inDev != null;
                            activeTarget.AudioIsDefaultOutput = isDefOut;
                            activeTarget.AudioIsDefaultInput = isDefIn;
                            activeTarget.AudioMicMuted = inDev != null ? inDev.Muted : (bool?)null;
                        }
                        continue;
                    }
                    list.Add(new ControlCenterDeviceItem {
                        Key = sd.Id,
                        Name = sd.Name ?? "展示设备",
                        Kind = ShowcaseDeviceEntry.NormalizeKind(sd.Kind),
                        Transport = !String.IsNullOrWhiteSpace(sd.TransportLabel) ? sd.TransportLabel : (sd.HasAudioCapability ? "音频外设" : "桌面展示"),
                        StateText = WirelessLayout.ShowcaseAudioSubtitle(sd, owner.Audio),
                        VerificationText = "设备墙展示",
                        Capability = DeviceBatteryCapability.Supported,
                        Hidden = sd.Hidden,
                        CanRename = true,
                        CanHide = true,
                        CanPinTray = false,
                        IsShowcase = true,
                        ShowcaseEntry = sd.Clone(),
                        AudioRole = role,
                        AudioOutputEndpointId = sd.OutputEndpointId,
                        AudioInputEndpointId = sd.InputEndpointId,
                        AudioOutputAvailable = outDev != null,
                        AudioInputAvailable = inDev != null,
                        AudioIsDefaultOutput = isDefOut,
                        AudioIsDefaultInput = isDefIn,
                        AudioMicMuted = inDev != null ? inDev.Muted : (bool?)null
                    });
                }
            }
            if (unadapted != null) {
                var stepAsideEntries = VendorStepAsideHelper.Collect(owner.GenericHealth);
                var showcaseVidPids = new HashSet<long>();
                if (pref != null && pref.ShowcaseDevices != null) {
                    for (int si = 0; si < pref.ShowcaseDevices.Count; si++) {
                        var sd = pref.ShowcaseDevices[si];
                        if (sd != null && sd.VendorId.HasValue && sd.ProductId.HasValue) {
                            showcaseVidPids.Add(((long)(sd.VendorId.Value & 0xFFFF) << 16) | (uint)(sd.ProductId.Value & 0xFFFF));
                        }
                    }
                }
                for (int i = 0; i < unadapted.Length; i++) {
                    var u = unadapted[i];
                    if (u == null) continue;
                    long uvp = ((long)(u.VendorId & 0xFFFF) << 16) | (uint)(u.ProductId & 0xFFFF);
                    if (showcaseVidPids.Contains(uvp)) continue;
                    string clean = UnadaptedDevice.CleanProduct(u.Product);
                    if (String.IsNullOrEmpty(clean)) clean = String.Format("USB 设备 ({0:X4}:{1:X4})", u.VendorId, u.ProductId);
                    string uKind = ShowcaseDeviceEntry.NormalizeKind(u.InferredKind);
                    string uStem = WirelessLayout.ExtractUniversalModelStem(clean);
                    bool shadowedByOnlineBattery = false;
                    if (uStem.Length >= 6 && (uKind == "mouse" || uKind == "keyboard" || uKind == "gamepad" || uKind == "headset" || uKind == "earbuds")) {
                        for (int li = 0; li < list.Count; li++) {
                            var existing = list[li];
                            if (existing == null || existing.IsShowcase || existing.IsAudioOnly) continue;
                            if (existing.Battery == null || !existing.Battery.Fresh) continue;
                            if (!String.Equals(ShowcaseDeviceEntry.NormalizeKind(existing.Kind), uKind, StringComparison.Ordinal)) continue;
                            string exStem = WirelessLayout.ExtractUniversalModelStem(existing.Name);
                            if (WirelessLayout.UniversalStemsMatch(uStem, exStem)) {
                                shadowedByOnlineBattery = true;
                                break;
                            }
                        }
                    }
                    if (shadowedByOnlineBattery) continue;
                    var stepAside = stepAsideEntries.Count > 0
                        ? VendorStepAsideHelper.MatchUnadapted(u, stepAsideEntries, CompatibilityCatalog.FindEntryIdsForVidPid)
                        : null;
                    string hideKey = BuildNoBatteryHideKey(u);
                    bool isHiddenNoBat = pref != null && pref.IsNoBatteryDeviceHidden(hideKey);
                    list.Add(new ControlCenterDeviceItem {
                        Key = String.Format("unadapted:{0:X4}:{1:X4}:{2}", u.VendorId, u.ProductId, i),
                        Name = clean,
                        Kind = uKind,
                        Transport = String.Format("USB ({0:X4}:{1:X4})", u.VendorId, u.ProductId),
                        StateText = isHiddenNoBat
                            ? "已从未读电量列表隐藏（不影响诊断导出与后续新协议适配）"
                            : (stepAside != null
                                ? ("检测到 " + stepAside.AppName + " 正在运行，已自动避让（退出后自动显示）")
                                : "已连接（未适配或无电量接口）"),
                        NoBatteryReason = isHiddenNoBat ? "已隐藏" : (stepAside != null ? "官方驱动避让" : "读不到电量"),
                        VerificationText = stepAside != null
                            ? ("已适配设备 · 为避免与官方驱动冲突已自动避让，完全退出 " + stepAside.AppName + " 后自动恢复")
                            : "尚未适配，可在「诊断与反馈」提交资料",
                        Capability = DeviceBatteryCapability.NoBatteryPlaceholder,
                        Unadapted = u,
                        NoBatteryHideKey = hideKey,
                        HiddenFromNoBatteryList = isHiddenNoBat
                    });
                }
            }
            return list;
        }

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SendMessageCueBanner(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

        const int WM_SETREDRAW = 0x000B;
        const int EM_SETCUEBANNER = 0x1501;
        const uint RDW_ERASE = 0x0004;
        const uint RDW_FRAME = 0x0400;
        const uint RDW_INVALIDATE = 0x0001;
        const uint RDW_ALLCHILDREN = 0x0080;
        const uint RDW_UPDATENOW = 0x0100;

        void SyncSupporterRail(AudioBindings prefOverride = null) {
            if (rail == null || rail.IsDisposed) return;
            var pref = prefOverride ?? DeviceSettings.Current;
            rail.ActiveSupporterBadge = (pref != null && !pref.HideSupporterBadge) ? SupporterBadgeVerifier.ResolveActive(pref) : null;
            rail.ActiveSupporterCardTheme = pref != null ? pref.SupporterBadgeTheme : null;
        }

        internal Func<string, string, bool> ConfirmationOverride;

        bool ConfirmAction(string title, string message) {
            if (ConfirmationOverride != null) return ConfirmationOverride(title, message);
            return ThemedMessage.Show(this, title, message, MessageBoxButtons.YesNo, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        internal static void ApplyOffline2faIfValid(AudioBindings p, string tag, string secret, string groupId, string groupName) {
            if (p == null) return;
            string cleanTag = (tag ?? "").Trim().ToUpperInvariant();
            string cleanSecret = (secret ?? "").Trim().ToUpperInvariant();
            if (SupporterOffline2fa.IsValidCredential(cleanTag, cleanSecret)) {
                p.SupporterOffline2faTag = cleanTag;
                p.SupporterOffline2faSecret = cleanSecret;
            }
            string cleanGid = (groupId ?? "").Trim();
            if (System.Text.RegularExpressions.Regex.IsMatch(cleanGid, @"\A[1-9][0-9]{4,14}\z")) {
                p.SupporterVipGroupId = cleanGid;
            }
            if (!String.IsNullOrWhiteSpace(groupName)) {
                var sb = new System.Text.StringBuilder();
                foreach (char c in groupName.Trim()) {
                    if (!Char.IsControl(c)) sb.Append(c);
                    if (sb.Length >= 48) break;
                }
                if (sb.Length > 0) p.SupporterVipGroupName = sb.ToString();
            }
        }

        internal static void ClearOffline2fa(AudioBindings p) {
            if (p == null) return;
            p.SupporterOffline2faTag = null;
            p.SupporterOffline2faSecret = null;
            p.SupporterVipGroupId = null;
            p.SupporterVipGroupName = null;
        }

        internal bool ApplySupporterToken(string rawToken, out string error) {
            SupporterBadgeInfo badge;
            if (!SupporterBadgeVerifier.TryVerify(rawToken, out badge, out error)) return false;
            string cleanToken = SupporterBadgeVerifier.NormalizeTokenInput(rawToken);
            string lease = null;
            SupporterActivationResult res = null;
            if (badge.RequiresDeviceActivation) {
                res = SupporterActivationClient.Activate(cleanToken);
                if (res == null || !res.Success) {
                    if (res != null && res.ErrorCode == "revoked") {
                        var curPref = DeviceSettings.Current;
                        if (curPref != null && String.Equals(SupporterBadgeVerifier.NormalizeTokenInput(curPref.SupporterToken), cleanToken, StringComparison.Ordinal)) {
                            UpdatePreference(delegate(AudioBindings p) { ClearOffline2fa(p); });
                        }
                    }
                    error = res != null ? res.Message : "联网激活失败，请稍后重试。";
                    return false;
                }
                lease = res.Lease;
                badge = badge.WithBinding(res.UsedDevices, res.MaxDevices);
            }
            if (!UpdatePreference(delegate(AudioBindings p) {
                if (!String.Equals(p.SupporterToken, cleanToken, StringComparison.Ordinal)) {
                    p.SupporterLastQqNumber = null;
                    ClearOffline2fa(p);
                }
                p.SupporterToken = cleanToken;
                p.SupporterActivationLease = lease;
                if (res != null) ApplyOffline2faIfValid(p, res.Offline2faTag, res.Offline2faSecret, res.Offline2faGroupId, res.Offline2faGroupName);
                p.SupporterBadgeStyle = badge.BadgeStyle;
                p.HideSupporterBadge = false;
            })) {
                error = "设置未保存，请稍后重试。";
                return false;
            }
            SyncSupporterRail();
            string suffix = badge.RequiresDeviceActivation
                ? ("（已绑定 " + badge.BoundUsedDevices + "/" + badge.BoundMaxDevices + " 台，同步解锁典藏桌面皮肤）")
                : "（同步解锁典藏桌面皮肤）";
            ShowNotice("已激活「" + badge.TierLabel + "」：" + badge.Nickname + suffix + "。若你已在 VIP QQ 群，打开「VIP QQ 群」用原 QQ 点一次获取口令关联新档位（无需退群），再回群发 /同步名片 立即升级。");
            return true;
        }

        void UnbindCurrentSupporterDevice() {
            if (unbindingSupporter || closing || IsDisposed) return;
            var pref = DeviceSettings.Current;
            var active = SupporterBadgeVerifier.ResolveActive(pref);
            if (active == null || !active.RequiresDeviceActivation) return;
            if (!ConfirmAction(
                "解绑本机名额",
                "解绑后将释放此感谢码的 1 个设备名额，本机将恢复为未激活状态。\r\n提示：每 90 天仅可自助换机解绑 1 次，且解绑不影响你已加入的 VIP QQ 群身份。确定解绑吗？")) {
                return;
            }
            string cleanToken = SupporterBadgeVerifier.NormalizeTokenInput(pref.SupporterToken);
            unbindingSupporter = true;
            if (currentPage == ControlCenterPage.Diagnostics) RebuildCurrentPage();
            System.Threading.ThreadPool.QueueUserWorkItem(delegate {
                SupporterActivationResult res = SupporterActivationClient.Deactivate(cleanToken);
                try {
                    if (!IsDisposed && IsHandleCreated) {
                        BeginInvoke((MethodInvoker)delegate {
                            unbindingSupporter = false;
                            if (IsDisposed || closing) return;
                            if (res != null && res.Success) {
                                bool stillSameToken = true;
                                if (UpdatePreference(delegate(AudioBindings p) {
                                    if (!String.Equals(SupporterBadgeVerifier.NormalizeTokenInput(p.SupporterToken), cleanToken, StringComparison.Ordinal)) {
                                        stillSameToken = false;
                                        return;
                                    }
                                    p.SupporterToken = null;
                                    p.SupporterActivationLease = null;
                                    p.SupporterLastQqNumber = null;
                                    ClearOffline2fa(p);
                                    p.SupporterBadgeStyle = null;
                                    p.SupporterBadgeTheme = null;
                                    p.HideSupporterBadge = false;
                                })) {
                                    if (stillSameToken) {
                                        SyncSupporterRail();
                                        ShowNotice(res.Message);
                                    } else {
                                        ShowNotice("原感谢码已释放本机名额，当前新激活的感谢码保持不变。");
                                    }
                                }
                            } else {
                                ShowNotice(res != null ? res.Message : "解绑失败，请稍后重试。");
                            }
                            if (currentPage == ControlCenterPage.Diagnostics) RebuildCurrentPage();
                        });
                    }
                } catch (InvalidOperationException) {
                    unbindingSupporter = false;
                }
            });
        }

        internal void OpenSupporterEntry() {
            OpenSupporterHonorDialog();
        }

        void OpenSupporterHonorDialog() {
            var pref = DeviceSettings.Current;
            var badge = SupporterBadgeVerifier.ResolveActive(pref);
            // DeviceSettings.Current returns a fresh Clone() each call; keep a single mutable working copy for live rail sync and save.
            var workingPref = pref != null ? pref.Clone() : new AudioBindings();
            bool showInRail = !workingPref.HideSupporterBadge;
            string currentTheme = workingPref.SupporterBadgeTheme;
            string currentPopupMode = AudioBindings.NormalizePopupSupporterMode(workingPref.PopupSupporterMode);
            bool dirty = false;
            using (var dlg = new SupporterHonorDialog(
                palette,
                dark,
                uiScale,
                badge,
                showInRail,
                delegate(string nextStyle) {
                    if (badge == null) return;
                    workingPref.SupporterBadgeStyle = nextStyle;
                    dirty = true;
                    SyncSupporterRail(workingPref);
                    if (rail != null && !rail.IsDisposed) rail.Update();
                },
                delegate(bool nextVisible) {
                    if (badge == null) return;
                    workingPref.HideSupporterBadge = !nextVisible;
                    dirty = true;
                    SyncSupporterRail(workingPref);
                    if (rail != null && !rail.IsDisposed) rail.Update();
                },
                delegate {
                    if (!closing && !IsDisposed) {
                        string prevToken = workingPref.SupporterToken;
                        OpenSupporterTokenDialog();
                        var latest = DeviceSettings.Current;
                        if (latest != null && !String.Equals(latest.SupporterToken, prevToken, StringComparison.Ordinal)) {
                            string keptTheme = workingPref.SupporterBadgeTheme;
                            bool keptHide = workingPref.HideSupporterBadge;
                            string keptMode = workingPref.PopupSupporterMode;
                            workingPref = latest.Clone();
                            workingPref.SupporterBadgeTheme = keptTheme;
                            workingPref.HideSupporterBadge = keptHide;
                            workingPref.PopupSupporterMode = keptMode;
                            dirty = true;
                            SyncSupporterRail(workingPref);
                        }
                    }
                },
                currentTheme,
                delegate(string nextTheme) {
                    if (badge == null) return;
                    workingPref.SupporterBadgeTheme = nextTheme;
                    dirty = true;
                    SyncSupporterRail(workingPref);
                    if (rail != null && !rail.IsDisposed) rail.Update();
                },
                currentPopupMode,
                delegate(string nextPopupMode) {
                    if (badge == null) return;
                    workingPref.PopupSupporterMode = AudioBindings.NormalizePopupSupporterMode(nextPopupMode);
                    dirty = true;
                },
                delegate {
                    if (!closing && !IsDisposed) OpenSupportSection();
                },
                delegate {
                    if (!closing && !IsDisposed) OpenSupporterQqGroupDialog();
                })) {
                dlg.ShowDialog(this);
            }
            if (dirty && !IsDisposed && !closing) {
                try {
                    owner.SavePreferences(workingPref);
                    owner.ConfigurationChanged(false);
                    SyncSupporterRail();
                    lastDataSignature = ComputeDataSignature();
                    if (currentPage == ControlCenterPage.Diagnostics) RebuildCurrentPage();
                } catch (Exception ex) {
                    ShowNotice("徽章设置未保存：" + ex.Message);
                }
            }
        }

        void OpenSupporterQqGroupDialog() {
            var pref = DeviceSettings.Current;
            var badge = SupporterBadgeVerifier.ResolveActive(pref);
            if (badge == null) {
                ShowNotice("请先激活支持者感谢码后再加入 VIP 支持者群。");
                return;
            }
            using (var dlg = new SupporterQqGroupDialog(
                palette,
                dark,
                uiScale,
                badge,
                pref != null ? pref.SupporterToken : null,
                pref != null ? pref.SupporterLastQqNumber : null,
                delegate(string acceptedQq) {
                    if (!closing && !IsDisposed && SupporterQqJoinClient.IsValidQqNumber(acceptedQq)) {
                        UpdatePreference(delegate(AudioBindings p) { p.SupporterLastQqNumber = acceptedQq.Trim(); });
                    }
                },
                pref != null ? pref.SupporterOffline2faTag : null,
                pref != null ? pref.SupporterOffline2faSecret : null,
                pref != null ? pref.SupporterVipGroupId : null,
                pref != null ? pref.SupporterVipGroupName : null,
                delegate(string offTag, string offSec, string offGid, string offGname) {
                    if (!closing && !IsDisposed) {
                        UpdatePreference(delegate(AudioBindings p) { ApplyOffline2faIfValid(p, offTag, offSec, offGid, offGname); });
                    }
                },
                delegate {
                    if (!closing && !IsDisposed) {
                        UpdatePreference(delegate(AudioBindings p) { ClearOffline2fa(p); });
                    }
                })) {
                dlg.ShowDialog(this);
            }
        }

        void OpenSupporterTokenDialog() {
            var pref = DeviceSettings.Current;
            using (var dlg = new SupporterTokenDialog(dark, pref != null ? pref.SupporterToken : null)) {
                if (dlg.ShowDialog(this) == DialogResult.OK && dlg.VerifiedBadge != null) {
                    if (closing || IsDisposed) return;
                    if (!UpdatePreference(delegate(AudioBindings p) {
                        if (!String.Equals(p.SupporterToken, dlg.NormalizedToken, StringComparison.Ordinal)) {
                            p.SupporterLastQqNumber = null;
                            ClearOffline2fa(p);
                        }
                        p.SupporterToken = dlg.NormalizedToken;
                        p.SupporterActivationLease = dlg.ActivatedLease;
                        ApplyOffline2faIfValid(p, dlg.ActivatedOffline2faTag, dlg.ActivatedOffline2faSecret, dlg.ActivatedOffline2faGroupId, dlg.ActivatedOffline2faGroupName);
                        p.SupporterBadgeStyle = dlg.VerifiedBadge.BadgeStyle;
                        p.HideSupporterBadge = false;
                    })) return;
                    SyncSupporterRail();
                    string suffix = dlg.VerifiedBadge.RequiresDeviceActivation
                        ? ("（已绑定 " + dlg.VerifiedBadge.BoundUsedDevices + "/" + dlg.VerifiedBadge.BoundMaxDevices + " 台，同步解锁典藏桌面皮肤）")
                        : "（同步解锁典藏桌面皮肤）";
                    ShowNotice("已激活「" + dlg.VerifiedBadge.TierLabel + "」：" + dlg.VerifiedBadge.Nickname + suffix + "。若你已在 VIP QQ 群，打开「VIP QQ 群」用原 QQ 点一次获取口令关联新档位（无需退群），再回群发 /同步名片 立即升级。");
                }
            }
        }

        void CloseInlineDpiPopup() {
            var pop = activeInlineDpiPopup;
            activeInlineDpiPopup = null;
            if (pop != null && !pop.IsDisposed) {
                try { pop.Close(); } catch (Exception ex) { SafeDiagnostic.Transition("control_center", "close_dpi_popup:" + ex.GetType().Name); }
                try { pop.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("control_center", "dispose_dpi_popup:" + ex.GetType().Name); }
            }
        }

        void RebuildCurrentPage(bool resetScroll = false) {
            RebuildCurrentPageCore(resetScroll, true);
        }

        void RebuildCurrentPageCore(bool resetScroll, bool cancelSlide) {
            if (IsDisposed || Disposing || closing || rebuilding) return;
            if (cancelSlide) EndPageSlideAnimation();
            CloseInlineDpiPopup();
            rebuilding = true;
            deferredDataRefresh = false;
            SyncSupporterRail();
            lastDataSignature = ComputeDataSignature();

            Point savedScroll = resetScroll ? Point.Empty : pageHost.AutoScrollPosition;
            var scrollHost = pageHost as FluentScrollInnerPanel;
            bool lockRedraw = !pageHost.IsDisposed && !pageHost.Disposing && pageHost.IsHandleCreated && pageHost.Visible;
            if (lockRedraw) {
                if (scrollHost != null) scrollHost.ExternalRedrawLocked = true;
                SendMessage(pageHost.Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
            }
            pageHost.SuspendLayout();
            bool layoutResumed = false;
            try {
                try {
                    appearanceLivePreview = null;
                    while (pageHost.Controls.Count > 0) {
                        var old = pageHost.Controls[0];
                        pageHost.Controls.RemoveAt(0);
                        old.Dispose();
                    }
                    Control content;
                    if (currentPage == ControlCenterPage.Devices) content = BuildDevicesPage();
                    else if (currentPage == ControlCenterPage.Scenes) content = BuildScenesPage();
                    else if (currentPage == ControlCenterPage.Studio) content = BuildStudioPage();
                    else if (currentPage == ControlCenterPage.Appearance) content = BuildAppearancePage();
                    else if (currentPage == ControlCenterPage.Placement) content = BuildPlacementPage();
                    else if (currentPage == ControlCenterPage.Taskbar) content = BuildPlacementPage(true);
                    else if (currentPage == ControlCenterPage.DesktopPlugins) content = BuildDesktopPluginsPage();
                    else if (currentPage == ControlCenterPage.Reminders) content = BuildRemindersPage();
                    else if (currentPage == ControlCenterPage.Diagnostics) content = BuildDiagnosticsPage();
                    else content = BuildSettingsPage();
                    if (pageHost.ClientSize.Width > 0) {
                        content.Width = Math.Max(S(240), pageHost.ClientSize.Width - pageHost.Padding.Horizontal);
                    }
                    content.Dock = DockStyle.Top;
                    if (!VisualDesign.HighContrast && palette.Tokens.GradientOf(ThemeColor.CardBackground) != null) RevealBackdrop(content);
                    content.SizeChanged += delegate {
                        if (IsDisposed || Disposing || closing || rebuilding) return;
                        SyncPageViewportLayout();
                    };
                    pageHost.Controls.Add(content);
                } finally {
                    pageHost.ResumeLayout(true);
                    layoutResumed = true;
                    if (pageHost.Controls.Count > 0) {
                        var pageContent = pageHost.Controls[0];
                        pageContent.PerformLayout();
                        pageHost.PerformLayout();
                        pageContent.PerformLayout();
                    } else {
                        pageHost.PerformLayout();
                    }
                    SyncPageViewportLayout();
                    if (resetScroll) {
                        // WinForms scrolls the active child into view after initial layout.
                        // Keep focus on the page selector until the user tabs into Appearance.
                        if (currentPage == ControlCenterPage.Appearance && (ActiveControl == null || pageHost.Contains(ActiveControl)))
                            ActiveControl = rail;
                        pageHost.AutoScrollPosition = Point.Empty;
                        ApplyPendingSupportScroll();
                    } else if (savedScroll.X != 0 || savedScroll.Y != 0) {
                        int maxScrollY = Math.Max(0, pageHost.AutoScrollMinSize.Height - pageHost.ClientSize.Height);
                        int targetY = Math.Max(0, Math.Min(-savedScroll.Y, maxScrollY));
                        pageHost.AutoScrollPosition = new Point(Math.Max(0, -savedScroll.X), targetY);
                    }
                    if (overlayScrollBar != null && !overlayScrollBar.IsDisposed) overlayScrollBar.SyncVisibility();
                }
            } finally {
                if (!layoutResumed && !pageHost.IsDisposed) pageHost.ResumeLayout(false);
                rebuilding = false;
                if (lockRedraw && !pageHost.IsDisposed && pageHost.IsHandleCreated) {
                    if (scrollHost != null) scrollHost.ExternalRedrawLocked = false;
                    SendMessage(pageHost.Handle, WM_SETREDRAW, new IntPtr(1), IntPtr.Zero);
                    RedrawWindow(pageHost.Handle, IntPtr.Zero, IntPtr.Zero, RDW_ERASE | RDW_FRAME | RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW);
                } else if (scrollHost != null) {
                    scrollHost.ExternalRedrawLocked = false;
                }
            }
            FlushPendingDpiScale();
        }

        Panel CreateSpacer(int height, Color? backColor = null) {
            return new Panel { Dock = DockStyle.Top, Height = Math.Max(1, S(height)), BackColor = backColor ?? palette.WindowBackground };
        }

        Panel CreatePageRoot(string title, string subtitle = null, Control headerRight = null) {
            var root = new AutoHeightPagePanel { BackColor = palette.WindowBackground };
            int headH = Math.Max(S(String.IsNullOrEmpty(subtitle) ? 54 : 68), headerRight != null ? headerRight.Height + S(16) : 0);
            var head = new BufferedPanel { Dock = DockStyle.Top, Height = headH, BackColor = palette.WindowBackground };
            var lbl = new Label { Name = "PageHeaderTitle", Text = title, Font = titleFont, ForeColor = palette.Foreground, BackColor = palette.WindowBackground, AutoSize = true, Location = new Point(0, S(2)) };
            head.Controls.Add(lbl);
            Label sub = null;
            if (!String.IsNullOrEmpty(subtitle)) {
                sub = new Label { Name = "PageHeaderSubtitle", Text = subtitle, Font = subFont, ForeColor = secondary, BackColor = palette.WindowBackground, AutoSize = true, AutoEllipsis = true, Location = new Point(S(1), S(34)) };
                head.Controls.Add(sub);
            }
            if (headerRight != null) {
                headerRight.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                head.Controls.Add(headerRight);
                Action place = delegate {
                    int cw = head.ClientSize.Width;
                    if (cw <= 0) return;
                    int rx = Math.Max(0, cw - headerRight.Width);
                    headerRight.Location = new Point(rx, S(6));
                    if (sub != null) {
                        sub.MaximumSize = new Size(Math.Max(S(140), rx - S(16)), S(22));
                    }
                };
                head.Resize += delegate { place(); };
                place();
            } else if (sub != null) {
                Action clampSub = delegate {
                    if (head.ClientSize.Width > S(80)) sub.MaximumSize = new Size(head.ClientSize.Width - S(4), S(24));
                };
                head.Resize += delegate { clampSub(); };
                clampSub();
            }
            root.Controls.Add(head);
            if (owner.UpdateAvailable && !updateBannerDismissed) {
                var banner = CreateUpdateInlineBanner();
                root.Controls.Add(banner);
                root.Controls.SetChildIndex(banner, 0);
            }
            return root;
        }

        static string FormatOfflineState(string kind, DateTime lastReadingUtc, string fallback) {
            string baseLabel = kind == "headset" ? "耳机已关机" : (kind == "mouse" || kind == "keyboard" || kind == "gamepad") ? "休眠或已关机" : "未连接";
            string ago = BatteryEstimate.FormatTimeAgo(lastReadingUtc, DateTime.UtcNow);
            if (!String.IsNullOrEmpty(ago)) return baseLabel + " · 上次读数 " + ago;
            return !String.IsNullOrEmpty(fallback) ? fallback : baseLabel;
        }

        internal static List<ControlCenterDeviceItem> SortDevicesByUrgency(List<ControlCenterDeviceItem> items) {
            if (items == null) return new List<ControlCenterDeviceItem>();
            var indexed = new List<KeyValuePair<int, ControlCenterDeviceItem>>(items.Count);
            for (int i = 0; i < items.Count; i++) indexed.Add(new KeyValuePair<int, ControlCenterDeviceItem>(i, items[i]));
            indexed.Sort(delegate(KeyValuePair<int, ControlCenterDeviceItem> a, KeyValuePair<int, ControlCenterDeviceItem> b) {
                int ra = UrgencyRank(a.Value), rb = UrgencyRank(b.Value);
                if (ra != rb) return ra.CompareTo(rb);
                int pa = a.Value != null && a.Value.Battery != null && a.Value.Battery.Percent.HasValue ? a.Value.Battery.Percent.Value : 101;
                int pb = b.Value != null && b.Value.Battery != null && b.Value.Battery.Percent.HasValue ? b.Value.Battery.Percent.Value : 101;
                if (pa != pb) return pa.CompareTo(pb);
                return a.Key.CompareTo(b.Key);
            });
            var sorted = new List<ControlCenterDeviceItem>(items.Count);
            for (int i = 0; i < indexed.Count; i++) sorted.Add(indexed[i].Value);
            return sorted;
        }

        static int UrgencyRank(ControlCenterDeviceItem item) {
            if (item == null || item.Battery == null || !item.Battery.Fresh || !item.Battery.Percent.HasValue) return 2;
            return item.Battery.Charging ? 1 : 0;
        }

        Panel CreateUpdateInlineBanner() {
            float bannerScale = uiScale;
            Color bannerFill = VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(palette.Card, palette.Accent, dark ? 34 : 22);
            var banner = new SurfacePanel {
                Name = "UpdateInlineBanner",
                Dock = DockStyle.Top,
                Height = S(56),
                BackColor = palette.WindowBackground,
                SurfaceColor = bannerFill,
                Padding = Sp(14, 8, 12, 8),
                Margin = Sp(0, 0, 0, 12)
            };
            banner.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                var st = g.Save();
                g.ScaleTransform(bannerScale, bannerScale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float lw = banner.Width / bannerScale, lh = banner.Height / bannerScale;
                    var rect = new RectangleF(1f, 1f, Math.Max(10f, lw - 2f), Math.Max(10f, lh - 10f));
                    Color border = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(dark ? 115 : 95, palette.Accent);
                    CompactRenderer.Fill(g, rect, bannerFill, 10f);
                    using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 10f))
                    using (var pen = new Pen(border, 1f)) g.DrawPath(pen, p);
                } finally { g.Restore(st); }
            };
            string ver = String.IsNullOrEmpty(owner.UpdateVersion) ? "新版本" : "v" + owner.UpdateVersion;
            var titleLbl = new Label { Text = "发现新版本 " + ver, Font = boldFont, ForeColor = palette.Foreground, BackColor = Color.Transparent, AutoSize = true, Location = new Point(S(14), S(7)) };
            var hintLbl = new Label { Text = "包含最新设备协议与体验优化，可立即查看并安装", Font = subFont, ForeColor = secondary, BackColor = Color.Transparent, AutoSize = true, AutoEllipsis = true, Location = new Point(S(14), S(26)) };
            var laterBtn = new ControlCenterButton("稍后", palette, dark, subFont, ControlCenterButtonVariant.Quiet, null, uiScale) { Name = "UpdateBannerLaterButton" };
            laterBtn.Click += delegate { updateBannerDismissed = true; RebuildCurrentPage(); };
            var openBtn = new ControlCenterButton("查看更新", palette, dark, subFont, ControlCenterButtonVariant.Primary, null, uiScale) { Name = "UpdateBannerOpenButton" };
            openBtn.Click += delegate { owner.OpenUpdate(); };
            banner.Controls.Add(titleLbl);
            banner.Controls.Add(hintLbl);
            banner.Controls.Add(laterBtn);
            banner.Controls.Add(openBtn);
            Action layout = delegate {
                int cw = banner.ClientSize.Width;
                if (cw <= 0) return;
                int cy = (S(46) - openBtn.Height) / 2;
                openBtn.Location = new Point(Math.Max(S(180), cw - openBtn.Width - S(12)), cy);
                laterBtn.Location = new Point(Math.Max(S(110), openBtn.Left - laterBtn.Width - S(6)), cy);
                int maxW = Math.Max(S(100), laterBtn.Left - S(24));
                titleLbl.MaximumSize = new Size(maxW, S(20));
                hintLbl.MaximumSize = new Size(maxW, S(18));
            };
            banner.Resize += delegate { layout(); };
            layout();
            return banner;
        }

        Label CreateSectionHeading(string text, int topSpace = 14) {
            return new Label {
                Text = text,
                Font = subBoldFont,
                ForeColor = secondary,
                BackColor = palette.WindowBackground,
                AutoSize = true,
                Dock = DockStyle.Top,
                Padding = Sp(4, topSpace, 0, 8)
            };
        }

        ControlCenterCard CreateCard(Padding pad) {
            return new ControlCenterCard(palette, dark, Sp(pad.Left, pad.Top, pad.Right, pad.Bottom), uiScale);
        }

        Panel CreateSettingRow(string title, string subtitle, Control rightControl, bool topBorder, bool preferStacked = false, int minTextWidth = 185) {
            bool hoveredRow = false;
            int singleRowH = S(String.IsNullOrEmpty(subtitle) ? 54 : 64);
            Color hoverFill = VisualDesign.HighContrast ? palette.Card : ThemePalette.Blend(palette.Card, palette.Foreground, dark ? 10 : 8);
            var row = new SurfacePanel { Dock = DockStyle.Top, Width = S(680), Height = singleRowH, BackColor = palette.Card, SurfaceColor = palette.Card, Padding = Sp(0, 6, 0, 6) };
            float rowScale = uiScale;
            row.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                ThemeSurfaceRenderer.PaintHost(g, row, palette);
                var st = g.Save();
                g.ScaleTransform(rowScale, rowScale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float lw = row.Width / rowScale, lh = row.Height / rowScale;
                    if (hoveredRow && !VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, new RectangleF(4, 2, Math.Max(10, lw - 8), Math.Max(10, lh - 4)), hoverFill, 6f);
                    }
                    if (topBorder) {
                        // Hairline, inset 10px on both sides: visible enough to group rows, quiet enough not to box them.
                        using (var pen = new Pen(VisualDesign.HighContrast ? palette.Border : Color.FromArgb(dark ? 62 : 78, palette.Border), 1)) {
                            g.DrawLine(pen, 10, 0, Math.Max(10, lw - 10), 0);
                        }
                    }
                } finally { g.Restore(st); }
            };

            Action<Control, Color> syncSurfaceContainers = null;
            syncSurfaceContainers = delegate(Control c, Color surface) {
                if (c == null) return;
                if (c is FlowLayoutPanel || (c is Panel && !(c is SurfacePanel) && (c.BackColor == palette.Card || c.BackColor == hoverFill))) {
                    c.BackColor = surface;
                }
                for (int i = 0; i < c.Controls.Count; i++) syncSurfaceContainers(c.Controls[i], surface);
            };
            Action<bool> setRowHover = delegate(bool next) {
                if (row.IsDisposed || hoveredRow == next) return;
                hoveredRow = next;
                Color activeSurface = (hoveredRow && !VisualDesign.HighContrast) ? hoverFill : palette.Card;
                row.SurfaceColor = activeSurface;
                if (rightControl != null) syncSurfaceContainers(rightControl, activeSurface);
                row.Invalidate(true);
            };
            Action<Control> wireRowHover = null;
            wireRowHover = delegate(Control c) {
                if (c == null) return;
                c.MouseEnter += delegate { setRowHover(true); };
                c.MouseLeave += delegate {
                    if (row.IsDisposed || !row.IsHandleCreated) {
                        setRowHover(false);
                        return;
                    }
                    Point clientPt = row.PointToClient(Control.MousePosition);
                    setRowHover(row.ClientRectangle.Contains(clientPt));
                };
                for (int i = 0; i < c.Controls.Count; i++) wireRowHover(c.Controls[i]);
            };

            var titleLbl = new Label { Text = title, Font = bodyFont, ForeColor = palette.Foreground, BackColor = Color.Transparent, AutoSize = true, Location = new Point(S(10), S(String.IsNullOrEmpty(subtitle) ? 17 : 11)) };
            row.Controls.Add(titleLbl);
            Label subLbl = null;
            if (!String.IsNullOrEmpty(subtitle)) {
                subLbl = new Label { Text = subtitle, Font = subFont, ForeColor = secondary, BackColor = Color.Transparent, AutoSize = true, AutoEllipsis = false, Location = new Point(S(10), S(34)) };
                row.Controls.Add(subLbl);
            }
            if (rightControl != null) {
                row.Controls.Add(rightControl);
                var segs = rightControl as ControlCenterSegments;
                bool isAutoFlow = rightControl is FlowLayoutPanel && rightControl.AutoSize;
                if (isAutoFlow) rightControl.PerformLayout();
                Size initialPref = isAutoFlow ? rightControl.GetPreferredSize(Size.Empty) : rightControl.Size;
                int initialRightW = initialPref.Width > 0 ? initialPref.Width : rightControl.Width;
                if (isAutoFlow && initialPref.Width > 0 && initialPref.Height > 0) rightControl.Size = initialPref;
                int minTextPx = S(minTextWidth);
                bool inPosition = false;
                Action position = delegate {
                    if (inPosition) return;
                    int cw = row.ClientSize.Width;
                    if (cw < S(120)) return;
                    if (row.Parent == null && cw <= S(220)) return;
                    inPosition = true;
                    try {
                        if (isAutoFlow) rightControl.PerformLayout();
                        Size curPref = isAutoFlow ? rightControl.GetPreferredSize(Size.Empty) : rightControl.Size;
                        int autoW = curPref.Width > 0 ? curPref.Width : initialRightW;
                        int autoH = curPref.Height > 0 ? curPref.Height : rightControl.Height;
                        int naturalW = segs != null ? segs.NaturalWidth : (isAutoFlow ? autoW : initialRightW);
                        bool shouldStack = preferStacked || (cw - naturalW - S(28) < minTextPx && naturalW > S(130));
                        if (shouldStack) {
                            int maxW = Math.Max(S(120), cw - S(20));
                            if (segs != null) segs.FitMaxWidth(maxW);
                            else if (isAutoFlow) rightControl.Size = new Size(Math.Min(autoW, maxW), autoH);
                            else rightControl.Width = Math.Min(initialRightW, maxW);
                            titleLbl.Location = new Point(S(10), S(10));
                            titleLbl.MaximumSize = new Size(maxW, S(24));
                            int subH = 0;
                            if (subLbl != null) {
                                subLbl.Location = new Point(S(10), S(32));
                                subLbl.MaximumSize = new Size(maxW, 0);
                                subH = Math.Max(S(20), subLbl.GetPreferredSize(new Size(maxW, 0)).Height);
                            }
                            int ctrlTop = subLbl != null ? Math.Max(S(58), S(32) + subH + S(6)) : S(40);
                            int desiredH = ctrlTop + rightControl.Height + S(12);
                            if (row.Height != desiredH) row.Height = desiredH;
                            rightControl.Location = new Point(S(10), ctrlTop);
                        } else {
                            if (segs != null) segs.FitMaxWidth(naturalW);
                            else if (isAutoFlow) { if (rightControl.Width != autoW || rightControl.Height != autoH) rightControl.Size = new Size(autoW, autoH); }
                            else if (rightControl.Width != initialRightW) rightControl.Width = initialRightW;
                            int minRx = Math.Min(S(160), minTextPx + S(18));
                            int rx = Math.Max(minRx, cw - rightControl.Width - S(10));
                            if (segs != null && rx + rightControl.Width > cw - S(10)) {
                                segs.FitMaxWidth(Math.Max(S(100), cw - rx - S(10)));
                                rx = Math.Max(minRx, cw - rightControl.Width - S(10));
                            }
                            int maxTextW = Math.Max(S(92), rx - S(18));
                            titleLbl.Location = new Point(S(10), S(String.IsNullOrEmpty(subtitle) ? 17 : 11));
                            titleLbl.MaximumSize = new Size(maxTextW, S(24));
                            int textBottom = singleRowH;
                            if (subLbl != null) {
                                subLbl.Location = new Point(S(10), S(34));
                                subLbl.MaximumSize = new Size(maxTextW, 0);
                                int subH = Math.Max(S(20), subLbl.GetPreferredSize(new Size(maxTextW, 0)).Height);
                                textBottom = S(34) + subH + S(10);
                            }
                            int targetRowH = Math.Max(Math.Max(singleRowH, rightControl.Height + S(12)), textBottom);
                            if (row.Height != targetRowH) row.Height = targetRowH;
                            int ry = Math.Max(S(4), (row.Height - rightControl.Height) / 2);
                            rightControl.Location = new Point(rx, ry);
                        }
                    } finally {
                        inPosition = false;
                    }
                };
                row.Resize += delegate { position(); };
                rightControl.SizeChanged += delegate { position(); };
                position();
            } else if (subLbl != null) {
                bool inTextPosition = false;
                Action positionText = delegate {
                    if (inTextPosition) return;
                    int cw = row.ClientSize.Width;
                    if (cw < S(120)) return;
                    if (row.Parent == null && cw <= S(220)) return;
                    inTextPosition = true;
                    try {
                        int maxW = Math.Max(S(92), cw - S(20));
                        titleLbl.MaximumSize = new Size(maxW, S(24));
                        subLbl.Location = new Point(S(10), S(34));
                        subLbl.MaximumSize = new Size(maxW, 0);
                        int subH = Math.Max(S(20), subLbl.GetPreferredSize(new Size(maxW, 0)).Height);
                        int targetRowH = Math.Max(singleRowH, S(34) + subH + S(10));
                        if (row.Height != targetRowH) row.Height = targetRowH;
                    } finally {
                        inTextPosition = false;
                    }
                };
                row.Resize += delegate { positionText(); };
                positionText();
            }
            wireRowHover(row);
            return row;
        }

        Control CreateSegmentedChoices(string[] labels, int selectedIndex, Action<int> onSelect, string[] icons = null) {
            return new ControlCenterSegments(labels, selectedIndex, onSelect, palette, subFont, subBoldFont, uiScale, icons);
        }

        ControlCenterButton CreateActionButton(string text, EventHandler onClick, bool danger = false, bool primary = false, string symbolName = null) {
            var variant = danger ? ControlCenterButtonVariant.Danger : primary ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary;
            var btn = new ControlCenterButton(text, palette, dark, subFont, variant, symbolName, uiScale);
            btn.Click += onClick;
            return btn;
        }

        static void EnsureSettingsSubObjects(AudioBindings pref) {
            if (pref == null) return;
            if (pref.DesktopWidget == null) pref.DesktopWidget = new DesktopWidgetSettings();
            if (pref.TaskbarOverlay == null) pref.TaskbarOverlay = new TaskbarOverlaySettings();
            if (pref.LowBatterySoundAlert == null) pref.LowBatterySoundAlert = new LowBatterySoundAlertSettings();
            if (pref.GamepadVibrationAlert == null) pref.GamepadVibrationAlert = new GamepadVibrationAlertSettings();
            if (pref.WebhookAlert == null) pref.WebhookAlert = new WebhookAlertSettings();
            if (pref.SceneAutomation == null) pref.SceneAutomation = new SceneAutomationSettings();
        }

        bool UpdatePreference(Action<AudioBindings> mutate, bool refreshAudio = false, bool refreshTheme = false) {
            var pref = DeviceSettings.Current;
            EnsureSettingsSubObjects(pref);
            mutate(pref);
            try {
                owner.SavePreferences(pref);
                owner.ConfigurationChanged(refreshAudio);
                if (refreshTheme) RefreshTheme();
                else RebuildCurrentPage();
                return true;
            } catch (Exception ex) {
                ShowNotice("设置未保存：" + ex.Message);
                return false;
            }
        }

        // Flicker-free in-place update for controls that do not add/remove page rows.
        void UpdatePreferenceInPlace(Action<AudioBindings> mutate, Action afterSave = null) {
            var pref = DeviceSettings.Current;
            EnsureSettingsSubObjects(pref);
            mutate(pref);
            try {
                bool prevRebuilding = rebuilding;
                rebuilding = true;
                try {
                    owner.SavePreferences(pref);
                    owner.ConfigurationChanged(false);
                } finally {
                    rebuilding = prevRebuilding;
                }
                lastDataSignature = ComputeDataSignature();
                if (afterSave != null) afterSave();
            } catch (Exception ex) {
                ShowNotice("设置未保存：" + ex.Message);
                RebuildCurrentPage();
            } finally {
                FlushPendingDpiScale();
            }
        }


        protected override void Dispose(bool disposing) {
            if (disposing) {
                closing = true;
                CancelCardImageScan();
                ClearMicaBackdrop();
                globalSearchExpanded = false;
                inSizeMove = false;
                CloseInlineDpiPopup();
                EnsureSearchOutsideFilter(false);
                if (searchMotionHandle != null) { SharedMotionDriver.Unsubscribe(searchMotionHandle); searchMotionHandle = null; }
                if (pageMotionHandle != null) { SharedMotionDriver.Unsubscribe(pageMotionHandle); pageMotionHandle = null; }
                StopHotkeyCapture(false);
                noticeTimer.Stop();
                noticeTimer.Dispose();
                ClearPickerMenu();
                pickerMenu.Dispose();
                skinStateTimer.Stop();
                skinStateTimer.Dispose();
                deferredRefreshTimer.Stop();
                deferredRefreshTimer.Dispose();
                installTip.Dispose();
                if (globalSearchDropdown != null && !globalSearchDropdown.IsDisposed && globalSearchDropdown.Region != null) {
                    Region rgn = globalSearchDropdown.Region;
                    globalSearchDropdown.Region = null;
                    rgn.Dispose();
                }
                if (supportAssets != null) { supportAssets.Dispose(); supportAssets = null; }
            }
            try {
                base.Dispose(disposing);
            } finally {
                if (disposing) {
                    if (titleFont != null) { titleFont.Dispose(); titleFont = null; }
                    if (headingFont != null) { headingFont.Dispose(); headingFont = null; }
                    if (bodyFont != null) { bodyFont.Dispose(); bodyFont = null; }
                    if (subFont != null) { subFont.Dispose(); subFont = null; }
                    if (boldFont != null) { boldFont.Dispose(); boldFont = null; }
                    if (subBoldFont != null) { subBoldFont.Dispose(); subBoldFont = null; }
                    if (ownsWindowIcon && !windowIconDisposed && windowIcon != null) { windowIconDisposed = true; windowIcon.Dispose(); }
                }
            }
        }
    }
}
