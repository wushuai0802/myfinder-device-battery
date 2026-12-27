using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // 7-day / 30-day battery health & charging insight report dialog.
    internal sealed class BatteryHealthReportDialog : ThemedDialog {
        readonly ThemePalette palette;
        readonly bool dark;
        readonly Font dlgBtnFont;
        readonly Font headFont;
        readonly IList<DeviceHealthInput> inputs;
        readonly BatteryHistoryStore history;
        readonly BatteryDailySummaryStore dailyStore;

        readonly TableLayoutPanel root;
        readonly Panel topBar;
        readonly Action layoutTopBar;
        readonly Panel kpiStrip;
        readonly Panel listHost;
        readonly ControlCenterButton btn7d;
        readonly ControlCenterButton btn30d;
        readonly Label headLbl;
        Font scaledBtnFont;
        Font scaledHeadFont;
        float appliedScale = 1f;
        int windowDays = 7;
        BatteryHealthReport currentReport;

        internal BatteryHealthReportDialog(
            ThemePalette palette,
            bool dark,
            IList<DeviceHealthInput> inputs,
            BatteryHistoryStore history,
            BatteryDailySummaryStore dailyStore)
            : base(dark) {
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.dlgBtnFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            this.headFont = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold, GraphicsUnit.Point);
            this.inputs = inputs ?? new List<DeviceHealthInput>();
            this.history = history;
            this.dailyStore = dailyStore;

            Text = BatteryEstimate.ReportTitle;
            Name = "BatteryHealthReportDialog";
            ClientSize = new Size(760, 560);
            BackColor = this.palette.WindowBackground;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;

            HandleCreated += delegate { ThemedTitleBar.Apply(Handle, Theme, this.palette.WindowBackground); };

            root = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                Padding = new Padding(20, 16, 20, 14),
                BackColor = this.palette.WindowBackground
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 90f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            topBar = new Panel { Dock = DockStyle.Fill, Height = 40, BackColor = this.palette.WindowBackground, Margin = new Padding(0, 0, 0, 10) };
            headLbl = Caption("对比各外设周期耗电、充电频次与异常掉电提示", false, false);
            headLbl.Name = "HealthReportHeaderLabel";
            headLbl.BackColor = this.palette.WindowBackground;
            headLbl.ForeColor = this.palette.Foreground;
            headLbl.Font = headFont;
            headLbl.AutoEllipsis = true;
            btn7d = new ControlCenterButton("近 7 天", this.palette, dark, dlgBtnFont, ControlCenterButtonVariant.Primary, null, 1f);
            btn30d = new ControlCenterButton("近 30 天", this.palette, dark, dlgBtnFont, ControlCenterButtonVariant.Secondary, null, 1f);
            btn7d.Click += delegate { windowDays = 7; RefreshReport(); };
            btn30d.Click += delegate { windowDays = 30; RefreshReport(); };
            topBar.Controls.Add(headLbl);
            topBar.Controls.Add(btn7d);
            topBar.Controls.Add(btn30d);
            layoutTopBar = delegate {
                int cw = topBar.ClientSize.Width;
                int ch = topBar.ClientSize.Height;
                if (cw <= 0) return;
                float sc = EffectiveScale();
                int gap = Math.Max(4, (int)Math.Round(6f * sc));
                btn30d.Location = new Point(Math.Max(0, cw - btn30d.Width), Math.Max(0, (ch - btn30d.Height) / 2));
                btn7d.Location = new Point(Math.Max(0, btn30d.Left - btn7d.Width - gap), Math.Max(0, (ch - btn7d.Height) / 2));
                int maxHeadW = Math.Max(40, btn7d.Left - Math.Max(8, (int)Math.Round(12f * sc)));
                headLbl.MaximumSize = new Size(maxHeadW, ch);
                headLbl.Size = new Size(Math.Min(maxHeadW, headLbl.GetPreferredSize(new Size(maxHeadW, 0)).Width), Math.Min(ch, headLbl.PreferredHeight));
                headLbl.Location = new Point(0, Math.Max(0, (ch - headLbl.Height) / 2));
            };
            topBar.Resize += delegate { layoutTopBar(); };
            layoutTopBar();
            root.Controls.Add(topBar, 0, 0);

            kpiStrip = new Panel { Dock = DockStyle.Fill, BackColor = this.palette.WindowBackground, Margin = new Padding(0, 0, 0, 10) };
            root.Controls.Add(kpiStrip, 0, 1);

            listHost = new Panel {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = this.palette.WindowBackground,
                Padding = new Padding(0, 0, 6, 0),
                Margin = new Padding(0, 0, 0, 10)
            };
            root.Controls.Add(listHost, 0, 2);

            var foot = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = this.palette.WindowBackground,
                Margin = Padding.Empty
            };
            var closeBtn = new ThemedButton(Theme) { Text = "关闭", DialogResult = DialogResult.Cancel, AutoSize = true };
            var copyBtn = new ThemedButton(Theme, ThemedButtonKind.Primary) { Name = "CopyHealthReportButton", Text = "复制文字报告", AutoSize = true };
            copyBtn.Click += delegate {
                string txt = BatteryHealthAnalyzer.FormatTextSummary(currentReport);
                ControlCenterTokens.SafeCopyToClipboard(txt);
                ThemedMessage.Show(this, Localization.T("health.copy_ok_title", "复制成功"), Localization.Format("health.copy_ok_body", "已复制{0}到剪贴板。", BatteryEstimate.ReportTitle), MessageBoxButtons.OK);
            };
            foot.Controls.Add(closeBtn);
            foot.Controls.Add(copyBtn);
            root.Controls.Add(foot, 0, 3);

            CancelButton = closeBtn;
            Controls.Add(root);
            RefreshReport();
        }

        float scaledFontScale;

        float EffectiveScale() {
            return Math.Max(ControlCenterTokens.ScaleFor(this, 1f), appliedScale);
        }

        void ApplyScaledMetrics() {
            if (root == null || topBar == null || IsDisposed) return;
            float sc = EffectiveScale();
            root.RowStyles[1].Height = (float)Math.Ceiling(90f * sc);
            topBar.Height = (int)Math.Ceiling(40f * sc);

            // WinForms ignores an equal font, so replacing one at the same scale would leave
            // the controls holding the disposed instance.
            Font oldBtnFont = null, oldHeadFont = null;
            if (Math.Abs(sc - 1f) > 0.02f && Math.Abs(sc - scaledFontScale) > 0.001f) {
                oldBtnFont = scaledBtnFont;
                oldHeadFont = scaledHeadFont;
                scaledBtnFont = new Font("Microsoft YaHei UI", 9.5f * 96f / 72f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
                scaledHeadFont = new Font("Microsoft YaHei UI", 10f * 96f / 72f * sc, FontStyle.Bold, GraphicsUnit.Pixel);
                scaledFontScale = sc;
                headLbl.Font = scaledHeadFont;
            }
            Font btnFont = Math.Abs(sc - 1f) > 0.02f ? scaledBtnFont : dlgBtnFont;
            ResizePeriodButton(btn7d, btnFont, sc);
            ResizePeriodButton(btn30d, btnFont, sc);
            if (oldBtnFont != null) oldBtnFont.Dispose();
            if (oldHeadFont != null) oldHeadFont.Dispose();
            if (layoutTopBar != null) layoutTopBar();
        }

        static void ResizePeriodButton(ControlCenterButton btn, Font font, float sc) {
            if (btn == null || btn.IsDisposed) return;
            btn.SetFontAndScale(font, sc);
            var measured = TextRenderer.MeasureText(btn.Text, font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            btn.Size = new Size(
                Math.Max(ControlCenterTokens.Px(68, sc), measured.Width + ControlCenterTokens.Px(24, sc)),
                ControlCenterTokens.Px(ControlCenterTokens.ButtonHeight, sc));
        }

        protected override void ScaleControl(SizeF factor, BoundsSpecified specified) {
            base.ScaleControl(factor, specified);
            if (factor.Height > 0f && !Single.IsNaN(factor.Height) && !Single.IsInfinity(factor.Height) && Math.Abs(factor.Height - 1f) >= 0.001f) {
                appliedScale = Math.Max(1f, Math.Min(5f, appliedScale * factor.Height));
            }
            if (root != null && !IsDisposed) {
                ApplyScaledMetrics();
                RefreshReport();
            }
        }

        // Children are scaled after ScaleControl returns, which would scale the metrics above twice.
        protected override void OnDpiScaled(float scale) {
            base.OnDpiScaled(scale);
            if (root == null || IsDisposed) return;
            ApplyScaledMetrics();
            RefreshReport();
        }

        void RefreshReport() {
            float sc = EffectiveScale();
            btn7d.SetVariant(windowDays == 7 ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary);
            btn30d.SetVariant(windowDays == 30 ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary);
            currentReport = BatteryHealthAnalyzer.Analyze(inputs, history, dailyStore, DateTime.UtcNow, windowDays);

            kpiStrip.Controls.Clear();
            var kpiGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = palette.WindowBackground };
            kpiGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            for (int c = 0; c < 4; c++) kpiGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
            kpiGrid.Controls.Add(MakeKpiTile("统计外设", currentReport.Devices.Count + " 台", palette.Accent), 0, 0);
            kpiGrid.Controls.Add(MakeKpiTile("周期充电", currentReport.TotalChargeCount + " 次", ThemePalette.LevelColor(90, dark)), 1, 0);
            kpiGrid.Controls.Add(MakeKpiTile("续航冠军", String.IsNullOrEmpty(currentReport.LongestLastingDevice) ? "积累中" : currentReport.LongestLastingDevice, palette.Foreground), 2, 0);
            kpiGrid.Controls.Add(MakeKpiTile("异常提醒", currentReport.AnomalyCount + " 项", currentReport.AnomalyCount > 0 ? ThemePalette.LevelColor(10, dark) : ThemePalette.LevelColor(90, dark)), 3, 0);
            kpiStrip.Controls.Add(kpiGrid);

            listHost.SuspendLayout();
            listHost.Controls.Clear();
            if (currentReport.Devices.Count == 0) {
                var emptyLbl = Caption("暂无无线外设读数，连接外设并持续使用后即可生成统计。", false, true);
                emptyLbl.AutoSize = false;
                emptyLbl.BackColor = palette.WindowBackground;
                emptyLbl.ForeColor = ControlCenterTokens.SecondaryText(palette, dark);
                emptyLbl.Dock = DockStyle.Top;
                emptyLbl.Height = (int)Math.Ceiling(60f * sc);
                emptyLbl.TextAlign = ContentAlignment.MiddleCenter;
                if (!DeviceSettings.Current.RememberReadings) {
                    var tipLbl = Caption(Localization.T("battery_report.remember_tip", "想在重启后继续累积历史？可在「设置」中开启「跨重启保留读数」。"), false, true);
                    tipLbl.Name = "HealthReportRememberTip";
                    tipLbl.AutoSize = false;
                    tipLbl.BackColor = palette.WindowBackground;
                    tipLbl.ForeColor = ControlCenterTokens.SecondaryText(palette, dark);
                    tipLbl.Dock = DockStyle.Top;
                    tipLbl.Height = (int)Math.Ceiling(28f * sc);
                    tipLbl.TextAlign = ContentAlignment.MiddleCenter;
                    listHost.Controls.Add(tipLbl);
                }
                listHost.Controls.Add(emptyLbl);
            } else {
                for (int i = currentReport.Devices.Count - 1; i >= 0; i--) {
                    var row = MakeDeviceRow(currentReport.Devices[i]);
                    listHost.Controls.Add(row);
                    var sp = new Panel { Dock = DockStyle.Top, Height = (int)Math.Ceiling(8f * sc), BackColor = palette.WindowBackground };
                    listHost.Controls.Add(sp);
                }
            }
            listHost.ResumeLayout(true);
        }

        Control MakeKpiTile(string title, string val, Color valueColor) {
            var p = new BufferedPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, (int)Math.Ceiling(8f * EffectiveScale()), 0), BackColor = palette.Card };
            p.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                float sc = Math.Max(ControlCenterTokens.ScaleFor(p, 1f), appliedScale);
                var st = g.Save();
                g.ScaleTransform(sc, sc);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.Default;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    float lw = p.Width / sc, lh = p.Height / sc;
                    if (lw <= 8f || lh <= 8f) return;
                    var r = new RectangleF(1f, 1f, Math.Max(4f, lw - 2f), Math.Max(4f, lh - 2f));
                    CompactRenderer.Fill(g, r, palette.Card, 10f);
                    using (var path = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 10f))
                    using (var pen = new Pen(VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(dark ? 115 : 85, palette.Border), 1f)) g.DrawPath(pen, path);
                    using (CompactRenderer.BeginControlTextSurface(g)) {
                        Color sec = ControlCenterTokens.SecondaryText(palette, dark);
                        CompactRenderer.DrawLabel(g, title, new RectangleF(12f, 10f, Math.Max(20f, lw - 24f), 18f), 11.5f, false, sec, StringAlignment.Near);
                        CompactRenderer.DrawLabel(g, val, new RectangleF(12f, 32f, Math.Max(20f, lw - 24f), 30f), 18f, true, valueColor, StringAlignment.Near);
                    }
                } finally { g.Restore(st); }
            };
            return p;
        }

        Control MakeDeviceRow(DeviceHealthMetrics m) {
            float initSc = EffectiveScale();
            var card = new BufferedPanel {
                Name = "HealthReportDeviceCard",
                Dock = DockStyle.Top,
                Height = (int)Math.Ceiling(112f * initSc),
                BackColor = palette.Card
            };
            card.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                float sc = Math.Max(ControlCenterTokens.ScaleFor(card, 1f), appliedScale);
                var st = g.Save();
                g.ScaleTransform(sc, sc);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.Default;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    float lw = card.Width / sc, lh = card.Height / sc;
                    if (lw <= 16f || lh <= 16f) return;
                    var r = new RectangleF(1f, 1f, Math.Max(4f, lw - 2f), Math.Max(4f, lh - 2f));
                    CompactRenderer.Fill(g, r, palette.Card, 10f);
                    using (var path = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 10f))
                    using (var pen = new Pen(m.HasAnomaly ? ThemePalette.LevelColor(10, dark) : (VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(dark ? 110 : 85, palette.Border)), m.HasAnomaly ? 1.4f : 1f)) {
                        g.DrawPath(pen, path);
                    }
                    Color gradeCol = m.HasAnomaly
                        ? ThemePalette.LevelColor(10, dark)
                        : (m.HealthGrade == "极佳" ? ThemePalette.LevelColor(95, dark) : (m.HealthGrade == "良好" ? palette.Accent : ControlCenterTokens.SecondaryText(palette, dark)));
                    Color sec = ControlCenterTokens.SecondaryText(palette, dark);

                    string badgeText = m.HealthGrade ?? "积累中";
                    float badgeTextW = CompactRenderer.MeasureSingleLineWidth(g, badgeText, 11f, true);
                    float badgeW = Math.Max(58f, badgeTextW + 20f);
                    var br = new RectangleF(lw - badgeW - 14f, 10f, badgeW, 22f);
                    using (var bp = VisualDesign.RoundRect(br.X, br.Y, br.Width, br.Height, 11f))
                    using (var bg = new SolidBrush(VisualDesign.HighContrast ? palette.Card : Color.FromArgb(dark ? 40 : 24, gradeCol))) {
                        g.FillPath(bg, bp);
                    }
                    if (VisualDesign.HighContrast) {
                        using (var bp = VisualDesign.RoundRect(br.X, br.Y, br.Width, br.Height, 11f))
                        using (var pen = new Pen(palette.Foreground, 1f)) g.DrawPath(pen, bp);
                    }

                    // 右侧近 7 天迷你日耗电柱图
                    float miniW = 112f;
                    float contentRight = lw - miniW - 28f;
                    float miniX = lw - miniW - 14f;
                    float miniBottom = 78f;
                    float miniMaxH = 34f;
                    int[] drops = m.RecentDailyDrops ?? new int[7];
                    int maxDrop = 10;
                    for (int di = 0; di < drops.Length; di++) if (drops[di] > maxDrop) maxDrop = drops[di];
                    float slotW = miniW / 7f;
                    float barColW = Math.Max(6f, slotW - 5f);
                    for (int di = 0; di < 7 && di < drops.Length; di++) {
                        int val = Math.Max(0, drops[di]);
                        float bx = miniX + di * slotW + 2f;
                        // 背景底槽
                        CompactRenderer.Fill(g, new RectangleF(bx, miniBottom - miniMaxH, barColW, miniMaxH), Color.FromArgb(dark ? 28 : 18, palette.Border), 2.5f);
                        if (val > 0) {
                            float bh = Math.Max(4f, miniMaxH * val / maxDrop);
                            Color bc = (val == maxDrop && maxDrop > 10) ? gradeCol : Color.FromArgb(dark ? 195 : 185, gradeCol);
                            CompactRenderer.Fill(g, new RectangleF(bx, miniBottom - bh, barColW, bh), bc, 2.5f);
                        }
                    }

                    // 相对日均耗电条 (0-40%/天)
                    float barW = Math.Max(100f, contentRight - 14f);
                    var track = new RectangleF(14f, 62f, barW, 5f);
                    CompactRenderer.Fill(g, track, Color.FromArgb(dark ? 36 : 24, palette.Border), 2.5f);
                    double ratio = m.DailyDrainPercent.HasValue ? Math.Max(0.03, Math.Min(1.0, m.DailyDrainPercent.Value / 40.0)) : 0.0;
                    if (ratio > 0) {
                        CompactRenderer.Fill(g, new RectangleF(14f, 62f, (float)(barW * ratio), 5f), gradeCol, 2.5f);
                    }

                    string fullAgo = m.DaysSinceLastFull.HasValue
                        ? (m.DaysSinceLastFull.Value < 1.0 ? "今天" : m.DaysSinceLastFull.Value.ToString("0.0", CultureInfo.InvariantCulture) + " 天前")
                        : "暂无";
                    using (CompactRenderer.BeginControlTextSurface(g)) {
                        CompactRenderer.DrawLabel(g, m.Name ?? "外设", new RectangleF(14f, 10f, Math.Max(80f, br.Left - 24f), 22f), 13.5f, true, palette.Foreground, StringAlignment.Near);
                        CompactRenderer.DrawLabel(g, badgeText, br, 11f, true, VisualDesign.HighContrast ? palette.Foreground : gradeCol, StringAlignment.Center);

                        string stats = String.Format(CultureInfo.InvariantCulture,
                            "当前 {0} · 日均 {1} · 满电预估 {2} · 充电 {3} 次 · 上次充满 {4}",
                            m.CurrentPercent.HasValue ? m.CurrentPercent.Value + "%" : "—",
                            m.DailyDrainPercent.HasValue ? m.DailyDrainPercent.Value.ToString("0.0") + "%/天" : "积累中",
                            m.EstimatedFullLifeDays.HasValue ? "约 " + m.EstimatedFullLifeDays.Value.ToString("0.0") + " 天" : "—",
                            m.ChargeCount,
                            fullAgo);
                        CompactRenderer.DrawLabel(g, stats, new RectangleF(14f, 36f, Math.Max(40f, contentRight - 14f), 19f), 11.2f, false, sec, StringAlignment.Near);
                        CompactRenderer.DrawLabel(g, m.Tip ?? "", new RectangleF(14f, 73f, Math.Max(40f, contentRight - 14f), 20f), 11.2f, false, sec, StringAlignment.Near);
                        CompactRenderer.DrawLabel(g, "近 7 天耗电", new RectangleF(miniX, miniBottom + 2f, miniW, 15f), 10f, false, sec, StringAlignment.Center);
                    }
                } finally { g.Restore(st); }
            };
            return card;
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                if (scaledBtnFont != null) { scaledBtnFont.Dispose(); scaledBtnFont = null; }
                if (scaledHeadFont != null) { scaledHeadFont.Dispose(); scaledHeadFont = null; }
                if (headFont != null) headFont.Dispose();
                if (dlgBtnFont != null) dlgBtnFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
