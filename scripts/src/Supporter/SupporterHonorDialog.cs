using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // Keyboard-reachable choice tile for the honor dialog: Tab focuses it, arrows move inside its group and
    // Space/Enter picks it (Enter must not fall through to the dialog's default button).
    internal sealed class HonorChoiceTile : BufferedPanel {
        internal Action Choose;
        internal Func<bool> IsChosen;
        internal IList<Panel> Group;
        internal int Columns = 1;

        internal HonorChoiceTile() {
            SetStyle(ControlStyles.Selectable, true);
            TabStop = true;
            AccessibleRole = AccessibleRole.RadioButton;
        }

        internal bool FocusRingVisible { get { return Focused && ShowFocusCues; } }

        protected override bool IsInputKey(Keys keyData) {
            if (keyData == Keys.Enter || keyData == Keys.Space || keyData == Keys.Left || keyData == Keys.Right
                || keyData == Keys.Up || keyData == Keys.Down) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) {
                e.Handled = true;
                if (Choose != null) Choose();
            } else {
                int step = e.KeyCode == Keys.Left ? -1 : e.KeyCode == Keys.Right ? 1
                    : e.KeyCode == Keys.Up ? -Columns : e.KeyCode == Keys.Down ? Columns : 0;
                int index = step == 0 || Group == null ? -1 : Group.IndexOf(this);
                if (index >= 0) {
                    e.Handled = true;
                    Group[((index + step) % Group.Count + Group.Count) % Group.Count].Focus();
                }
            }
            base.OnKeyDown(e);
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override AccessibleObject CreateAccessibilityInstance() { return new ChoiceAccessibleObject(this); }

        sealed class ChoiceAccessibleObject : ControlAccessibleObject {
            readonly HonorChoiceTile tile;
            internal ChoiceAccessibleObject(HonorChoiceTile owner) : base(owner) { tile = owner; }
            public override AccessibleStates State {
                get {
                    return tile.IsChosen != null && tile.IsChosen() ? base.State | AccessibleStates.Checked : base.State;
                }
            }
        }
    }

    // Craft-grade frameless interactive metallic honor card dialog opened when clicking the sidebar Supporter badge.
    // Supports 8 custom vector badge emblems x 5 distinct card finishes (40 combinations) with zero-lag 144Hz morphing,
    // tray popup display-mode switcher (card / compact / off), and preview mode when badge == null.
    internal sealed class SupporterHonorDialog : ThemedDialog {
        const int WM_NCLBUTTONDOWN = 0x00A1;
        const int HTCAPTION = 2;
        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        const int DWMWCP_ROUND = 2;
        const int DWMWA_BORDER_COLOR = 34;

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        sealed class SparkParticle {
            internal float X, Y, Vx, Vy, Size, Life, MaxLife;
            internal Color Tint;
            internal int Shape; // 0 = circle, 1 = 4-point star, 2 = diamond confetti
        }

        static readonly string[] GratitudeNotes = {
            "每一次点击与支持，都在让这座小小电量岛变得更精致。",
            "感谢你成为开源同路人，8 款徽章与 5 套质感卡片已为你常驻。",
            "因为有你的鼓励，MyFinder Device Battery 会持续保持纯净与克制。",
            "点击上方荣誉徽章可重播星芒礼花，也可自由搭配徽章图标与卡片质感。"
        };

        static readonly string[] OpenSourceGratitudeNotes = {
            "PR / 适配 / 皮肤被采纳即可获赠开源徽章，不包含高速直连更新与高档典藏皮肤。", // hygiene:allow-cjk
            "开源共创贡献者 · 感谢共建设备协议 / 桌面皮肤生态（设备适配与皮肤作者同享致谢）。", // hygiene:allow-cjk
            "点击翡翠银卡片可重播星芒礼花；开源荣誉证面向社区 PR、设备协议与皮肤作者免费发放。" // hygiene:allow-cjk
        };

        readonly ThemePalette palette;
        readonly bool dark;
        readonly float uiScale;
        readonly Color canvasBg;
        readonly Color panelSurface;
        readonly SupporterBadgeInfo badge;
        readonly Action<string> onStyleSelected;
        readonly Action<string> onThemeSelected;
        readonly Action<bool> onVisibilityChanged;
        readonly Action<string> onPopupModeSelected;
        readonly Action onReplaceToken;
        readonly Action onOpenSponsorPage;
        readonly Action onOpenVipQqGroup;
        readonly bool isPreviewMode;
        readonly bool isOpenSourceContributorMode;
        readonly string contributorDisplayName;

        readonly TableLayoutPanel root;
        float appliedRowScale = 1f;
        readonly BufferedPanel headerBar;
        readonly BufferedPanel cardSurface;
        readonly Label gratitudeLabel;
        readonly ControlCenterToggle showRailToggle;
        readonly List<Panel> popupModeSegs = new List<Panel>();
        readonly List<Panel> styleTiles = new List<Panel>();
        readonly List<SpringChannel> tileHoverTs = new List<SpringChannel>();
        readonly List<Panel> themeTiles = new List<Panel>();
        readonly List<SpringChannel> themeHoverTs = new List<SpringChannel>();
        readonly List<SparkParticle> particles = new List<SparkParticle>();
        readonly SpringChannel emblemPulse = new SpringChannel(0f, new SpringParams(520f, 0.56f, 0.002f, 0.01f));
        readonly SpringChannel colorMorphT = new SpringChannel(1f, new SpringParams(420f, 0.92f, 0.004f, 0.01f));
        readonly SpringChannel tiltX = new SpringChannel(0f, SpringParams.CardTilt);
        readonly SpringChannel tiltY = new SpringChannel(0f, SpringParams.CardTilt);
        readonly SpringChannel focusGloss = new SpringChannel(0f, SpringParams.CardTilt);
        readonly Random rng = new Random();

        string activeStyle;
        string activeCardTheme;
        string activePopupMode;
        Color prevBgA, prevBgB, prevBgC, prevTone, prevFgMain, prevFgSub;
        bool hasPrevPalette;
        int noteIndex;
        PointF pointerPos = new PointF(-1000f, -1000f);
        bool pointerInside;
        bool isDialogFocused = true;
        float shimmerProgress;
        bool shimmerActive;
        float rippleProgress;
        bool rippleActive;
        object motionHandle;
        bool closeBtnHovered;

        internal string ActiveBadgeStyle { get { return activeStyle; } }
        internal string ActiveCardTheme { get { return activeCardTheme; } }
        internal string ActivePopupMode { get { return activePopupMode; } }
        internal int ActiveParticleCount { get { return particles.Count; } }
        internal bool IsAnimating { get { return motionHandle != null; } }
        internal float CurrentTiltX { get { return tiltX.Value; } }
        internal float CurrentTiltY { get { return tiltY.Value; } }
        internal bool IsDialogFocused { get { return isDialogFocused; } }
        internal bool OpenSourceContributorMode { get { return isOpenSourceContributorMode; } }
        internal string ContributorDisplayName { get { return contributorDisplayName; } }
        internal int EffectiveHoloTierRank { get { return isOpenSourceContributorMode ? SupporterEntitlements.RankFree : VisualTactilePolicy.HonorHoloTierRank(badge, true); } }

        internal static SupporterHonorDialog CreateOpenSourceContributorPreview(
            ThemePalette palette,
            bool dark,
            float uiScale,
            string contributorName = null,
            Action onOpenSponsorPage = null,
            Action onReplaceToken = null) {
            return new SupporterHonorDialog(
                palette,
                dark,
                uiScale,
                null,
                false,
                null,
                null,
                onReplaceToken,
                "aurora",
                null,
                "card",
                null,
                onOpenSponsorPage,
                null,
                true,
                contributorName);
        }

        internal static void ResolveOpenSourceContributorColors(
            bool dark,
            out Color bgA,
            out Color bgB,
            out Color bgC,
            out Color tone,
            out Color fgMain,
            out Color fgSub) {
            if (dark) {
                // 翡翠青 / 极客银深色金属质感（与付费金/极光/黑曜/樱霞/赛博显著区隔）
                bgA = Color.FromArgb(11, 38, 34);
                bgB = Color.FromArgb(18, 52, 49);
                bgC = Color.FromArgb(24, 33, 42);
                tone = Color.FromArgb(52, 211, 153);
                fgMain = Color.FromArgb(236, 253, 245);
                fgSub = Color.FromArgb(186, 230, 218);
            } else {
                // 翡翠青 / 极客银浅色金属质感
                bgA = Color.FromArgb(236, 253, 245);
                bgB = Color.FromArgb(218, 246, 238);
                bgC = Color.FromArgb(224, 234, 244);
                tone = Color.FromArgb(5, 150, 105);
                fgMain = Color.FromArgb(6, 78, 59);
                fgSub = Color.FromArgb(15, 118, 110);
            }
        }

        internal void SimulatePointerHover(float normX, float normY) {
            float nx = Math.Max(-1f, Math.Min(1f, normX));
            float ny = Math.Max(-1f, Math.Min(1f, normY));
            float sc = ControlCenterTokens.ScaleFor(cardSurface, 1f);
            float lw = Math.Max(40f, cardSurface.Width / sc);
            float lh = Math.Max(40f, cardSurface.Height / sc);
            pointerPos = new PointF((nx * 0.5f + 0.5f) * lw, (ny * 0.5f + 0.5f) * lh);
            pointerInside = true;
            UpdateParallaxTiltTarget(nx, ny);
        }

        internal void SimulatePointerLeave() {
            pointerInside = false;
            StopMotionImmediate(false);
            if (!IsDisposed && cardSurface != null && !cardSurface.IsDisposed) cardSurface.Invalidate();
        }

        internal void SimulateFocusLost() {
            isDialogFocused = false;
            pointerInside = false;
            StopMotionImmediate(true);
            if (!IsDisposed && cardSurface != null && !cardSurface.IsDisposed) cardSurface.Invalidate();
        }

        void UpdateParallaxTiltTarget(float nx, float ny) {
            if (!isDialogFocused || !pointerInside || !SharedMotionDriver.MotionEnabled) {
                tiltX.Snap(0f);
                tiltY.Snap(0f);
                focusGloss.Snap(0f);
                return;
            }
            bool anim = IsHandleCreated && Visible;
            tiltX.SetTarget(nx, anim);
            tiltY.SetTarget(ny, anim);
            focusGloss.SetTarget(1f, anim);
            if (!tiltX.Settled || !tiltY.Settled || !focusGloss.Settled) EnsureMotion();
            if (!IsDisposed && cardSurface != null && !cardSurface.IsDisposed) cardSurface.Invalidate();
        }

        void StopMotionImmediate(bool clearCelebration) {
            tiltX.Snap(0f);
            tiltY.Snap(0f);
            focusGloss.Snap(0f);
            if (clearCelebration) {
                particles.Clear();
                emblemPulse.Snap(0f);
                shimmerActive = false;
                rippleActive = false;
            }
            if (motionHandle != null) {
                SharedMotionDriver.Unsubscribe(motionHandle);
                motionHandle = null;
            }
        }

        internal SupporterHonorDialog(
            ThemePalette palette,
            bool dark,
            float uiScale,
            SupporterBadgeInfo badge,
            bool visibleInRail,
            Action<string> onStyleSelected,
            Action<bool> onVisibilityChanged,
            Action onReplaceToken,
            string initialCardTheme = null,
            Action<string> onThemeSelected = null,
            string initialPopupMode = "card",
            Action<string> onPopupModeSelected = null,
            Action onOpenSponsorPage = null,
            Action onOpenVipQqGroup = null,
            bool openSourceContributorMode = false,
            string contributorName = null)
            : base(dark) {
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.uiScale = 1f;
            this.isOpenSourceContributorMode = openSourceContributorMode;
            this.badge = openSourceContributorMode ? null : badge;
            this.isPreviewMode = this.badge == null;
            string cleanContributor = DeviceSettings.CleanBoundedText(contributorName, 24);
            this.contributorDisplayName = !String.IsNullOrEmpty(cleanContributor)
                ? cleanContributor
                : "开源共创贡献者"; // hygiene:allow-cjk
            this.activeStyle = openSourceContributorMode
                ? "star"
                : SupporterBadgeVerifier.NormalizeBadgeStyle(this.badge != null ? this.badge.BadgeStyle : "star");
            if (String.IsNullOrEmpty(this.activeStyle)) this.activeStyle = "star";
            this.activeCardTheme = SupporterBadgeVerifier.EffectiveCardTheme(initialCardTheme, this.badge);
            this.activePopupMode = AudioBindings.NormalizePopupSupporterMode(initialPopupMode);
            this.onStyleSelected = onStyleSelected;
            this.onThemeSelected = onThemeSelected;
            this.onVisibilityChanged = onVisibilityChanged;
            this.onPopupModeSelected = onPopupModeSelected;
            this.onReplaceToken = onReplaceToken;
            this.onOpenSponsorPage = onOpenSponsorPage;
            this.onOpenVipQqGroup = onOpenVipQqGroup;

            canvasBg = VisualDesign.HighContrast ? SystemColors.Window : this.palette.WindowBackground;
            panelSurface = VisualDesign.HighContrast
                ? SystemColors.Window
                : (dark ? ThemePalette.Blend(this.palette.Card, Color.White, 12) : Color.White);

            Text = isOpenSourceContributorMode
                ? "开源共创贡献者荣誉证" // hygiene:allow-cjk
                : (isPreviewMode ? "典藏质感预览" : "支持者荣誉卡片");
            Name = "SupporterHonorDialog";
            ClientSize = new Size(504, 570);
            Padding = new Padding(16, 10, 16, 14);
            BackColor = canvasBg;
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            HandleCreated += delegate {
                ApplyFramelessChrome();
            };

            root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 8, Margin = Padding.Empty, BackColor = canvasBg };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 168)); // collector metallic honor card
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));  // gratitude quote band (>=24px)
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));  // section label ("徽章图标")
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 90));  // 2x4 craft badge style tiles
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));  // section label ("卡片质感")
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));  // 1x5 card finish tiles
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));  // rail visibility toggle + tray popup display mode
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // footer buttons

            // Frameless draggable header bar with circular subtle close button (pinned above DialogContentViewport)
            headerBar = new BufferedPanel {
                Name = "SupporterHonorHeaderBar",
                Dock = DockStyle.Top,
                Height = 32,
                Margin = new Padding(0, 0, 0, 2),
                BackColor = canvasBg,
                Cursor = Cursors.SizeAll
            };
            headerBar.MouseDown += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Left && e.X < headerBar.Width - (int)Math.Round(36 * ControlCenterTokens.ScaleFor(headerBar, 1f))) {
                    ReleaseCapture();
                    SendMessage(Handle, WM_NCLBUTTONDOWN, new IntPtr(HTCAPTION), IntPtr.Zero);
                }
            };
            headerBar.MouseMove += delegate(object sender, MouseEventArgs e) {
                float sc = ControlCenterTokens.ScaleFor(headerBar, 1f);
                float lw = headerBar.Width / sc, lh = headerBar.Height / sc;
                var cr = new RectangleF(lw - 28f, (lh - 26f) / 2f, 26f, 26f);
                bool nextHov = cr.Contains(new PointF(e.X / sc, e.Y / sc));
                if (nextHov != closeBtnHovered) {
                    closeBtnHovered = nextHov;
                    headerBar.Cursor = closeBtnHovered ? NativeCursors.Hand : Cursors.SizeAll;
                    headerBar.Invalidate();
                }
            };
            headerBar.MouseLeave += delegate {
                if (closeBtnHovered) {
                    closeBtnHovered = false;
                    headerBar.Cursor = Cursors.SizeAll;
                    headerBar.Invalidate();
                }
            };
            headerBar.MouseUp += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Left && closeBtnHovered) {
                    Close();
                }
            };
            headerBar.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(canvasBg);
                float sc = ControlCenterTokens.ScaleFor(headerBar, 1f);
                var st = g.Save();
                g.ScaleTransform(sc, sc);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    float lw = headerBar.Width / sc, lh = headerBar.Height / sc;
                    Color accent = HonorAccentColor();
                    if (!VisualDesign.HighContrast && lw > 4f && lh > 4f) {
                        using (var hGlow = new LinearGradientBrush(new RectangleF(0f, 0f, lw, lh),
                            Color.FromArgb(dark ? 42 : 24, accent), canvasBg, 90f)) {
                            g.FillRectangle(hGlow, 0f, 0f, lw, lh);
                        }
                    }
                    SupporterBadgeVerifier.DrawBadge(g, isOpenSourceContributorMode ? "opensource" : isPreviewMode ? "star" : activeStyle, new RectangleF(1f, (lh - 18f) / 2f, 18f, 18f), accent, false);
                    using (CompactRenderer.BeginControlTextSurface(g)) {
                        string headerTitle = isOpenSourceContributorMode
                            ? "开源共创贡献者荣誉证" // hygiene:allow-cjk
                            : (isPreviewMode ? "支持者典藏质感预览" : "支持者荣誉卡片");
                        CompactRenderer.DrawLabel(g, headerTitle, new RectangleF(22f, 0f, Math.Max(80f, lw - 60f), lh), 13f, true, this.palette.Foreground, StringAlignment.Near);
                    }
                    var cr = new RectangleF(lw - 28f, (lh - 26f) / 2f, 26f, 26f);
                    Color circleBg = VisualDesign.HighContrast
                        ? (closeBtnHovered ? SystemColors.Highlight : SystemColors.Window)
                        : Color.FromArgb(closeBtnHovered ? (dark ? 48 : 30) : (dark ? 22 : 12), this.palette.Foreground);
                    using (var cb = new SolidBrush(circleBg)) g.FillEllipse(cb, cr);
                    if (VisualDesign.HighContrast) {
                        using (var cp = new Pen(SystemColors.WindowText, 1f)) g.DrawEllipse(cp, cr);
                    }
                    Color xCol = VisualDesign.HighContrast && closeBtnHovered ? SystemColors.HighlightText : (closeBtnHovered ? this.palette.Foreground : this.palette.Muted);
                    using (var xp = new Pen(xCol, 1.5f) { StartCap = LineCap.Round }) {
                        float cx = cr.X + cr.Width / 2f, cy = cr.Y + cr.Height / 2f;
                        g.DrawLine(xp, cx - 4f, cy - 4f, cx + 4f, cy + 4f);
                        g.DrawLine(xp, cx + 4f, cy - 4f, cx - 4f, cy + 4f);
                    }
                } finally { g.Restore(st); }
            };

            cardSurface = new BufferedPanel {
                Name = "SupporterHonorCardSurface",
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 2, 0, 4),
                Cursor = NativeCursors.Hand,
                BackColor = canvasBg
            };
            cardSurface.Paint += delegate(object sender, PaintEventArgs e) { PaintHonorCard(e.Graphics); };
            cardSurface.MouseMove += delegate(object sender, MouseEventArgs e) {
                float sc = ControlCenterTokens.ScaleFor(cardSurface, 1f);
                float lw = Math.Max(1f, cardSurface.Width / sc);
                float lh = Math.Max(1f, cardSurface.Height / sc);
                pointerPos = new PointF(e.X / sc, e.Y / sc);
                pointerInside = true;
                float nx = Math.Max(-1f, Math.Min(1f, (pointerPos.X / lw - 0.5f) * 2f));
                float ny = Math.Max(-1f, Math.Min(1f, (pointerPos.Y / lh - 0.5f) * 2f));
                UpdateParallaxTiltTarget(nx, ny);
            };
            cardSurface.MouseLeave += delegate {
                // 21-diffuse-pass guardrail: leaving card immediately halts parallax timer (0% idle CPU)
                SimulatePointerLeave();
            };
            cardSurface.MouseUp += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Left) {
                    float sc = ControlCenterTokens.ScaleFor(cardSurface, 1f);
                    TriggerCardCelebration(new PointF(e.X / sc, e.Y / sc));
                }
            };

            string initialGratitude = isOpenSourceContributorMode ? OpenSourceGratitudeNotes[0] : GratitudeNotes[0];
            gratitudeLabel = Caption("“" + initialGratitude + "”", false, true);
            gratitudeLabel.Name = "SupporterGratitudeLabel";
            gratitudeLabel.AutoSize = false;
            gratitudeLabel.AutoEllipsis = true;
            gratitudeLabel.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            gratitudeLabel.BackColor = canvasBg;
            gratitudeLabel.Dock = DockStyle.Fill;
            gratitudeLabel.TextAlign = ContentAlignment.MiddleCenter;
            gratitudeLabel.Margin = new Padding(8, 2, 8, 2);

            var sectionLbl = Caption("徽章图标（8 款）", false, false, false);
            sectionLbl.BackColor = canvasBg;
            sectionLbl.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            sectionLbl.Dock = DockStyle.Fill;
            sectionLbl.TextAlign = ContentAlignment.BottomLeft;
            sectionLbl.Margin = new Padding(2, 0, 2, 2);

            // 2x4 badge style switcher with circular soft-tint icon pedestals & safe top clearance for liftY
            var stylesRow = new TableLayoutPanel {
                Name = "SupporterStyleSwitcherRow",
                Dock = DockStyle.Fill,
                ColumnCount = 4,
                RowCount = 2,
                Margin = new Padding(0, 0, 0, 6),
                BackColor = canvasBg
            };
            for (int c = 0; c < 4; c++) stylesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
            stylesRow.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            stylesRow.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));

            string[] styleCodes = SupporterBadgeVerifier.AllStyles;
            for (int i = 0; i < styleCodes.Length; i++) {
                string code = styleCodes[i];
                string label = SupporterBadgeVerifier.ShortNameForStyle(code);
                var hovCh = new SpringChannel(0f, new SpringParams(440f, 0.90f, 0.004f, 0.01f));
                tileHoverTs.Add(hovCh);
                int tileIdx = i;
                int col = i % 4;
                int rowIdx = i / 4;
                var tile = new HonorChoiceTile {
                    Name = "SupporterStyleTile-" + code,
                    AccessibleName = "徽章图标：" + label,
                    Choose = delegate { SelectBadgeStyle(code); },
                    IsChosen = delegate { return String.Equals(activeStyle, code, StringComparison.OrdinalIgnoreCase); },
                    Group = styleTiles,
                    Columns = 4,
                    Dock = DockStyle.Fill,
                    Margin = new Padding(col == 0 ? 0 : 3, rowIdx == 0 ? 0 : 2, col == 3 ? 0 : 3, rowIdx == 0 ? 2 : 0),
                    Cursor = NativeCursors.Hand,
                    BackColor = canvasBg
                };
                tile.MouseEnter += delegate {
                    bool anim = SharedMotionDriver.MotionEnabled && tile.IsHandleCreated && tile.Visible;
                    hovCh.SetTarget(1f, anim);
                    if (!hovCh.Settled) EnsureMotion();
                    tile.Invalidate();
                };
                tile.MouseLeave += delegate {
                    bool anim = SharedMotionDriver.MotionEnabled && tile.IsHandleCreated && tile.Visible;
                    hovCh.SetTarget(0f, anim);
                    if (!hovCh.Settled) EnsureMotion();
                    tile.Invalidate();
                };
                tile.MouseUp += delegate(object sender, MouseEventArgs e) {
                    if (e.Button == MouseButtons.Left) SelectBadgeStyle(code);
                };
                tile.Paint += delegate(object sender, PaintEventArgs e) {
                    var g = e.Graphics;
                    g.Clear(canvasBg);
                    float sc = ControlCenterTokens.ScaleFor(tile, 1f);
                    var st = g.Save();
                    g.ScaleTransform(sc, sc);
                    try {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                        using (CompactRenderer.BeginControlTextSurface(g)) {
                            float tw = tile.Width / sc, th = tile.Height / sc;
                            bool sel = String.Equals(activeStyle, code, StringComparison.OrdinalIgnoreCase);
                            float ht = Math.Max(0f, Math.Min(1f, tileHoverTs[tileIdx].Value));
                            Color accent = SupporterBadgeVerifier.AccentColorForStyle(code, dark);
                            float liftY = SharedMotionDriver.MotionEnabled ? (-1.5f * ht) : 0f;
                            // Top margin 3.5f guarantees liftY=-1.5f stays at y>=2.0f with zero border clipping
                            var r = new RectangleF(1.5f, 3.5f + liftY, Math.Max(10f, tw - 3f), Math.Max(10f, th - 6f));
                            if (!VisualDesign.HighContrast && (sel || ht > 0.05f)) {
                                var shadowR = new RectangleF(r.X + 1f, r.Y + 2f, r.Width - 2f, r.Height - 1f);
                                Color shCol = Color.FromArgb((int)Math.Round((dark ? 36 : 16) * (sel ? 1f : ht)), sel ? accent : Color.Black);
                                CompactRenderer.Fill(g, shadowR, shCol, 10f);
                            }
                            Color baseFill = panelSurface;
                            Color hovFill = ThemePalette.Blend(panelSurface, this.palette.Foreground, dark ? 10 : 5);
                            Color fill = sel
                                ? (VisualDesign.HighContrast ? SystemColors.Highlight : ThemePalette.Blend(panelSurface, accent, dark ? 30 : 18))
                                : (VisualDesign.HighContrast ? SystemColors.Window : SharedMotionDriver.LerpColor(baseFill, hovFill, ht));
                            CompactRenderer.Fill(g, r, fill, 10f);
                            Color borderCol = sel
                                ? (VisualDesign.HighContrast ? SystemColors.HighlightText : Color.FromArgb(dark ? 225 : 205, accent))
                                : (VisualDesign.HighContrast ? SystemColors.WindowText : SharedMotionDriver.LerpColor(Color.FromArgb(dark ? 115 : 85, this.palette.Border), Color.FromArgb(dark ? 155 : 130, accent), ht * 0.65f));
                            using (var p = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 10f))
                            using (var pen = new Pen(borderCol, sel ? 1.5f : 1f)) {
                                g.DrawPath(pen, p);
                            }
                            // Horizontal compact layout: soft circular pedestal + crisp Chinese label
                            float pedSz = 26f;
                            float contentW = pedSz + 7f + Math.Min(48f, CompactRenderer.MeasureSingleLineWidth(g, label, 12f, sel));
                            float startX = r.X + Math.Max(8f, (r.Width - contentW) / 2f);
                            var pedRect = new RectangleF(startX, r.Y + (r.Height - pedSz) / 2f, pedSz, pedSz);
                            if (!VisualDesign.HighContrast) {
                                Color pedFill = sel ? Color.FromArgb(dark ? 64 : 42, accent) : Color.FromArgb(dark ? 20 : 12, this.palette.Foreground);
                                using (var pb = new SolidBrush(pedFill)) g.FillEllipse(pb, pedRect);
                            }
                            Color symFg = sel && VisualDesign.HighContrast ? SystemColors.HighlightText : (sel ? accent : this.palette.Foreground);
                            SupporterBadgeVerifier.DrawBadge(g, code, new RectangleF(pedRect.X + 4f, pedRect.Y + 4f, 18f, 18f), symFg, false);
                            CompactRenderer.DrawLabel(g, label, new RectangleF(pedRect.Right + 6f, r.Y, Math.Max(20f, r.Right - pedRect.Right - 10f), r.Height), 12f, sel, sel && VisualDesign.HighContrast ? SystemColors.HighlightText : this.palette.Foreground, StringAlignment.Near);

                            if (sel && !VisualDesign.HighContrast) {
                                float dotSz = 5f;
                                using (var db = new SolidBrush(accent)) g.FillEllipse(db, r.Right - dotSz - 6f, r.Y + 6f, dotSz, dotSz);
                            }
                            if (tile.FocusRingVisible) {
                                CompactRenderer.Outline(g, RectangleF.Inflate(r, -2.5f, -2.5f), VisualDesign.HighContrast ? (sel ? SystemColors.HighlightText : SystemColors.WindowText) : this.palette.Foreground, 1.5f);
                            }
                        }
                    } finally { g.Restore(st); }
                };
                styleTiles.Add(tile);
                stylesRow.Controls.Add(tile, col, rowIdx);
            }

            // 1x5 card finish theme switcher
            var themeLbl = Caption("卡片质感（5 款）", false, false, false);
            themeLbl.BackColor = canvasBg;
            themeLbl.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            themeLbl.Dock = DockStyle.Fill;
            themeLbl.TextAlign = ContentAlignment.BottomLeft;
            themeLbl.Margin = new Padding(2, 0, 2, 2);

            var themesRow = new TableLayoutPanel {
                Name = "SupporterThemeSwitcherRow",
                Dock = DockStyle.Fill,
                ColumnCount = 5,
                RowCount = 1,
                Margin = new Padding(0, 0, 0, 6),
                BackColor = canvasBg
            };
            for (int c = 0; c < 5; c++) themesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20f));
            themesRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            string[] themeCodes = SupporterBadgeVerifier.AllCardThemes;
            for (int i = 0; i < themeCodes.Length; i++) {
                string tCode = themeCodes[i];
                string tLabel = SupporterBadgeVerifier.LabelForCardTheme(tCode);
                var hovCh = new SpringChannel(0f, new SpringParams(440f, 0.90f, 0.004f, 0.01f));
                themeHoverTs.Add(hovCh);
                int tIdx = i;
                var tile = new HonorChoiceTile {
                    Name = "SupporterThemeTile-" + tCode,
                    AccessibleName = "卡片质感：" + tLabel,
                    Choose = delegate { SelectCardTheme(tCode); },
                    IsChosen = delegate { return String.Equals(activeCardTheme, tCode, StringComparison.OrdinalIgnoreCase); },
                    Group = themeTiles,
                    Dock = DockStyle.Fill,
                    Margin = new Padding(i == 0 ? 0 : 2, 0, i == 4 ? 0 : 2, 0),
                    Cursor = NativeCursors.Hand,
                    BackColor = canvasBg
                };
                tile.MouseEnter += delegate {
                    bool anim = SharedMotionDriver.MotionEnabled && tile.IsHandleCreated && tile.Visible;
                    hovCh.SetTarget(1f, anim);
                    if (!hovCh.Settled) EnsureMotion();
                    tile.Invalidate();
                };
                tile.MouseLeave += delegate {
                    bool anim = SharedMotionDriver.MotionEnabled && tile.IsHandleCreated && tile.Visible;
                    hovCh.SetTarget(0f, anim);
                    if (!hovCh.Settled) EnsureMotion();
                    tile.Invalidate();
                };
                tile.MouseUp += delegate(object sender, MouseEventArgs e) {
                    if (e.Button == MouseButtons.Left) SelectCardTheme(tCode);
                };
                tile.Paint += delegate(object sender, PaintEventArgs e) {
                    var g = e.Graphics;
                    g.Clear(canvasBg);
                    float sc = ControlCenterTokens.ScaleFor(tile, 1f);
                    var st = g.Save();
                    g.ScaleTransform(sc, sc);
                    try {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                        float tw = tile.Width / sc, th = tile.Height / sc;
                        bool sel = String.Equals(activeCardTheme, tCode, StringComparison.OrdinalIgnoreCase);
                        float ht = Math.Max(0f, Math.Min(1f, themeHoverTs[tIdx].Value));
                        float liftY = SharedMotionDriver.MotionEnabled ? (-1.2f * ht) : 0f;
                        var r = new RectangleF(1.5f, 3.0f + liftY, Math.Max(10f, tw - 3f), Math.Max(10f, th - 5.5f));
                        Color swA, swB, swC, swTone, swFg, swSub;
                        SupporterBadgeVerifier.ResolveCardThemeColors(tCode, dark, badge, HonorAccentColor(), out swA, out swB, out swC, out swTone, out swFg, out swSub);
                        if (VisualDesign.HighContrast) {
                            CompactRenderer.Fill(g, r, sel ? SystemColors.Highlight : SystemColors.Window, 9f);
                            using (var p = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 9f))
                            using (var pen = new Pen(sel ? SystemColors.HighlightText : SystemColors.WindowText, sel ? 1.6f : 1f)) g.DrawPath(pen, p);
                            using (CompactRenderer.BeginControlTextSurface(g)) {
                                CompactRenderer.DrawLabel(g, tLabel, r, 11f, sel, sel ? SystemColors.HighlightText : SystemColors.WindowText, StringAlignment.Center);
                            }
                        } else {
                            using (var p = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 9f)) {
                                var clip = g.Save();
                                g.SetClip(p, CombineMode.Intersect);
                                using (var grad = new LinearGradientBrush(r, swA, swC, 130f)) {
                                    var cb = new ColorBlend(3);
                                    cb.Colors = new[] { swA, swB, swC };
                                    cb.Positions = new[] { 0f, 0.52f, 1f };
                                    grad.InterpolationColors = cb;
                                    g.FillRectangle(grad, r);
                                }
                                g.Restore(clip);
                                Color borderCol = sel
                                    ? Color.FromArgb(245, swTone)
                                    : SharedMotionDriver.LerpColor(Color.FromArgb(dark ? 110 : 88, swTone), Color.FromArgb(200, swTone), ht);
                                using (var pen = new Pen(borderCol, sel ? 2f : 1f)) g.DrawPath(pen, p);
                            }
                            using (CompactRenderer.BeginControlTextSurface(g)) {
                                CompactRenderer.DrawLabel(g, tLabel, r, 11f, sel, swFg, StringAlignment.Center);
                            }
                        }
                        if (tile.FocusRingVisible) {
                            CompactRenderer.Outline(g, RectangleF.Inflate(r, -2.5f, -2.5f), VisualDesign.HighContrast ? (sel ? SystemColors.HighlightText : SystemColors.WindowText) : swFg, 1.5f);
                        }
                    } finally { g.Restore(st); }
                };
                themeTiles.Add(tile);
                themesRow.Controls.Add(tile, i, 0);
            }

            // Dual-row visibility preferences card (keeps SupporterRailVisibleToggle.Parent.Parent == visRow for test contract)
            var visRow = new Panel { Dock = DockStyle.Fill, BackColor = panelSurface, Margin = new Padding(0, 0, 0, 4), Padding = new Padding(12, 2, 12, 2) };
            visRow.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(canvasBg);
                float sc = ControlCenterTokens.ScaleFor(visRow, 1f);
                var st = g.Save();
                g.ScaleTransform(sc, sc);
                try {
                    float lw = visRow.Width / sc, lh = visRow.Height / sc;
                    var r = new RectangleF(1f, 1f, Math.Max(4f, lw - 2f), Math.Max(4f, lh - 2f));
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    CompactRenderer.Fill(g, r, panelSurface, 10f);
                    Color bCol = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 115 : 88, this.palette.Border);
                    using (var p = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 10f))
                    using (var pen = new Pen(bCol, 1f)) g.DrawPath(pen, p);
                    Color divCol = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 32 : 20, this.palette.Border);
                    using (var dpen = new Pen(divCol, 1f)) g.DrawLine(dpen, 12f, lh / 2f, Math.Max(14f, lw - 12f), lh / 2f);
                } finally { g.Restore(st); }
            };
            string visText = isOpenSourceContributorMode
                ? "PR / 适配 / 皮肤被采纳即可获赠开源徽章，不包含高速直连更新与高档典藏皮肤" // hygiene:allow-cjk
                : (isPreviewMode ? "赞赏激活后可常驻侧栏支持者勋章" : "在左侧导航栏显示支持者勋章");
            var visLbl = Caption(visText, false, false);
            visLbl.BackColor = panelSurface;
            visLbl.Dock = DockStyle.Fill;
            visLbl.TextAlign = ContentAlignment.MiddleLeft;
            visLbl.Margin = Padding.Empty;
            showRailToggle = new ControlCenterToggle(this.palette, dark, this.uiScale) {
                Name = "SupporterRailVisibleToggle",
                Checked = visibleInRail,
                Enabled = !isPreviewMode,
                BackColor = panelSurface,
                Anchor = AnchorStyles.None,
                Margin = Padding.Empty
            };
            showRailToggle.Toggled += delegate {
                if (!isPreviewMode && this.onVisibilityChanged != null) this.onVisibilityChanged(showRailToggle.Checked);
            };
            var popupLbl = Caption("托盘面板展示形态", false, false);
            popupLbl.BackColor = panelSurface;
            popupLbl.Dock = DockStyle.Fill;
            popupLbl.TextAlign = ContentAlignment.MiddleLeft;
            popupLbl.Margin = Padding.Empty;

            var modeGroup = new FlowLayoutPanel {
                Name = "SupporterPopupModeSegments",
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = panelSurface,
                Anchor = AnchorStyles.Right,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            string[] modeCodes = { "card", "compact", "off" };
            string[] modeLabels = { "迷你卡", "轻徽标", "关闭" };
            for (int mi = 0; mi < modeCodes.Length; mi++) {
                string mc = modeCodes[mi];
                string ml = modeLabels[mi];
                Action chooseMode = delegate {
                    if (isPreviewMode || activePopupMode == mc) return;
                    activePopupMode = mc;
                    for (int k = 0; k < popupModeSegs.Count; k++) popupModeSegs[k].Invalidate();
                    if (this.onPopupModeSelected != null) this.onPopupModeSelected(mc);
                };
                var seg = new HonorChoiceTile {
                    Name = "SupporterPopupMode-" + mc,
                    AccessibleName = "托盘面板展示形态：" + ml,
                    Choose = chooseMode,
                    IsChosen = delegate { return activePopupMode == mc; },
                    Group = popupModeSegs,
                    TabStop = !isPreviewMode,
                    Size = new Size(mi == 2 ? 48 : 56, 24),
                    Margin = new Padding(mi == 0 ? 0 : 4, 0, 0, 0),
                    Cursor = isPreviewMode ? Cursors.Default : NativeCursors.Hand,
                    BackColor = panelSurface
                };
                seg.MouseUp += delegate(object sender, MouseEventArgs e) {
                    if (e.Button == MouseButtons.Left) chooseMode();
                };
                seg.Paint += delegate(object sender, PaintEventArgs e) {
                    var g = e.Graphics;
                    g.Clear(panelSurface);
                    float sc = ControlCenterTokens.ScaleFor(seg, 1f);
                    var st = g.Save();
                    g.ScaleTransform(sc, sc);
                    try {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                        float sw = seg.Width / sc, sh = seg.Height / sc;
                        bool sel = String.Equals(activePopupMode, mc, StringComparison.OrdinalIgnoreCase);
                        Color accent = HonorAccentColor();
                        var sr = new RectangleF(0.5f, 0.5f, Math.Max(4f, sw - 1f), Math.Max(4f, sh - 1f));
                        Color fill = sel
                            ? (VisualDesign.HighContrast ? SystemColors.Highlight : Color.FromArgb(dark ? 54 : 30, accent))
                            : (VisualDesign.HighContrast ? SystemColors.Window : Color.FromArgb(dark ? 16 : 10, this.palette.Foreground));
                        CompactRenderer.Fill(g, sr, fill, 6f);
                        Color brd = sel
                            ? (VisualDesign.HighContrast ? SystemColors.HighlightText : Color.FromArgb(dark ? 200 : 165, accent))
                            : Color.FromArgb(dark ? 56 : 36, this.palette.Border);
                        using (var sp = VisualDesign.RoundRect(sr.X, sr.Y, sr.Width, sr.Height, 6f))
                        using (var spen = new Pen(brd, sel ? 1.2f : 1f)) g.DrawPath(spen, sp);
                        using (CompactRenderer.BeginControlTextSurface(g)) {
                            Color tfg = sel ? (VisualDesign.HighContrast ? SystemColors.HighlightText : (dark ? Color.FromArgb(255, 248, 224) : this.palette.Foreground)) : (isPreviewMode ? this.palette.Muted : this.palette.Foreground);
                            CompactRenderer.DrawLabel(g, ml, sr, 11f, sel, tfg, StringAlignment.Center);
                        }
                        if (seg.FocusRingVisible) {
                            CompactRenderer.Outline(g, RectangleF.Inflate(sr, -2f, -2f), VisualDesign.HighContrast ? (sel ? SystemColors.HighlightText : SystemColors.WindowText) : this.palette.Foreground, 1.2f);
                        }
                    } finally { g.Restore(st); }
                };
                popupModeSegs.Add(seg);
                modeGroup.Controls.Add(seg);
            }

            var visLayout = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 2,
                BackColor = panelSurface,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            visLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            visLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            visLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            visLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            visLayout.Controls.Add(visLbl, 0, 0);
            visLayout.Controls.Add(showRailToggle, 1, 0);
            visLayout.Controls.Add(popupLbl, 0, 1);
            visLayout.Controls.Add(modeGroup, 1, 1);
            visRow.Controls.Add(visLayout);

            var buttons = new FlowLayoutPanel {
                AutoSize = true,
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Margin = new Padding(0, 6, 0, 0),
                BackColor = canvasBg
            };
            var closeBtn = new ThemedButton(Theme, isPreviewMode ? ThemedButtonKind.Secondary : ThemedButtonKind.Primary) { Name = "SupporterHonorCloseButton", Text = isPreviewMode ? "关闭" : "完成", DialogResult = DialogResult.OK, AutoSize = true };
            var replaceBtn = new ThemedButton(Theme, isPreviewMode ? ThemedButtonKind.Primary : ThemedButtonKind.Secondary) { Name = "SupporterHonorReplaceTokenButton", Text = isPreviewMode ? "激活感谢码" : "更换感谢码", AutoSize = true };
            replaceBtn.Click += delegate {
                if (this.onReplaceToken != null) {
                    Close();
                    this.onReplaceToken();
                }
            };
            if (isPreviewMode && this.onOpenSponsorPage != null) {
                var sponsorBtn = new ThemedButton(Theme) { Name = "SupporterHonorSponsorPageButton", Text = "去赞赏支持", AutoSize = true };
                sponsorBtn.Click += delegate {
                    Close();
                    this.onOpenSponsorPage();
                };
                buttons.Controls.AddRange(new Control[] { replaceBtn, sponsorBtn, closeBtn });
            } else if (!isPreviewMode && badge != null && this.onOpenVipQqGroup != null) {
                var vipQqBtn = new ThemedButton(Theme) { Name = "SupporterHonorVipQqButton", Text = "VIP QQ 群", AutoSize = true };
                vipQqBtn.Click += delegate {
                    Close();
                    this.onOpenVipQqGroup();
                };
                buttons.Controls.AddRange(new Control[] { closeBtn, vipQqBtn, replaceBtn });
            } else {
                buttons.Controls.AddRange(new Control[] { closeBtn, replaceBtn });
            }

            root.Controls.Add(cardSurface, 0, 0);
            root.Controls.Add(gratitudeLabel, 0, 1);
            root.Controls.Add(sectionLbl, 0, 2);
            root.Controls.Add(stylesRow, 0, 3);
            root.Controls.Add(themeLbl, 0, 4);
            root.Controls.Add(themesRow, 0, 5);
            root.Controls.Add(visRow, 0, 6);
            root.Controls.Add(buttons, 0, 7);
            Controls.Add(root);
            AcceptButton = closeBtn;
            CancelButton = closeBtn;
            // The close button sits below the scrolling viewport: focusing it keeps a small screen at the top
            // instead of jumping down to the first focusable control inside the content.
            ActiveControl = closeBtn;

            Activated += delegate {
                isDialogFocused = true;
            };

            Deactivate += delegate {
                // 21-diffuse-pass guardrail: losing focus immediately halts all timers (0% idle CPU)
                SimulateFocusLost();
            };

            FormClosing += delegate {
                SimulateFocusLost();
            };

            Shown += delegate {
                isDialogFocused = true;
                if (SharedMotionDriver.MotionEnabled) {
                    shimmerProgress = 0f;
                    shimmerActive = true;
                    EnsureMotion();
                }
            };

            Disposed += delegate {
                StopMotionImmediate(true);
            };

            ConfigureLayout(root, buttons, delegate(int width) { return (int)Math.Round(442f * appliedRowScale); }, null, headerBar);
        }

        protected override void ScaleControl(SizeF factor, BoundsSpecified specified) {
            base.ScaleControl(factor, specified);
            // TableLayoutPanel scales its own absolute rows when the children are scaled; only the
            // content height used for fitting is tracked here (scaling the rows too would apply DPI twice).
            if (root != null && factor.Height > 0f && !Single.IsNaN(factor.Height) && !Single.IsInfinity(factor.Height) && Math.Abs(factor.Height - 1f) >= 0.001f) {
                appliedRowScale = Math.Max(1f, Math.Min(5f, appliedRowScale * factor.Height));
            }
        }

        void ApplyFramelessChrome() {
            if (!IsHandleCreated || IsDisposed) return;
            try {
                int roundPref = DWMWCP_ROUND;
                DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref roundPref, sizeof(int));
            } catch (Exception ex) { SafeDiagnostic.Transition("honor_dlg", "dwm_corner:" + ex.GetType().Name); }
            ApplyThemeBorderColor();
            UpdateStaticCornerRegion();
        }

        void ApplyThemeBorderColor() {
            if (!IsHandleCreated || IsDisposed || VisualDesign.HighContrast) return;
            try {
                Color t = HonorAccentColor();
                int colorRef = t.R | (t.G << 8) | (t.B << 16);
                DwmSetWindowAttribute(Handle, DWMWA_BORDER_COLOR, ref colorRef, sizeof(int));
            } catch (Exception ex) { SafeDiagnostic.Transition("honor_dlg", "dwm_border:" + ex.GetType().Name); }
        }

        void UpdateStaticCornerRegion() {
            if (IsDisposed || Disposing || Width < 24 || Height < 24) return;
            float sc = ControlCenterTokens.ScaleFor(this, 1f);
            bool isWin11 = Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= 22000;
            if (isWin11) {
                if (Region != null) { var prev = Region; Region = null; prev.Dispose(); }
                return;
            }
            using (var gp = VisualDesign.RoundRect(0f, 0f, Width, Height, 14f * sc)) {
                var prev = Region;
                Region = new Region(gp);
                if (prev != null) prev.Dispose();
            }
        }

        protected override void OnResize(EventArgs e) {
            base.OnResize(e);
            UpdateStaticCornerRegion();
        }

        protected override void OnPaint(PaintEventArgs e) {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float sc = ControlCenterTokens.ScaleFor(this, 1f);
            var r = new RectangleF(0.75f, 0.75f, Math.Max(4f, ClientSize.Width - 1.5f), Math.Max(4f, ClientSize.Height - 1.5f));
            bool isWin11 = Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= 22000;
            float rad = isWin11 ? 8f * sc : 14f * sc;
            Color accent = HonorAccentColor();
            if (!VisualDesign.HighContrast) {
                using (var topGlow = new LinearGradientBrush(new RectangleF(0f, 0f, ClientSize.Width, 64f * sc),
                    Color.FromArgb(dark ? 36 : 20, accent), Color.Transparent, 90f)) {
                    g.FillRectangle(topGlow, 0f, 0f, ClientSize.Width, 64f * sc);
                }
            }
            using (var gp = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, rad))
            using (var br = new LinearGradientBrush(r,
                VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 165 : 135, accent),
                VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 65 : 45, this.palette.Border), 135f))
            using (var pen = new Pen(br, 1.5f)) {
                g.DrawPath(pen, gp);
            }
        }

        void SnapshotCurrentColors() {
            if (isOpenSourceContributorMode) {
                ResolveOpenSourceContributorColors(dark, out prevBgA, out prevBgB, out prevBgC, out prevTone, out prevFgMain, out prevFgSub);
            } else {
                SupporterBadgeVerifier.ResolveCardThemeColors(activeCardTheme, dark, badge, HonorAccentColor(),
                    out prevBgA, out prevBgB, out prevBgC, out prevTone, out prevFgMain, out prevFgSub);
            }
            hasPrevPalette = true;
        }

        internal void SelectBadgeStyle(string style) {
            string clean = SupporterBadgeVerifier.NormalizeBadgeStyle(style);
            if (String.IsNullOrEmpty(clean) || clean == activeStyle) return;
            SnapshotCurrentColors();
            activeStyle = clean;
            for (int i = 0; i < styleTiles.Count; i++) styleTiles[i].Invalidate();
            bool anim = SharedMotionDriver.MotionEnabled;
            if (anim) { colorMorphT.Snap(0f); colorMorphT.SetTarget(1f, true); }
            else { colorMorphT.Snap(1f); }
            TriggerCardCelebration(new PointF(60f, 94f));
            TactileMicroSoundEngine.TryPlayWithFallback(TactileSoundId.MechLock, TactileSoundId.Click);
            if (headerBar != null && !headerBar.IsDisposed) headerBar.Invalidate();
            if (cardSurface.IsHandleCreated && !cardSurface.IsDisposed) cardSurface.Update();
            if (onStyleSelected != null) onStyleSelected(clean);
        }

        internal void SelectCardTheme(string theme) {
            string clean = SupporterBadgeVerifier.NormalizeCardTheme(theme);
            if (String.IsNullOrEmpty(clean) || clean == activeCardTheme) return;
            SnapshotCurrentColors();
            activeCardTheme = clean;
            for (int i = 0; i < themeTiles.Count; i++) themeTiles[i].Invalidate();
            bool anim = SharedMotionDriver.MotionEnabled;
            if (anim) { colorMorphT.Snap(0f); colorMorphT.SetTarget(1f, true); }
            else { colorMorphT.Snap(1f); }
            TriggerCardCelebration(new PointF(240f, 94f));
            TactileMicroSoundEngine.TryPlayWithFallback(TactileSoundId.MechLock, TactileSoundId.Click);
            ApplyThemeBorderColor();
            if (headerBar != null && !headerBar.IsDisposed) headerBar.Invalidate();
            Invalidate();
            for (int k = 0; k < popupModeSegs.Count; k++) popupModeSegs[k].Invalidate();
            if (cardSurface.IsHandleCreated && !cardSurface.IsDisposed) cardSurface.Update();
            if (onThemeSelected != null) onThemeSelected(clean);
        }

        internal void TriggerCardCelebration(PointF? origin = null) {
            string[] notes = isOpenSourceContributorMode ? OpenSourceGratitudeNotes : GratitudeNotes;
            noteIndex = (noteIndex + 1) % notes.Length;
            gratitudeLabel.Text = "“" + notes[noteIndex] + "”";

            if (!SharedMotionDriver.MotionEnabled) {
                particles.Clear();
                emblemPulse.Snap(0f);
                shimmerActive = false;
                rippleActive = false;
                cardSurface.Invalidate();
                return;
            }

            float scCard = ControlCenterTokens.ScaleFor(cardSurface, 1f);
            PointF pt = origin ?? new PointF((cardSurface.Width / scCard) * 0.18f, (cardSurface.Height / scCard) * 0.50f);
            Color baseTone = HonorAccentColor();
            Color[] paletteCols = dark
                ? new[] {
                    baseTone,
                    Color.FromArgb(255, 248, 214),
                    Color.FromArgb(255, 255, 255),
                    ThemePalette.Blend(baseTone, Color.White, 120)
                }
                : new[] {
                    baseTone,
                    ThemePalette.Blend(baseTone, Color.FromArgb(90, 50, 12), 85),
                    Color.FromArgb(255, 216, 108),
                    Color.FromArgb(255, 250, 236)
                };
            for (int i = 0; i < 18 && particles.Count < 48; i++) {
                double angle = (i / 18.0) * Math.PI * 2.0 + (rng.NextDouble() - 0.5) * 0.30;
                float speed = 56f + (float)rng.NextDouble() * 116f;
                particles.Add(new SparkParticle {
                    X = pt.X,
                    Y = pt.Y,
                    Vx = (float)(Math.Cos(angle) * speed),
                    Vy = (float)(Math.Sin(angle) * speed) - 30f,
                    Size = 2.4f + (float)rng.NextDouble() * 3.8f,
                    Life = 0f,
                    MaxLife = 0.62f + (float)rng.NextDouble() * 0.30f,
                    Tint = paletteCols[i % paletteCols.Length],
                    Shape = i % 3
                });
            }
            emblemPulse.Snap(1f);
            emblemPulse.SetTarget(0f, true);
            shimmerProgress = 0f;
            shimmerActive = true;
            rippleProgress = 0f;
            rippleActive = true;
            TactileMicroSoundEngine.TryPlayWithFallback(TactileSoundId.GlassDrop, TactileSoundId.Click);
            EnsureMotion();
            cardSurface.Invalidate();
        }

        Color HonorAccentColor() {
            if (VisualDesign.HighContrast) return SystemColors.Highlight;
            if (isOpenSourceContributorMode) {
                return dark ? Color.FromArgb(52, 211, 153) : Color.FromArgb(5, 150, 105);
            }
            Color bgA, bgB, bgC, tone, fgMain, fgSub;
            SupporterBadgeVerifier.ResolveCardThemeColors(activeCardTheme, dark, badge, SupporterBadgeVerifier.AccentColorForStyle(activeStyle, dark),
                out bgA, out bgB, out bgC, out tone, out fgMain, out fgSub);
            return tone;
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing || !isDialogFocused) { motionHandle = null; return false; }
                bool alive = emblemPulse.Step(dt) | colorMorphT.Step(dt) | tiltX.Step(dt) | tiltY.Step(dt) | focusGloss.Step(dt);
                for (int i = 0; i < tileHoverTs.Count; i++) {
                    if (tileHoverTs[i].Step(dt)) {
                        alive = true;
                        if (i < styleTiles.Count && !styleTiles[i].IsDisposed) styleTiles[i].Invalidate();
                    }
                }
                for (int i = 0; i < themeHoverTs.Count; i++) {
                    if (themeHoverTs[i].Step(dt)) {
                        alive = true;
                        if (i < themeTiles.Count && !themeTiles[i].IsDisposed) themeTiles[i].Invalidate();
                    }
                }
                float clampedDt = Math.Min(0.05f, Math.Max(0.001f, dt));
                if (shimmerActive) {
                    shimmerProgress += clampedDt / 0.65f;
                    if (shimmerProgress >= 1f) { shimmerProgress = 1f; shimmerActive = false; }
                    else alive = true;
                }
                if (rippleActive) {
                    rippleProgress += clampedDt / 0.56f;
                    if (rippleProgress >= 1f) { rippleProgress = 1f; rippleActive = false; }
                    else alive = true;
                }
                float drag = (float)Math.Pow(0.94, clampedDt * 60.0);
                for (int i = particles.Count - 1; i >= 0; i--) {
                    var p = particles[i];
                    p.Life += dt;
                    if (p.Life >= p.MaxLife) { particles.RemoveAt(i); continue; }
                    p.X += p.Vx * dt;
                    p.Y += p.Vy * dt;
                    p.Vx *= drag;
                    p.Vy = p.Vy * drag + 145f * dt;
                    alive = true;
                }
                cardSurface.Invalidate();
                if (!alive) motionHandle = null;
                return alive;
            });
        }

        void PaintHonorCard(Graphics g) {
            g.Clear(canvasBg);
            float sc = ControlCenterTokens.ScaleFor(cardSurface, 1f);
            var st = g.Save();
            g.ScaleTransform(sc, sc);
            try {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            float w = cardSurface.Width / sc, h = cardSurface.Height / sc;
            if (w < 40f || h < 40f) return;

            var cardRect = new RectangleF(2.5f, 2.5f, w - 5f, h - 7f);
            bool isFounder = badge != null && badge.IsFounder;
            int holoRank = EffectiveHoloTierRank;
            float parX = (isDialogFocused && SharedMotionDriver.MotionEnabled) ? (tiltX.Value * 3.8f) : 0f;
            float parY = (isDialogFocused && SharedMotionDriver.MotionEnabled) ? (tiltY.Value * 2.6f) : 0f;
            float glossLevel = (isDialogFocused && SharedMotionDriver.MotionEnabled) ? Math.Max(0f, Math.Min(1f, focusGloss.Value)) : 0f;
            if (Math.Abs(parX) > 0.01f || Math.Abs(parY) > 0.01f) {
                // 21-diffuse-pass subtle 3D parallax card perspective shift
                g.TranslateTransform(parX * 0.45f, parY * 0.45f);
            }
            string effTheme = isOpenSourceContributorMode ? "oss_emerald" : SupporterBadgeVerifier.EffectiveCardTheme(activeCardTheme, badge);
            bool darkCard = dark || effTheme == "obsidian" || effTheme == "cyber";

            Color bgA, bgB, bgC, tone, fgMain, fgSub;
            if (VisualDesign.HighContrast) {
                bgA = SystemColors.Window;
                bgB = SystemColors.Window;
                bgC = SystemColors.Window;
                tone = SystemColors.Highlight;
                fgMain = SystemColors.WindowText;
                fgSub = SystemColors.WindowText;
            } else {
                if (isOpenSourceContributorMode) {
                    ResolveOpenSourceContributorColors(dark, out bgA, out bgB, out bgC, out tone, out fgMain, out fgSub);
                } else {
                    SupporterBadgeVerifier.ResolveCardThemeColors(activeCardTheme, dark, badge,
                        SupporterBadgeVerifier.AccentColorForStyle(activeStyle, dark),
                        out bgA, out bgB, out bgC, out tone, out fgMain, out fgSub);
                }
                float mt = Math.Max(0f, Math.Min(1f, colorMorphT.Value));
                if (hasPrevPalette && mt < 0.999f) {
                    bgA = SharedMotionDriver.LerpColor(prevBgA, bgA, mt);
                    bgB = SharedMotionDriver.LerpColor(prevBgB, bgB, mt);
                    bgC = SharedMotionDriver.LerpColor(prevBgC, bgC, mt);
                    tone = SharedMotionDriver.LerpColor(prevTone, tone, mt);
                    fgMain = SharedMotionDriver.LerpColor(prevFgMain, fgMain, mt);
                    fgSub = SharedMotionDriver.LerpColor(prevFgSub, fgSub, mt);
                }
            }

            if (!VisualDesign.HighContrast) {
                var shRect = new RectangleF(cardRect.X + 2f, cardRect.Y + 4f, cardRect.Width - 4f, cardRect.Height);
                CompactRenderer.Fill(g, shRect, Color.FromArgb(dark ? 62 : 24, effTheme == "gold" ? Color.FromArgb(90, 58, 8) : Color.Black), 16f);
            }

            using (var clip = VisualDesign.RoundRect(cardRect.X, cardRect.Y, cardRect.Width, cardRect.Height, 15f)) {
                var saved = g.Save();
                g.SetClip(clip, CombineMode.Intersect);
                using (var grad = new LinearGradientBrush(cardRect, bgA, bgC, 132f)) {
                    var cb = new ColorBlend(3);
                    cb.Colors = new[] { bgA, bgB, bgC };
                    cb.Positions = new[] { 0f, 0.52f, 1f };
                    grad.InterpolationColors = cb;
                    g.FillRectangle(grad, cardRect);
                }

                // Finish-specific procedural background texture
                if (!VisualDesign.HighContrast) {
                    if (isOpenSourceContributorMode) {
                        // 翡翠青 / 极客银精密切片网格 + 银色斜切反光带
                        using (var silverPen = new Pen(Color.FromArgb(darkCard ? 20 : 28, 203, 213, 225), 1f)) {
                            for (float x = 20f; x < w; x += 24f) g.DrawLine(silverPen, x, 0f, x, h);
                            for (float y = 20f; y < h; y += 24f) g.DrawLine(silverPen, 0f, y, w, y);
                        }
                        using (var diagPen = new Pen(Color.FromArgb(darkCard ? 28 : 34, 52, 211, 153), 1.1f)) {
                            g.DrawLine(diagPen, w * 0.62f, 0f, w, h * 0.62f);
                            g.DrawLine(diagPen, w * 0.72f, 0f, w, h * 0.44f);
                        }
                        using (var orb = new GraphicsPath()) {
                            orb.AddEllipse(w * 0.56f, -56f, 210f, 185f);
                            using (var pgb = new PathGradientBrush(orb)) {
                                pgb.CenterColor = Color.FromArgb(darkCard ? 58 : 72, 16, 185, 129);
                                pgb.SurroundColors = new[] { Color.Transparent };
                                g.FillPath(pgb, orb);
                            }
                        }
                    } else if (effTheme == "obsidian") {
                        // Subtle carbon-fiber weave grid
                        using (var p1 = new Pen(Color.FromArgb(14, 255, 255, 255), 1f))
                        using (var p2 = new Pen(Color.FromArgb(14, 0, 0, 0), 1f)) {
                            for (float x = -h; x < w + h; x += 10f) {
                                g.DrawLine(p1, x, 0f, x + h, h);
                                g.DrawLine(p2, x, h, x + h, 0f);
                            }
                        }
                    } else if (effTheme == "cyber") {
                        // Neon geometric grid & diagonal beam
                        using (var gridPen = new Pen(Color.FromArgb(24, 56, 189, 248), 1f)) {
                            for (float x = 24f; x < w; x += 28f) g.DrawLine(gridPen, x, 0f, x, h);
                            for (float y = 24f; y < h; y += 28f) g.DrawLine(gridPen, 0f, y, w, y);
                        }
                        using (var beam = new PathGradientBrush(new[] { new PointF(w * 0.85f, 0f), new PointF(w + 20f, h), new PointF(w * 0.45f, h) })) {
                            beam.CenterColor = Color.FromArgb(52, 192, 132, 252);
                            beam.SurroundColors = new[] { Color.Transparent, Color.Transparent, Color.Transparent };
                            g.FillRectangle(beam, cardRect);
                        }
                    } else if (effTheme == "aurora") {
                        using (var orb1 = new GraphicsPath()) {
                            orb1.AddEllipse(w * 0.52f, -68f, 220f, 190f);
                            using (var pgb = new PathGradientBrush(orb1)) {
                                pgb.CenterColor = Color.FromArgb(darkCard ? 54 : 68, 94, 234, 212);
                                pgb.SurroundColors = new[] { Color.Transparent };
                                g.FillPath(pgb, orb1);
                            }
                        }
                        using (var orb2 = new GraphicsPath()) {
                            orb2.AddEllipse(w * 0.65f, 44f, 200f, 180f);
                            using (var pgb = new PathGradientBrush(orb2)) {
                                pgb.CenterColor = Color.FromArgb(darkCard ? 46 : 56, 129, 140, 248);
                                pgb.SurroundColors = new[] { Color.Transparent };
                                g.FillPath(pgb, orb2);
                            }
                        }
                    } else if (effTheme == "sakura") {
                        using (var petB = new SolidBrush(Color.FromArgb(darkCard ? 38 : 66, 255, 255, 255))) {
                            g.FillEllipse(petB, w - 74f, 22f, 8f, 8f);
                            g.FillEllipse(petB, w - 122f, 48f, 5f, 5f);
                            g.FillEllipse(petB, w - 52f, 86f, 6f, 6f);
                        }
                        using (var glow = new GraphicsPath()) {
                            glow.AddEllipse(w * 0.54f, -40f, 210f, 210f);
                            using (var pgb = new PathGradientBrush(glow)) {
                                pgb.CenterColor = Color.FromArgb(darkCard ? 42 : 76, 251, 146, 184);
                                pgb.SurroundColors = new[] { Color.Transparent };
                                g.FillPath(pgb, glow);
                            }
                        }
                    } else {
                        // Brushed gold hairline grain
                        using (var linePen = new Pen(Color.FromArgb(darkCard ? 10 : 16, tone), 1f)) {
                            for (float x = -h; x < w + h; x += 22f) {
                                g.DrawLine(linePen, x, 0f, x + h * 0.68f, h);
                            }
                        }
                    }

                    using (var arcPen = new Pen(Color.FromArgb(darkCard ? 32 : 42, tone), 1.1f)) {
                        g.DrawEllipse(arcPen, w - 118f, -52f, 160f, 160f);
                        g.DrawEllipse(arcPen, w - 88f, -22f, 102f, 102f);
                    }
                    using (var topRim = new Pen(Color.FromArgb(darkCard ? 66 : 165, Color.White), 1.1f)) {
                        g.DrawLine(topRim, cardRect.Left + 18f, cardRect.Top + 1f, cardRect.Right - 18f, cardRect.Top + 1f);
                    }
                    using (var auraPath = new GraphicsPath()) {
                        auraPath.AddEllipse(-32f, h * 0.5f - 90f, 184f, 184f);
                        using (var pgb = new PathGradientBrush(auraPath)) {
                            pgb.CenterColor = Color.FromArgb(darkCard ? 48 : 54, tone);
                            pgb.SurroundColors = new[] { Color.FromArgb(0, tone) };
                            g.FillPath(pgb, auraPath);
                        }
                    }
                    if (pointerInside && isDialogFocused) {
                        float relX = Math.Max(0f, Math.Min(1f, pointerPos.X / Math.Max(1f, w)));
                        float holoX = -60f + relX * (w + 120f) + parX * 6f;
                        var hPts = new[] {
                            new PointF(holoX - 55f, 0f),
                            new PointF(holoX + 35f, 0f),
                            new PointF(holoX - 35f, h),
                            new PointF(holoX - 125f, h)
                        };
                        if (holoRank >= SupporterEntitlements.RankFounder) {
                            // Founder exclusive: 18K obsidian-gold crown holographic specular sweep
                            int gA = (int)Math.Round((darkCard ? 66 : 86) * Math.Max(0.45f, glossLevel));
                            using (var hg = new LinearGradientBrush(new RectangleF(holoX - 125f, 0f, 160f, h),
                                Color.FromArgb(0, 255, 230, 163), Color.FromArgb(gA, 245, 158, 11), 0f)) {
                                var hcb = new ColorBlend(5);
                                hcb.Positions = new[] { 0f, 0.25f, 0.50f, 0.75f, 1f };
                                hcb.Colors = new[] {
                                    Color.FromArgb(0, 255, 230, 163),
                                    Color.FromArgb(gA / 2, 255, 236, 179),
                                    Color.FromArgb(gA, 255, 247, 219),
                                    Color.FromArgb((int)(gA * 0.65f), 245, 158, 11),
                                    Color.FromArgb(0, 217, 119, 6)
                                };
                                hg.InterpolationColors = hcb;
                                g.FillPolygon(hg, hPts);
                            }
                            using (var crownRim = new Pen(Color.FromArgb((int)Math.Round(135 * Math.Max(0.4f, glossLevel)), 255, 224, 130), 1.2f)) {
                                g.DrawLine(crownRim, cardRect.Left + 24f + parX * 2f, cardRect.Top + 1.5f, cardRect.Right - 24f + parX * 2f, cardRect.Top + 1.5f);
                            }
                        } else if (holoRank >= SupporterEntitlements.RankCoffee) {
                            // Coffee tier: silver-gold dual-band holographic sheen
                            int cA = (int)Math.Round((darkCard ? 52 : 72) * Math.Max(0.45f, glossLevel));
                            using (var hg = new LinearGradientBrush(new RectangleF(holoX - 125f, 0f, 160f, h),
                                Color.FromArgb(0, 226, 232, 240), Color.FromArgb(cA, 253, 230, 138), 0f)) {
                                var hcb = new ColorBlend(5);
                                hcb.Positions = new[] { 0f, 0.28f, 0.50f, 0.72f, 1f };
                                hcb.Colors = new[] {
                                    Color.FromArgb(0, 226, 232, 240),
                                    Color.FromArgb(cA / 2, 226, 232, 240),
                                    Color.FromArgb(cA, 255, 255, 255),
                                    Color.FromArgb((int)(cA * 0.65f), 253, 230, 138),
                                    Color.FromArgb(0, 253, 230, 138)
                                };
                                hg.InterpolationColors = hcb;
                                g.FillPolygon(hg, hPts);
                            }
                        } else if (isOpenSourceContributorMode) {
                            // Open-source contributor exclusive: emerald-jade & geek-silver holographic sheen
                            int eA = (int)Math.Round((darkCard ? 54 : 74) * Math.Max(0.45f, glossLevel));
                            using (var hg = new LinearGradientBrush(new RectangleF(holoX - 125f, 0f, 160f, h),
                                Color.FromArgb(0, 167, 243, 208), Color.FromArgb(eA, 226, 232, 240), 0f)) {
                                var hcb = new ColorBlend(5);
                                hcb.Positions = new[] { 0f, 0.28f, 0.50f, 0.72f, 1f };
                                hcb.Colors = new[] {
                                    Color.FromArgb(0, 52, 211, 153),
                                    Color.FromArgb(eA / 2, 167, 243, 208),
                                    Color.FromArgb(eA, 241, 245, 249),
                                    Color.FromArgb((int)(eA * 0.60f), 52, 211, 153),
                                    Color.FromArgb(0, 148, 163, 184)
                                };
                                hg.InterpolationColors = hcb;
                                g.FillPolygon(hg, hPts);
                            }
                        } else {
                            using (var hg = new LinearGradientBrush(new RectangleF(holoX - 125f, 0f, 160f, h),
                                Color.FromArgb(0, 255, 255, 255), Color.FromArgb(darkCard ? 26 : 56, 255, 255, 255), 0f)) {
                                hg.SetBlendTriangularShape(0.5f);
                                g.FillPolygon(hg, hPts);
                            }
                        }
                        using (var spotPath = new GraphicsPath()) {
                            spotPath.AddEllipse(pointerPos.X - 110f, pointerPos.Y - 110f, 220f, 220f);
                            using (var pgb = new PathGradientBrush(spotPath)) {
                                Color spotTint = holoRank >= SupporterEntitlements.RankFounder
                                    ? Color.FromArgb(255, 240, 196)
                                    : (darkCard ? Color.White : ThemePalette.Blend(Color.White, tone, 48));
                                pgb.CenterColor = Color.FromArgb(darkCard ? 46 : 112, spotTint);
                                pgb.SurroundColors = new[] { Color.FromArgb(0, spotTint) };
                                g.FillPath(pgb, spotPath);
                            }
                        }
                    }
                    if (shimmerActive && shimmerProgress > 0f && shimmerProgress < 1f) {
                        float easeT = shimmerProgress < 0.5f
                            ? 4f * shimmerProgress * shimmerProgress * shimmerProgress
                            : 1f - (float)Math.Pow(-2f * shimmerProgress + 2f, 3) / 2f;
                        float bandX = -150f + (w + 300f) * easeT;
                        var pts = new[] {
                            new PointF(bandX, 0f),
                            new PointF(bandX + 94f, 0f),
                            new PointF(bandX + 12f, h),
                            new PointF(bandX - 82f, h)
                        };
                        int coreA = darkCard ? 62 : 102;
                        int shoulderA = (int)Math.Round(coreA * 0.34f);
                        using (var sg = new LinearGradientBrush(new RectangleF(bandX - 82f, 0f, 176f, h),
                            Color.FromArgb(0, 255, 255, 255), Color.FromArgb(coreA, 255, 255, 255), 0f)) {
                            var scb = new ColorBlend(5);
                            scb.Positions = new[] { 0f, 0.28f, 0.50f, 0.72f, 1f };
                            scb.Colors = new[] {
                                Color.FromArgb(0, 255, 255, 255),
                                Color.FromArgb(shoulderA, 255, 255, 255),
                                Color.FromArgb(coreA, 255, 255, 255),
                                Color.FromArgb(shoulderA, 255, 255, 255),
                                Color.FromArgb(0, 255, 255, 255)
                            };
                            sg.InterpolationColors = scb;
                            g.FillPolygon(sg, pts);
                        }
                    }
                }

                // Expanding dual ripple rings around medallion (with parallax depth offset)
                float baseMedCenterX = 58f + parX * 0.9f;
                float baseMedCenterY = cardRect.Y + cardRect.Height * 0.5f - 4f + parY * 0.9f;
                if (rippleActive && rippleProgress > 0f && rippleProgress < 1f && !VisualDesign.HighContrast) {
                    float ease = 1f - (1f - rippleProgress) * (1f - rippleProgress);
                    for (int ri = 0; ri < 2; ri++) {
                        float rr = 34f + (ri == 0 ? 42f : 24f) * ease;
                        int ra = Math.Max(0, (int)Math.Round((ri == 0 ? 112f : 78f) * (1f - ease)));
                        using (var rpen = new Pen(Color.FromArgb(ra, tone), ri == 0 ? 1.8f : 1.1f)) {
                            g.DrawEllipse(rpen, baseMedCenterX - rr, baseMedCenterY - rr, rr * 2f, rr * 2f);
                        }
                    }
                }

                float pulseScale = 1f + Math.Max(-0.06f, Math.Min(0.18f, emblemPulse.Value * 0.14f));
                float medSize = 62f * pulseScale;
                var medRect = new RectangleF(baseMedCenterX - medSize / 2f, baseMedCenterY - medSize / 2f, medSize, medSize);
                var outerRingRect = new RectangleF(medRect.X - 5f, medRect.Y - 5f, medRect.Width + 10f, medRect.Height + 10f);
                if (!VisualDesign.HighContrast) {
                    using (var outerPen = new Pen(Color.FromArgb(darkCard ? 88 : 78, tone), 1.1f)) {
                        g.DrawEllipse(outerPen, outerRingRect);
                    }
                    using (var mg = new LinearGradientBrush(medRect,
                        Color.FromArgb(darkCard ? 118 : 128, tone),
                        Color.FromArgb(darkCard ? 44 : 46, tone), 48f)) {
                        g.FillEllipse(mg, medRect);
                    }
                    var innerGloss = new RectangleF(medRect.X + 4f, medRect.Y + 4f, medRect.Width - 8f, medRect.Height - 8f);
                    using (var ip = new Pen(Color.FromArgb(darkCard ? 54 : 110, Color.White), 0.9f)) {
                        g.DrawEllipse(ip, innerGloss);
                    }
                }
                using (var mp = new Pen(Color.FromArgb(darkCard ? 228 : 210, tone), 1.9f)) {
                    g.DrawEllipse(mp, medRect);
                }
                string sym = (activeStyle == "star" && isFounder) ? "crown" : activeStyle;
                float iconSz = (VisualDesign.HighContrast ? 28f : 58f) * pulseScale;
                SupporterBadgeVerifier.DrawBadge(g, isOpenSourceContributorMode ? "opensource" : sym, new RectangleF(medRect.X + (medRect.Width - iconSz) / 2f, medRect.Y + (medRect.Height - iconSz) / 2f, iconSz, iconSz), VisualDesign.HighContrast ? fgMain : (darkCard ? Color.FromArgb(255, 250, 232) : fgMain), true);

                float tx = 114f;
                float tw = Math.Max(80f, w - tx - 22f);
                string tierText = isOpenSourceContributorMode
                    ? "开源共创贡献者" // hygiene:allow-cjk
                    : (badge != null ? badge.TierLabel : "典藏预览");
                float tierW = Math.Max(60f, Math.Min(176f, CompactRenderer.MeasureSingleLineWidth(g, tierText, 11f, true) + 26f));
                var tierPill = new RectangleF(tx, 20f, tierW, 22f);
                CompactRenderer.Fill(g, tierPill, Color.FromArgb(darkCard ? 56 : 38, tone), 11f);
                using (var tp = VisualDesign.RoundRect(tierPill.X, tierPill.Y, tierPill.Width, tierPill.Height, 11f))
                using (var tpen = new Pen(Color.FromArgb(darkCard ? 152 : 128, tone), 1f)) g.DrawPath(tpen, tp);

                string nick = isOpenSourceContributorMode
                    ? contributorDisplayName
                    : (badge != null ? badge.Nickname : "你的专属昵称");
                string issuedLine = isOpenSourceContributorMode
                    ? "开源共创贡献者 · 感谢共建设备协议 / 桌面皮肤生态" // hygiene:allow-cjk
                    : ((badge != null && !String.IsNullOrEmpty(badge.IssuedDate))
                        ? ("签发日期 · " + badge.IssuedDate)
                        : (isPreviewMode ? "赞赏后解锁 5 款质感与 8 款徽章 · 咖啡支持者起高速直连更新" : "感谢支持开源维护"));

                using (CompactRenderer.BeginControlTextSurface(g)) {
                    if (!VisualDesign.HighContrast) {
                        string stampMark = isOpenSourceContributorMode ? "MYFINDER · OSS CO-CREATOR" : "MYFINDER · HONOR";
                        CompactRenderer.DrawLabel(g, stampMark, new RectangleF(w - 178f, 14f, 158f, 14f), 9f, true, Color.FromArgb(darkCard ? 112 : 100, isOpenSourceContributorMode ? Color.FromArgb(203, 213, 225) : tone), StringAlignment.Far);
                    }
                    CompactRenderer.DrawLabel(g, tierText, tierPill, 11f, true, VisualDesign.HighContrast ? fgMain : (darkCard ? (isOpenSourceContributorMode ? Color.FromArgb(236, 253, 245) : Color.FromArgb(255, 244, 210)) : fgSub), StringAlignment.Center);
                    CompactRenderer.DrawLabel(g, nick, new RectangleF(tx, 46f, tw, 30f), 21f, true, fgMain, StringAlignment.Near);
                    CompactRenderer.DrawLabel(g, issuedLine, new RectangleF(tx, 78f, tw, 18f), 11f, false, fgSub, StringAlignment.Near);

                    var perks = isOpenSourceContributorMode
                        ? new List<string> {
                            "设备协议共创", // hygiene:allow-cjk
                            "皮肤共创致谢", // hygiene:allow-cjk
                            "免费开源徽章" // hygiene:allow-cjk
                        }
                        : new List<string> { "专属侧栏勋章", "典藏皮肤" };
                    if (!isOpenSourceContributorMode && badge != null && badge.CanDirectUpdate) perks.Add("直连更新");
                    else if (!isOpenSourceContributorMode && isPreviewMode) perks.Add("直连更新（咖啡支持者起）");
                    float px = tx;
                    float chipY = Math.Max(104f, cardRect.Bottom - 32f);
                    for (int i = 0; i < perks.Count; i++) {
                        string pk = perks[i];
                        float pw = Math.Max(48f, CompactRenderer.MeasureSingleLineWidth(g, pk, 11f, false) + 26f);
                        if (px + pw > w - 16f) break;
                        var pr = new RectangleF(px, chipY, pw, 22f);
                        CompactRenderer.Fill(g, pr, Color.FromArgb(darkCard ? 42 : 34, VisualDesign.HighContrast ? fgMain : tone), 6.5f);
                        if (!VisualDesign.HighContrast) {
                            using (var pkp = VisualDesign.RoundRect(pr.X, pr.Y, pr.Width, pr.Height, 6.5f))
                            using (var pkpen = new Pen(Color.FromArgb(darkCard ? 88 : 74, tone), 0.9f)) g.DrawPath(pkpen, pkp);
                            using (var dotB = new SolidBrush(Color.FromArgb(darkCard ? 232 : 195, tone))) {
                                g.FillEllipse(dotB, pr.X + 7f, pr.Y + (pr.Height - 4.5f) / 2f, 4.5f, 4.5f);
                            }
                        }
                        var txtR = new RectangleF(pr.X + (VisualDesign.HighContrast ? 4f : 12f), pr.Y, Math.Max(20f, pr.Width - (VisualDesign.HighContrast ? 8f : 16f)), pr.Height);
                        CompactRenderer.DrawLabel(g, pk, txtR, 11f, false, fgSub, StringAlignment.Center);
                        px += pw + 6f;
                    }
                }

                for (int i = 0; i < particles.Count; i++) {
                    var pt = particles[i];
                    float frac = Math.Max(0f, Math.Min(1f, pt.Life / pt.MaxLife));
                    int alpha = Math.Max(0, Math.Min(255, (int)Math.Round(255f * (1f - frac * frac))));
                    Color col = Color.FromArgb(alpha, pt.Tint);
                    if (pt.Shape == 1) {
                        using (var pen = new Pen(col, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                            float s = pt.Size;
                            g.DrawLine(pen, pt.X - s, pt.Y, pt.X + s, pt.Y);
                            g.DrawLine(pen, pt.X, pt.Y - s, pt.X, pt.Y + s);
                        }
                    } else if (pt.Shape == 2) {
                        float s = pt.Size * 0.72f;
                        var dia = new[] {
                            new PointF(pt.X, pt.Y - s),
                            new PointF(pt.X + s * 0.78f, pt.Y),
                            new PointF(pt.X, pt.Y + s),
                            new PointF(pt.X - s * 0.78f, pt.Y)
                        };
                        using (var br = new SolidBrush(col)) g.FillPolygon(br, dia);
                    } else {
                        using (var br = new SolidBrush(col)) {
                            g.FillEllipse(br, pt.X - pt.Size / 2f, pt.Y - pt.Size / 2f, pt.Size, pt.Size);
                        }
                    }
                }

                g.Restore(saved);
                using (var rimGrad = new LinearGradientBrush(cardRect,
                    VisualDesign.HighContrast ? fgMain : Color.FromArgb(darkCard ? 215 : 195, tone),
                    VisualDesign.HighContrast ? fgMain : Color.FromArgb(darkCard ? 128 : 138, isOpenSourceContributorMode ? Color.FromArgb(203, 213, 225) : (effTheme == "cyber" ? Color.FromArgb(192, 132, 252) : tone)), 135f))
                using (var borderPen = new Pen(rimGrad, 1.5f)) {
                    g.DrawPath(borderPen, clip);
                }
            }
            } finally { g.Restore(st); }
        }
    }
}
