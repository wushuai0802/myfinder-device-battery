using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed partial class ControlCenterForm : Form {
        void CopyDiagnosticTextSafely(string text, string successNotice) {
            try {
                if (copyText != null) copyText(text);
                else ControlCenterTokens.SafeCopyToClipboard(text);
                if (!String.IsNullOrEmpty(successNotice)) ShowNotice(successNotice);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "diag_copy_err:" + ex.GetType().Name);
                ShowNotice("复制失败，请稍后再试。");
            }
        }

        void OpenDiagnosticLinkSafely(string url) {
            try {
                if (openLink != null) openLink(url);
                else ControlCenterTokens.SafeOpenWebUrl(url);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "diag_open_link_err:" + ex.GetType().Name);
                ShowNotice("无法打开链接，请稍后再试。");
            }
        }

        // ==================== PAGE 5: DIAGNOSTICS & FEEDBACK ====================
        Control BuildDiagnosticsPage() {
            var root = CreatePageRoot(
                Localization.T("diagnostics.title", "诊断与反馈"),
                Localization.T("diagnostics.subtitle", "查看读取组件运行健康度、提交设备适配请求或追踪回复"));
            var card = CreateCard(new Padding(16, 8, 16, 8));
            card.Dock = DockStyle.Top;

            string healthText = !String.IsNullOrEmpty(owner.GenericError) ? owner.GenericError :
                !String.IsNullOrEmpty(owner.GenericHealthSummary) ? owner.GenericHealthSummary :
                owner.GenericReady ? "读取组件运行正常" : "读取组件初始化中";

            var r1 = CreateSettingRow(
                Localization.T("diagnostics.engine.title", "读取组件状态"),
                healthText + " · 型号数据包：" + owner.DevicePackDiagnostic,
                CreateActionButton(Localization.T("diagnostics.engine.refresh_btn", "重新刷新"), delegate {
                    owner.RefreshBattery(true);
                    ShowNotice("已触发设备与组件刷新");
                }, false, false, "refresh"), false);

            var pref = DeviceSettings.Current;
            Control rTaskbar = null;
            if (pref != null && pref.TaskbarOverlay != null && pref.TaskbarOverlay.Enabled) {
                rTaskbar = CreateSettingRow("任务栏浮层状态", owner.TaskbarOverlayShortStatus + " · " + owner.TaskbarOverlayStatusMessage, CreateActionButton("重建浮层", delegate {
                    if (owner.RecreateTaskbarOverlay("manual")) {
                        ShowNotice("已重建任务栏电量浮层");
                        RebuildCurrentPage();
                    } else {
                        ShowNotice("任务栏电量浮层未启用");
                    }
                }, false, false, "refresh"), true);
            }

            var r2 = CreateSettingRow(
                Localization.T("diagnostics.feedback.title", "反馈问题"),
                Localization.T("diagnostics.feedback.desc", "在程序内提交新设备请求或异常，不需要 GitHub 账号"),
                CreateActionButton(Localization.T("diagnostics.feedback.btn", "写反馈"), delegate {
                    owner.OpenFeedbackFromHost(this, false, copyText ?? ControlCenterTokens.SafeCopyToClipboard, openLink ?? ControlCenterTokens.SafeOpenWebUrl);
                }, false, true), true);

            var r3 = CreateSettingRow(
                Localization.T("diagnostics.my_feedback.title", "我的反馈"),
                owner.FeedbackReplies.Store.MenuText,
                CreateActionButton(Localization.T("diagnostics.my_feedback.btn", "查看"), delegate {
                    owner.OpenMyFeedback();
                }), true);

            var copySummaryBtn = CreateActionButton(Localization.T("diagnostics.copy_summary.btn", "复制"), delegate {
                CopyDiagnosticTextSafely(owner.DiagnosticSummary(), "已复制诊断摘要（不含序列号和路径）");
            });
            copySummaryBtn.Name = "CopyDiagnosticsButton";
            var r4 = CreateSettingRow(
                Localization.T("diagnostics.copy_summary.title", "复制诊断摘要"),
                Localization.T("diagnostics.copy_summary.desc", "已自动脱敏，不含设备序列号与本机路径"),
                copySummaryBtn, true);

            var exportBtn = CreateActionButton(
                owner.IsAdaptationExportBusy
                    ? Localization.T("diagnostics.export_evidence.busy", "导出中…")
                    : Localization.T("diagnostics.export_evidence.btn", "导出资料"),
                delegate {
                    owner.ExportAdaptationEvidenceFromHost(this, delegate(string msg) {
                        if (!IsDisposed) ShowNotice(msg);
                    }, ChooseAdaptationExportPath, AdaptationExportRunner);
                });
            exportBtn.Name = "ExportAdaptationEvidenceButton";
            exportBtn.Enabled = !owner.IsAdaptationExportBusy;
            var rExport = CreateSettingRow(
                Localization.T("diagnostics.export_evidence.title", "导出适配资料"),
                Localization.T("diagnostics.export_evidence.desc", "采集外设 HID 接口元数据（脱敏），用于提交未适配设备排障分析"),
                exportBtn, true);
            rExport.Name = "ExportAdaptationEvidenceRow";

            var compatBtn = CreateActionButton(Localization.T("diagnostics.compat.btn", "打开清单"), delegate {
                OpenDiagnosticLinkSafely("https://github.com/wushuai0802/myfinder-device-battery/blob/main/docs/compatibility.md");
            });
            compatBtn.Name = "DiagnosticsCompatButton";
            var r5 = CreateSettingRow(
                Localization.T("diagnostics.compat.title", "查看兼容设备清单"),
                Localization.T("diagnostics.compat.desc", "在浏览器打开项目支持的全部设备与验证等级说明"),
                compatBtn, true);

            card.Controls.Add(r5);
            card.Controls.Add(rExport);
            card.Controls.Add(r4);
            card.Controls.Add(r3);
            card.Controls.Add(r2);
            if (rTaskbar != null) card.Controls.Add(rTaskbar);
            card.Controls.Add(r1);

            var envHeading = CreateSectionHeading(Localization.T("diagnostics.env.heading", "运行环境与开源许可"), 16);
            var envCard = CreateCard(new Padding(16, 8, 16, 8));
            envCard.Dock = DockStyle.Top;
            string envSub = "版本 " + AppRuntime.Version +
                " · 开机启动：" + PopupPages.StartupState() +
                " · 配置：" + (DeviceSettings.UsingDefaults ? "读取失败（使用默认）" : "正常") +
                " · 诊断写入：" + owner.StorageHealthText;
            var verBadge = new ControlCenterBadge(AppRuntime.Version, palette, dark, subFont, ControlCenterBadgeTone.Muted, false, true, uiScale);
            var e1 = CreateSettingRow(Localization.T("diagnostics.env.title", "运行环境"), envSub, verBadge, false);
            e1.Name = "DiagnosticsEnvRow";

            var sourceBtn = CreateActionButton(Localization.T("diagnostics.license.btn", "查看源码"), delegate {
                OpenDiagnosticLinkSafely("https://github.com/wushuai0802/myfinder-device-battery");
            });
            sourceBtn.Name = "DiagnosticsSourceButton";
            var e2 = CreateSettingRow(Localization.T("diagnostics.license.title", "开源许可与源码"), "AGPL-3.0-only · 按现状提供（无担保）· github.com/wushuai0802/myfinder-device-battery", sourceBtn, true);
            e2.Name = "DiagnosticsLicenseRow";

            envCard.Controls.Add(e2);
            envCard.Controls.Add(e1);

            var supportHeading = CreateSectionHeading(Localization.T("diagnostics.support.heading", "支持项目"), 16);
            var supportCard = BuildSupportCard();

            root.Controls.Add(supportCard);
            root.Controls.Add(supportHeading);
            root.Controls.Add(envCard);
            root.Controls.Add(envHeading);
            root.Controls.Add(card);
            root.Controls.SetChildIndex(supportCard, 0);
            root.Controls.SetChildIndex(supportHeading, 1);
            root.Controls.SetChildIndex(envCard, 2);
            root.Controls.SetChildIndex(envHeading, 3);
            root.Controls.SetChildIndex(card, 4);
            return root;
        }

        Control BuildSupportCard() {
            if (supportAssets != null) {
                supportAssets.Dispose();
                supportAssets = null;
            }
            supportAssets = SupportAssetsLoaderOverride != null
                ? SupportAssetsLoaderOverride()
                : SupportDonationAssets.LoadEmbedded();
            var cfg = supportAssets != null && supportAssets.Config != null
                ? supportAssets.Config
                : new SupportDonationConfig {
                    Schema = 1,
                    Title = SupportDonationAssets.DefaultTitle,
                    Description = SupportDonationAssets.DefaultDescription,
                    WeChatLabel = SupportDonationAssets.DefaultWeChatLabel,
                    AlipayLabel = SupportDonationAssets.DefaultAlipayLabel
                };

            var supportCard = CreateCard(new Padding(16, 14, 16, 14));
            supportCard.Name = "SupportDonationCard";
            supportCard.Dock = DockStyle.Top;
            supportCard.AutoSize = true;
            supportCard.AutoSizeMode = AutoSizeMode.GrowAndShrink;

            var inner = new TableLayoutPanel {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 0,
                BackColor = Color.Transparent,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            var titleLbl = new Label {
                Name = "SupportDonationTitle",
                Text = String.IsNullOrWhiteSpace(cfg.Title) ? SupportDonationAssets.DefaultTitle : cfg.Title,
                Font = boldFont,
                ForeColor = palette.Foreground,
                BackColor = Color.Transparent,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, S(4))
            };
            inner.RowCount++;
            inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inner.Controls.Add(titleLbl, 0, inner.RowCount - 1);

            var pref = DeviceSettings.Current;
            var activeBadge = SupporterBadgeVerifier.ResolveActive(pref);

            var descLbl = new Label {
                Name = "SupportDonationDesc",
                Text = String.IsNullOrWhiteSpace(cfg.Description) ? SupportDonationAssets.DefaultDescription : cfg.Description,
                Font = subFont,
                ForeColor = palette.Muted,
                BackColor = Color.Transparent,
                AutoSize = true,
                MaximumSize = new Size(S(680), 0),
                Margin = new Padding(0, 0, 0, S(10))
            };
            inner.RowCount++;
            inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inner.Controls.Add(descLbl, 0, inner.RowCount - 1);

            if (activeBadge != null) {
                Color badgeAccent = VisualDesign.HighContrast ? palette.Accent : activeBadge.AccentColor(dark);
                Color bannerTone = (!VisualDesign.HighContrast && activeBadge.IsFounder)
                    ? (dark ? Color.FromArgb(245, 196, 81) : Color.FromArgb(196, 132, 18))
                    : badgeAccent;
                Color bannerFill = VisualDesign.HighContrast ? palette.Selected : ThemePalette.Blend(palette.Card, bannerTone, activeBadge.IsFounder ? (dark ? 26 : 18) : (dark ? 22 : 14));
                Color bannerBorder = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(activeBadge.IsFounder ? (dark ? 155 : 125) : (dark ? 110 : 88), bannerTone);
                float bannerBorderWidth = (!VisualDesign.HighContrast && activeBadge.IsFounder) ? 1.2f : 1f;
                Color bannerCardHost = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;
                bool bannerDark = dark;
                var banner = new BufferedPanel {
                    Name = "SupportSupporterBanner",
                    BackColor = bannerFill,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Margin = new Padding(0, 0, 0, S(12)),
                    Padding = Sp(12, 8, 12, 8)
                };
                banner.Paint += delegate(object sender, PaintEventArgs e) {
                    var g = e.Graphics;
                    g.Clear(bannerCardHost);
                    float cs = ControlCenterTokens.ScaleFor(banner, uiScale);
                    var st = g.Save();
                    g.ScaleTransform(cs, cs);
                    try {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        var rect = new RectangleF(0.5f, 0.5f, Math.Max(4f, banner.Width / cs - 1f), Math.Max(4f, banner.Height / cs - 1f));
                        CompactRenderer.Fill(g, rect, bannerFill, 8f);
                        using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 8f))
                        using (var pen = new Pen(bannerBorder, bannerBorderWidth)) {
                            g.DrawPath(pen, p);
                        }
                    } finally {
                        g.Restore(st);
                    }
                };
                var bannerLbl = new Label {
                    Name = "SupportSupporterBannerLabel",
                    Location = new Point(S(12), S(8)),
                    Text = activeBadge.BannerText,
                    Font = subBoldFont,
                    ForeColor = VisualDesign.HighContrast ? palette.SelectedForeground : palette.Foreground,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    MaximumSize = new Size(S(640), 0),
                    Margin = Padding.Empty
                };
                banner.Controls.Add(bannerLbl);
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(banner, 0, inner.RowCount - 1);
            }

            if (supportAssets != null && supportAssets.IsConfigured) {
                var payeeLbl = new Label {
                    Name = "SupportDonationPayeeHint",
                    Text = cfg.PayeeHint,
                    Font = subBoldFont,
                    ForeColor = palette.Foreground,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    MaximumSize = new Size(S(680), 0),
                    Margin = new Padding(0, 0, 0, S(12))
                };
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(payeeLbl, 0, inner.RowCount - 1);

                var qrRow = new FlowLayoutPanel {
                    Name = "SupportQrRow",
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.Transparent,
                    Margin = Padding.Empty,
                    Padding = Padding.Empty
                };
                if (supportAssets.WeChatQr != null) {
                    qrRow.Controls.Add(CreateSupportQrTile(
                        "SupportWeChatQrBox",
                        String.IsNullOrWhiteSpace(cfg.WeChatLabel) ? SupportDonationAssets.DefaultWeChatLabel : cfg.WeChatLabel,
                        "微信扫一扫",
                        Color.FromArgb(7, 193, 96),
                        supportAssets.WeChatQr));
                }
                if (supportAssets.AlipayQr != null) {
                    qrRow.Controls.Add(CreateSupportQrTile(
                        "SupportAlipayQrBox",
                        String.IsNullOrWhiteSpace(cfg.AlipayLabel) ? SupportDonationAssets.DefaultAlipayLabel : cfg.AlipayLabel,
                        "支付宝扫一扫",
                        Color.FromArgb(22, 119, 255),
                        supportAssets.AlipayQr));
                }
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(qrRow, 0, inner.RowCount - 1);
            } else {
                var pendingLbl = new Label {
                    Name = "SupportDonationPending",
                    Text = "赞赏二维码暂未配置（维护者放入收款码并重新构建后将在此显示）",
                    Font = subFont,
                    ForeColor = palette.Muted,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    MaximumSize = new Size(S(680), 0),
                    Margin = Padding.Empty
                };
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(pendingLbl, 0, inner.RowCount - 1);
            }

            if (activeBadge != null) {
                var badgePanel = new TableLayoutPanel {
                    Name = "SupportSupporterControls",
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    ColumnCount = 1,
                    RowCount = 2,
                    BackColor = Color.Transparent,
                    Margin = Sp(0, 12, 0, 0),
                    Padding = Padding.Empty
                };
                badgePanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                badgePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                badgePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

                var styleRow = new FlowLayoutPanel {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.Transparent,
                    Margin = Padding.Empty,
                    Padding = Padding.Empty
                };
                var styleLabel = new Label {
                    Text = "勋章样式：",
                    Font = subFont,
                    ForeColor = palette.Muted,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    Margin = Sp(0, 6, 6, 4)
                };
                styleRow.Controls.Add(styleLabel);
                for (int i = 0; i < SupporterBadgeVerifier.AllStyles.Length; i++) {
                    string styleId = SupporterBadgeVerifier.AllStyles[i];
                    styleRow.Controls.Add(CreateSupporterStyleButton(styleId, String.Equals(activeBadge.BadgeStyle, styleId, StringComparison.Ordinal)));
                }
                badgePanel.Controls.Add(styleRow, 0, 0);

                var actionRow = new FlowLayoutPanel {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.Transparent,
                    Margin = Sp(0, 8, 0, 0),
                    Padding = Padding.Empty
                };
                var showRailToggle = new ControlCenterToggle(palette, dark, uiScale) {
                    Name = "ShowSupporterBadgeToggle",
                    Checked = pref == null || !pref.HideSupporterBadge,
                    Margin = Sp(0, 3, 6, 0)
                };
                showRailToggle.Toggled += delegate {
                    bool nextHide = !showRailToggle.Checked;
                    if (!UpdatePreference(delegate(AudioBindings p) { p.HideSupporterBadge = nextHide; })) {
                        RebuildCurrentPage();
                    }
                };
                var showRailLbl = new Label {
                    Text = "侧栏显示勋章",
                    Font = subFont,
                    ForeColor = palette.Foreground,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    Margin = Sp(0, 6, 16, 0)
                };
                var changeTokenBtn = CreateActionButton("更换感谢码", delegate { OpenSupporterTokenDialog(); });
                changeTokenBtn.Name = "ActivateSupporterTokenButton";
                changeTokenBtn.Margin = Sp(0, 0, 8, 0);
                var clearTokenBtn = CreateActionButton("清除勋章", delegate {
                    if (UpdatePreference(delegate(AudioBindings p) {
                        p.SupporterToken = null;
                        p.SupporterBadgeStyle = null;
                        p.HideSupporterBadge = false;
                    })) {
                        SyncSupporterRail();
                        ShowNotice("已清除支持者感谢码");
                    }
                });
                clearTokenBtn.Name = "ClearSupporterTokenButton";
                clearTokenBtn.Margin = Padding.Empty;
                actionRow.Controls.AddRange(new Control[] { showRailToggle, showRailLbl, changeTokenBtn, clearTokenBtn });
                badgePanel.Controls.Add(actionRow, 0, 1);

                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(badgePanel, 0, inner.RowCount - 1);
            } else {
                var activateRow = new FlowLayoutPanel {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.Transparent,
                    Margin = Sp(0, 12, 0, 0),
                    Padding = Padding.Empty
                };
                var activateBtn = CreateActionButton("已有感谢码？点此激活支持者勋章", delegate { OpenSupporterTokenDialog(); });
                activateBtn.Name = "ActivateSupporterTokenButton";
                activateBtn.Margin = Padding.Empty;
                activateRow.Controls.Add(activateBtn);
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(activateRow, 0, inner.RowCount - 1);
            }

            supportCard.Controls.Add(inner);
            return supportCard;
        }

        Control CreateSupporterStyleButton(string styleId, bool selected) {
            var btn = CreateActionButton(SupporterBadgeVerifier.LabelForStyle(styleId), delegate {
                if (UpdatePreference(delegate(AudioBindings p) { p.SupporterBadgeStyle = styleId; })) {
                    ShowNotice("已切换支持者勋章样式：" + SupporterBadgeVerifier.LabelForStyle(styleId));
                }
            }, false, selected);
            btn.Name = "SupporterStyle_" + styleId;
            btn.Margin = Sp(0, 0, 6, 4);
            return btn;
        }

        Control CreateSupportQrTile(string boxName, string labelText, string scanHintText, Color brandAccent, Image qrImage) {
            Color surfaceColor = VisualDesign.HighContrast ? SystemColors.Window : palette.RaisedSurface;
            Color cardHostColor = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;
            float scale = uiScale;
            bool isDark = dark;
            ThemePalette pal = palette;

            int padX = S(14), padTop = S(14), padBot = S(12);
            var tileCard = new BufferedPanel {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = surfaceColor,
                Padding = new Padding(padX, padTop, padX, padBot),
                Margin = Sp(0, 0, 14, 6)
            };
            tileCard.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(cardHostColor);
                float cs = ControlCenterTokens.ScaleFor(tileCard, scale);
                var st = g.Save();
                g.ScaleTransform(cs, cs);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    float lw = tileCard.Width / cs, lh = tileCard.Height / cs;
                    var rect = new RectangleF(1f, 1f, Math.Max(4f, lw - 2f), Math.Max(4f, lh - 2f));
                    float radius = 12f;
                    CompactRenderer.Fill(g, rect, surfaceColor, radius);

                    if (!VisualDesign.HighContrast) {
                        using (var accentRim = new Pen(Color.FromArgb(isDark ? 68 : 48, brandAccent), 1f)) {
                            g.DrawLine(accentRim, rect.Left + radius, rect.Top + 1f, rect.Right - radius, rect.Top + 1f);
                        }
                    }

                    using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius)) {
                        if (VisualDesign.HighContrast || rect.Height < 8f) {
                            using (var pen = new Pen(pal.Foreground, 1f)) g.DrawPath(pen, path);
                        } else {
                            Color topBorder = ThemePalette.Blend(pal.Border, brandAccent, isDark ? 28 : 32);
                            if (isDark) topBorder = ThemePalette.Blend(topBorder, Color.White, 16);
                            Color botBorder = Color.FromArgb(isDark ? 155 : 120, pal.Border);
                            using (var grad = new LinearGradientBrush(rect, topBorder, botBorder, LinearGradientMode.Vertical))
                            using (var pen = new Pen(grad, 1f)) {
                                g.DrawPath(pen, path);
                            }
                        }
                    }
                } finally {
                    g.Restore(st);
                }
            };

            var tile = new TableLayoutPanel {
                Location = new Point(padX, padTop),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 3,
                BackColor = Color.Transparent,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            tile.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tile.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            tile.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            tile.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            int plateSize = S(164);
            int boxSize = S(148);
            int innerPad = Math.Max(2, (plateSize - boxSize) / 2);
            var whiteWrap = new BufferedPanel {
                BackColor = Color.White,
                Size = new Size(plateSize, plateSize),
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            whiteWrap.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(surfaceColor);
                float cs = ControlCenterTokens.ScaleFor(whiteWrap, scale);
                var st = g.Save();
                g.ScaleTransform(cs, cs);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    float lw = whiteWrap.Width / cs, lh = whiteWrap.Height / cs;
                    var rect = new RectangleF(0.5f, 0.5f, Math.Max(4f, lw - 1f), Math.Max(4f, lh - 1f));
                    float plateRadius = 10f;
                    CompactRenderer.Fill(g, rect, Color.White, plateRadius);
                    Color outline = VisualDesign.HighContrast
                        ? pal.Foreground
                        : Color.FromArgb(isDark ? 45 : 28, 0, 0, 0);
                    using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, plateRadius))
                    using (var pen = new Pen(outline, 1f)) {
                        g.DrawPath(pen, path);
                    }
                } finally {
                    g.Restore(st);
                }
            };
            var box = new PictureBox {
                Name = boxName,
                Image = qrImage,
                Location = new Point(innerPad, innerPad),
                Size = new Size(boxSize, boxSize),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.White,
                Margin = Padding.Empty
            };
            whiteWrap.Controls.Add(box);

            var brandRow = new FlowLayoutPanel {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent,
                Anchor = AnchorStyles.None,
                Margin = Sp(0, 8, 0, 0),
                Padding = Padding.Empty
            };
            var brandDot = new BufferedPanel {
                Size = new Size(S(10), S(14)),
                BackColor = surfaceColor,
                Margin = Sp(0, 1, 5, 0)
            };
            brandDot.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(surfaceColor);
                float cs = ControlCenterTokens.ScaleFor(brandDot, scale);
                var st = g.Save();
                g.ScaleTransform(cs, cs);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var brush = new SolidBrush(VisualDesign.HighContrast ? pal.Accent : brandAccent)) {
                        g.FillEllipse(brush, 1f, 3f, 8f, 8f);
                    }
                } finally {
                    g.Restore(st);
                }
            };
            var caption = new Label {
                Text = labelText,
                Font = subBoldFont,
                ForeColor = pal.Foreground,
                BackColor = Color.Transparent,
                AutoSize = true,
                Margin = Padding.Empty
            };
            brandRow.Controls.Add(brandDot);
            brandRow.Controls.Add(caption);

            var scanHint = new Label {
                Text = scanHintText,
                Font = subFont,
                ForeColor = ControlCenterTokens.SecondaryText(pal, isDark),
                BackColor = Color.Transparent,
                AutoSize = true,
                Anchor = AnchorStyles.None,
                Margin = Sp(0, 2, 0, 0)
            };

            tile.Controls.Add(whiteWrap, 0, 0);
            tile.Controls.Add(brandRow, 0, 1);
            tile.Controls.Add(scanHint, 0, 2);
            tileCard.Controls.Add(tile);
            return tileCard;
        }

    }
}
