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
        string supporterClaimCode;

        string CurrentSupporterClaimCode {
            get {
                if (String.IsNullOrEmpty(supporterClaimCode)) {
                    supporterClaimCode = SupporterBadgeVerifier.GenerateClaimCode();
                }
                return supporterClaimCode;
            }
        }

        void OpenSupporterClaimDialog() {
            if (closing || IsDisposed) return;
            string code = CurrentSupporterClaimCode;
            using (var dlg = new SupporterClaimDialog(palette, dark, code, owner.FeedbackReplies.Store)) {
                if (dlg.ShowDialog(this) == DialogResult.OK) {
                    ShowNotice("登记已发送！维护者核对后将把感谢码直接回复到「我的反馈」");
                }
            }
        }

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

            var perksPanel = BuildSupportPerksComparisonPanel();
            inner.RowCount++;
            inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inner.Controls.Add(perksPanel, 0, inner.RowCount - 1);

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
                    Margin = Sp(0, 3, 6, 4)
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
                    Margin = Sp(0, 6, 16, 4)
                };
                var customizeHonorBtn = CreateActionButton("定制荣誉卡片与质感", delegate { OpenSupporterHonorDialog(); });
                customizeHonorBtn.Name = "CustomizeSupporterHonorButton";
                customizeHonorBtn.Margin = Sp(0, 0, 8, 4);
                var changeTokenBtn = CreateActionButton("更换感谢码", delegate { OpenSupporterTokenDialog(); });
                changeTokenBtn.Name = "ActivateSupporterTokenButton";
                changeTokenBtn.Margin = Sp(0, 0, 8, 4);
                var clearTokenBtn = CreateActionButton("清除勋章", delegate {
                    if (UpdatePreference(delegate(AudioBindings p) {
                        p.SupporterToken = null;
                        p.SupporterBadgeStyle = null;
                        p.SupporterBadgeTheme = null;
                        p.HideSupporterBadge = false;
                    })) {
                        SyncSupporterRail();
                        ShowNotice("已清除支持者感谢码");
                    }
                });
                clearTokenBtn.Name = "ClearSupporterTokenButton";
                clearTokenBtn.Margin = Sp(0, 0, 0, 4);
                actionRow.Controls.AddRange(new Control[] { showRailToggle, showRailLbl, customizeHonorBtn, changeTokenBtn, clearTokenBtn });
                badgePanel.Controls.Add(actionRow, 0, 1);

                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(badgePanel, 0, inner.RowCount - 1);
            } else {
                string claimCode = CurrentSupporterClaimCode;
                var claimHintRow = new FlowLayoutPanel {
                    Name = "SupporterClaimCodeRow",
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.Transparent,
                    Margin = Sp(0, 10, 0, 0),
                    Padding = Padding.Empty
                };
                var claimLbl = new Label {
                    Name = "SupporterClaimCodeLabel",
                    Text = "对账编号（支付宝可备注；微信赞赏码无需备注）：" + claimCode,
                    Font = subBoldFont,
                    ForeColor = palette.Foreground,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    Margin = Sp(0, 6, 8, 4)
                };
                var copyClaimBtn = CreateActionButton("复制暗号", delegate {
                    CopyDiagnosticTextSafely(claimCode, "已复制备注暗号：" + claimCode);
                });
                copyClaimBtn.Name = "CopySupporterClaimCodeButton";
                copyClaimBtn.Margin = Sp(0, 0, 8, 4);
                claimHintRow.Controls.Add(claimLbl);
                claimHintRow.Controls.Add(copyClaimBtn);
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(claimHintRow, 0, inner.RowCount - 1);

                var activateRow = new FlowLayoutPanel {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.Transparent,
                    Margin = Sp(0, 8, 0, 0),
                    Padding = Padding.Empty
                };
                var claimBtn = CreateActionButton("已赞赏？登记领取感谢码", delegate { OpenSupporterClaimDialog(); }, false, true, "sparkles");
                claimBtn.Name = "ClaimSupporterTokenButton";
                claimBtn.Margin = Sp(0, 0, 8, 4);
                var activateBtn = CreateActionButton("已有感谢码？点此激活", delegate { OpenSupporterTokenDialog(); });
                activateBtn.Name = "ActivateSupporterTokenButton";
                activateBtn.Margin = Sp(0, 0, 0, 4);
                activateRow.Controls.Add(claimBtn);
                activateRow.Controls.Add(activateBtn);
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(activateRow, 0, inner.RowCount - 1);
            }

            supportCard.Controls.Add(inner);
            return supportCard;
        }

        Control BuildSupportPerksComparisonPanel() {
            var grid = new TableLayoutPanel {
                Name = "SupportPerksComparisonPanel",
                Dock = DockStyle.Top,
                ColumnCount = 2,
                RowCount = 1,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, S(12)),
                Padding = Padding.Empty
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            Color freeBg = VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(palette.Card, palette.Border, dark ? 22 : 14);
            Color supAccent = VisualDesign.HighContrast ? palette.Accent : (dark ? Color.FromArgb(245, 196, 81) : Color.FromArgb(196, 132, 18));
            Color supBg = VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(palette.Card, supAccent, dark ? 18 : 12);
            Color freeBorder = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 110 : 88, palette.Border);
            Color supBorder = VisualDesign.HighContrast ? palette.Accent : Color.FromArgb(dark ? 120 : 96, supAccent);

            Func<string, string, string, Color, Color, Color, Control> makeCol = delegate(string name, string headText, string bodyText, Color bg, Color border, Color headColor) {
                var box = new BufferedPanel {
                    Name = name,
                    Dock = DockStyle.Fill,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    MinimumSize = new Size(S(200), S(82)),
                    BackColor = bg,
                    Padding = Sp(12, 9, 12, 9),
                    Margin = Sp(name.EndsWith("Free") ? 0 : 6, 0, name.EndsWith("Free") ? 6 : 0, 0)
                };
                box.Paint += delegate(object sender, PaintEventArgs e) {
                    var g = e.Graphics;
                    g.Clear(VisualDesign.HighContrast ? SystemColors.Window : palette.Card);
                    float cs = ControlCenterTokens.ScaleFor(box, uiScale);
                    var st = g.Save();
                    g.ScaleTransform(cs, cs);
                    try {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        var rect = new RectangleF(1f, 1f, Math.Max(4f, box.Width / cs - 2f), Math.Max(4f, box.Height / cs - 2f));
                        CompactRenderer.Fill(g, rect, bg, 8f);
                        using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 8f))
                        using (var pen = new Pen(border, 1f)) g.DrawPath(pen, p);
                    } finally { g.Restore(st); }
                };
                // 必须使用 DockStyle.Fill，防止 Panel.GetPreferredSize 忽略 DockTop 子控件宽度导致双栏塌陷成细条
                var colTbl = new TableLayoutPanel {
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Dock = DockStyle.Fill,
                    ColumnCount = 1,
                    RowCount = 2,
                    BackColor = Color.Transparent,
                    Margin = Padding.Empty,
                    Padding = Padding.Empty
                };
                colTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                colTbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                colTbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                var headLbl = new Label {
                    Text = headText,
                    Font = subBoldFont,
                    ForeColor = headColor,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    Margin = new Padding(0, 0, 0, S(4))
                };
                var bodyLbl = new Label {
                    Text = bodyText,
                    Font = subFont,
                    ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : secondary,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    MaximumSize = new Size(S(280), 0),
                    Margin = Padding.Empty
                };
                box.SizeChanged += delegate {
                    int maxW = Math.Max(S(140), box.ClientSize.Width - box.Padding.Horizontal - S(4));
                    if (bodyLbl.MaximumSize.Width != maxW) {
                        bodyLbl.MaximumSize = new Size(maxW, 0);
                    }
                };
                colTbl.Controls.Add(headLbl, 0, 0);
                colTbl.Controls.Add(bodyLbl, 0, 1);
                box.Controls.Add(colTbl);
                return box;
            };

            grid.Controls.Add(makeCol(
                "SupportPerksFree",
                "✓ 永久免费核心功能",
                "全品类外设电量读取 · 托盘/任务栏/桌面组件 · 自定义真机图墙 · DPI 与音源切换 · 备份迁移 · Webhook 手机推送 · 场景自动联动",
                freeBg, freeBorder, palette.Foreground), 0, 0);
            grid.Controls.Add(makeCol(
                "SupportPerksSupporter",
                "★ 支持者荣誉与典藏视觉",
                "侧栏 8 款徽章 × 5 套质感金属荣誉卡片 · 6 套典藏透明桌面皮肤 · 桌搭海报 4 套典藏质感底纹与专属荣誉落款",
                supBg, supBorder, VisualDesign.HighContrast ? palette.Accent : (dark ? Color.FromArgb(250, 214, 120) : Color.FromArgb(148, 92, 10))), 1, 0);
            return grid;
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

    // 赞赏感谢码免登录登记弹窗：复用现有加密反馈中继直达维护者，分渠道引导并支持可选附带付款截图（去 EXIF）。
    internal sealed class SupporterClaimDialog : ThemedDialog {
        static readonly string[] AmountLabels = { "¥1–9.8", "¥9.9", "¥19.9+", "其他金额" };

        readonly ThemePalette palette;
        readonly bool dark;
        readonly string claimCode;
        readonly FeedbackStore feedbackStore;
        readonly TextBox nickBox;
        readonly ThemedSegments channelSegments;
        readonly Label channelGuideLbl;
        readonly Label payerLbl;
        readonly TextBox payerBox;
        readonly ThemedSegments amountSegments;
        readonly TextBox payTimeBox;
        readonly TextBox codeBox;
        readonly FeedbackImageStrip imageStrip;
        readonly Label statusLbl;
        readonly ThemedButton submitBtn;
        bool submitting;

        internal static string BuildClaimDescription(string code, string displayNick, string channel, string payerName, string amountTier, string payTime, string appVersion) {
            string safeCode = (code ?? "").Trim().ToUpperInvariant();
            string safeNick = (displayNick ?? "").Trim();
            string safeChannel = (channel ?? "").Trim();
            string safePayer = (payerName ?? "").Trim();
            string safeAmount = (amountTier ?? "").Trim();
            string safeTime = (payTime ?? "").Trim();
            string safeVer = (appVersion ?? "").Trim();
            string payerLine = safeChannel == "微信"
                ? ("付款微信名：" + (safePayer.Length > 0 ? safePayer : "未填写"))
                : ("付款方：" + (safePayer.Length > 0 ? safePayer : "未填写"));
            return "[赞赏感谢码登记][" + safeCode + "]\r\n"
                + "昵称：" + safeNick + "\r\n"
                + payerLine + "\r\n"
                + "渠道：" + safeChannel + "\r\n"
                + "赞赏金额：" + (safeAmount.Length > 0 ? safeAmount : "未选择") + "\r\n"
                + "暗号：" + safeCode + "\r\n"
                + "付款时间：" + (safeTime.Length > 0 ? safeTime : "未填写") + "\r\n"
                + "版本：" + safeVer;
        }

        internal SupporterClaimDialog(ThemePalette palette, bool dark, string claimCode, FeedbackStore feedbackStore)
            : base(dark) {
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.claimCode = String.IsNullOrWhiteSpace(claimCode) ? SupporterBadgeVerifier.GenerateClaimCode() : claimCode.Trim();
            this.feedbackStore = feedbackStore;

            Text = "登记领取支持者感谢码";
            Name = "SupporterClaimDialog";
            ClientSize = new Size(520, 620);
            BackColor = this.palette.WindowBackground;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            AllowDrop = true;
            StartPosition = FormStartPosition.CenterParent;
            HandleCreated += delegate { ThemedTitleBar.Apply(Handle, Theme, this.palette.WindowBackground); };

            var root = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 10,
                Padding = new Padding(22, 14, 22, 14),
                BackColor = this.palette.WindowBackground
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118f));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int r = 0; r < 10; r++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var intro = Caption("提交后将加密送达维护者核对收款记录，确认无误后感谢码会直接回复到「我的反馈」，点一下即可激活。", false, true);
            intro.BackColor = this.palette.WindowBackground;
            intro.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            intro.Margin = new Padding(0, 0, 0, 10);
            root.SetColumnSpan(intro, 2);
            root.Controls.Add(intro, 0, 0);

            var l1 = Caption("展示昵称", false, false);
            l1.BackColor = this.palette.WindowBackground;
            l1.Margin = new Padding(0, 6, 8, 8);
            nickBox = new TextBox { Name = "ClaimNicknameBox", Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 8), BackColor = this.palette.Card, ForeColor = this.palette.Foreground };
            root.Controls.Add(l1, 0, 1);
            root.Controls.Add(nickBox, 1, 1);

            var l2 = Caption("赞赏渠道", false, false);
            l2.BackColor = this.palette.WindowBackground;
            l2.Margin = new Padding(0, 8, 8, 6);
            channelSegments = new ThemedSegments(Theme) {
                Name = "ClaimChannelSegments",
                Dock = DockStyle.Fill,
                Height = 34,
                Margin = new Padding(0, 2, 0, 6)
            };
            channelSegments.AddOption("ChannelWeChat", "微信赞赏", "微信");
            channelSegments.AddOption("ChannelAlipay", "支付宝赞赏", "支付宝");
            channelSegments.ClearSelection();
            root.Controls.Add(l2, 0, 2);
            root.Controls.Add(channelSegments, 1, 2);

            channelGuideLbl = Caption("", false, true);
            channelGuideLbl.Name = "ClaimChannelGuideLabel";
            channelGuideLbl.BackColor = this.palette.RaisedSurface;
            channelGuideLbl.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            channelGuideLbl.Padding = new Padding(10, 6, 10, 6);
            channelGuideLbl.Margin = new Padding(0, 0, 0, 10);
            channelGuideLbl.Dock = DockStyle.Fill;
            root.SetColumnSpan(channelGuideLbl, 2);
            root.Controls.Add(channelGuideLbl, 0, 3);

            payerLbl = Caption("付款方昵称(选填)", false, false);
            payerLbl.Name = "ClaimPayerNameLabel";
            payerLbl.BackColor = this.palette.WindowBackground;
            payerLbl.Margin = new Padding(0, 6, 8, 8);
            payerBox = new TextBox { Name = "ClaimPayerNameBox", Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 8), BackColor = this.palette.Card, ForeColor = this.palette.Foreground };
            root.Controls.Add(payerLbl, 0, 4);
            root.Controls.Add(payerBox, 1, 4);

            var lAmt = Caption("赞赏金额档位", false, false);
            lAmt.BackColor = this.palette.WindowBackground;
            lAmt.Margin = new Padding(0, 8, 8, 8);
            amountSegments = new ThemedSegments(Theme) {
                Name = "ClaimAmountSegments",
                Dock = DockStyle.Fill,
                Height = 34,
                Margin = new Padding(0, 2, 0, 8)
            };
            amountSegments.AddOption("AmountLow", AmountLabels[0], AmountLabels[0]);
            amountSegments.AddOption("AmountCoffee", AmountLabels[1], AmountLabels[1]);
            amountSegments.AddOption("AmountFounder", AmountLabels[2], AmountLabels[2]);
            amountSegments.AddOption("AmountOther", AmountLabels[3], AmountLabels[3]);
            amountSegments.ClearSelection();
            root.Controls.Add(lAmt, 0, 5);
            root.Controls.Add(amountSegments, 1, 5);

            var lTime = Caption("付款日期时间", false, false);
            lTime.BackColor = this.palette.WindowBackground;
            lTime.Margin = new Padding(0, 6, 8, 8);
            payTimeBox = new TextBox {
                Name = "ClaimPayTimeBox",
                Dock = DockStyle.Fill,
                Text = DateTime.Now.ToString("yyyy-MM-dd "),
                Margin = new Padding(0, 2, 0, 8),
                BackColor = this.palette.Card,
                ForeColor = this.palette.Foreground
            };
            payTimeBox.SelectionStart = payTimeBox.Text.Length;
            root.Controls.Add(lTime, 0, 6);
            root.Controls.Add(payTimeBox, 1, 6);

            var lCode = Caption("对账编号", false, false);
            lCode.BackColor = this.palette.WindowBackground;
            lCode.Margin = new Padding(0, 6, 8, 8);
            codeBox = new TextBox { Name = "ClaimCodeBox", Dock = DockStyle.Fill, Text = this.claimCode, Margin = new Padding(0, 2, 0, 8), BackColor = this.palette.Card, ForeColor = this.palette.Foreground };
            root.Controls.Add(lCode, 0, 7);
            root.Controls.Add(codeBox, 1, 7);

            imageStrip = new FeedbackImageStrip(Theme) {
                Name = "ClaimImageStrip",
                Dock = DockStyle.Fill
            };
            var imgSection = new ThemedSection(Theme) {
                Name = "ClaimImagesSection",
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 0, 0, 8)
            };
            imgSection.Controls.Add(imageStrip);
            imageStrip.StatusMessage += delegate(string message) {
                if (!submitting && !IsDisposed) statusLbl.Text = message;
            };
            root.SetColumnSpan(imgSection, 2);
            root.Controls.Add(imgSection, 0, 8);

            var footWrap = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = this.palette.WindowBackground,
                Margin = Padding.Empty
            };
            footWrap.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            footWrap.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            footWrap.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            statusLbl = Caption("可选：拖拽或 Ctrl+V 粘贴付款截图（自动去 EXIF），不含 GitHub 账号也可提交。", false, true);
            statusLbl.Name = "ClaimStatusLabel";
            statusLbl.BackColor = this.palette.WindowBackground;
            statusLbl.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            statusLbl.Margin = new Padding(0, 2, 0, 8);
            footWrap.Controls.Add(statusLbl, 0, 0);

            var foot = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                BackColor = this.palette.WindowBackground,
                Margin = Padding.Empty
            };
            var cancelBtn = new ThemedButton(Theme) { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true };
            submitBtn = new ThemedButton(Theme, ThemedButtonKind.Primary) { Name = "SubmitSupporterClaimButton", Text = "提交登记", AutoSize = true };
            submitBtn.Click += delegate { SubmitClaim(); };
            foot.Controls.Add(cancelBtn);
            foot.Controls.Add(submitBtn);
            footWrap.Controls.Add(foot, 0, 1);

            root.SetColumnSpan(footWrap, 2);
            root.Controls.Add(footWrap, 0, 9);

            channelSegments.SelectedIndexChanged += delegate { UpdateChannelGuide(); };
            UpdateChannelGuide();

            DragEnter += delegate(object s, DragEventArgs e) {
                if (!submitting && e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
                else e.Effect = DragDropEffects.None;
            };
            DragDrop += delegate(object s, DragEventArgs e) {
                if (submitting || e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                string err;
                imageStrip.TryAddFiles(files, out err);
            };

            AcceptButton = submitBtn;
            CancelButton = cancelBtn;
            Controls.Add(root);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
            if (keyData == (Keys.Control | Keys.V) && !submitting) {
                if (FeedbackClipboardHelper.TryPasteInto(imageStrip)) return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        void UpdateChannelGuide() {
            if (channelSegments.SelectedIndex == 0) {
                payerLbl.Text = "付款微信昵称";
                channelGuideLbl.Text = "微信赞赏码不支持付款备注，且双方单号后 6 位不同；请填写「付款微信昵称 + 赞赏金额 + 付款日期时间」（或附付款截图），维护者可 1 秒核对。";
            } else if (channelSegments.SelectedIndex == 1) {
                payerLbl.Text = "付款方昵称(选填)";
                channelGuideLbl.Text = "支付宝付款支持备注暗号 " + claimCode + "；如未备注，填「赞赏金额 + 付款日期时间」或附付款截图同样可快速核对。";
            } else {
                payerLbl.Text = "付款方昵称(选填)";
                channelGuideLbl.Text = "请先点击上方选择你实际付款的渠道（微信赞赏 / 支付宝赞赏）。";
            }
        }

        static bool HasTimeHint(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.Length < 12) return false;
            bool hasColon = s.IndexOf(':') >= 0 || s.IndexOf('：') >= 0;
            return hasColon && System.Text.RegularExpressions.Regex.IsMatch(s, @"\d{1,2}\s*[:：]\s*\d{2}");
        }

        internal static FeedbackRecord FindExistingOpenClaim(FeedbackStore store, string claimCode) {
            if (store == null || String.IsNullOrWhiteSpace(claimCode)) return null;
            string token = "[" + claimCode.Trim().ToUpperInvariant() + "]";
            var snap = store.Snapshot();
            if (snap == null || snap.Records == null) return null;
            for (int i = 0; i < snap.Records.Count; i++) {
                var r = snap.Records[i];
                if (r == null || r.Number <= 0) continue;
                if (String.Equals(r.State, "closed", StringComparison.OrdinalIgnoreCase)) continue;
                if ((r.Summary ?? "").IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) return r;
            }
            return null;
        }

        void SubmitClaim() {
            if (submitting) return;
            string nick = (nickBox.Text ?? "").Trim();
            if (nick.Length < 1) {
                statusLbl.Text = "请填写你希望展示在勋章上的昵称。";
                nickBox.Focus();
                return;
            }
            if (nick.Length > 32) nick = nick.Substring(0, 32);

            if (channelSegments.SelectedIndex != 0 && channelSegments.SelectedIndex != 1) {
                statusLbl.Text = "请先选择你实际付款的赞赏渠道（微信赞赏 / 支付宝赞赏）。";
                channelSegments.Focus();
                return;
            }
            string channel = channelSegments.SelectedIndex == 1 ? "支付宝" : "微信";

            string payerName = (payerBox.Text ?? "").Trim();
            if (payerName.Length > 32) payerName = payerName.Substring(0, 32);
            if (channel == "微信" && payerName.Length < 1) {
                statusLbl.Text = "请填写微信账单「来自 XXX」处的付款微信昵称（与展示昵称相同时可填相同）。";
                payerBox.Focus();
                return;
            }

            if (amountSegments.SelectedIndex < 0 || amountSegments.SelectedIndex >= AmountLabels.Length) {
                statusLbl.Text = "请选择你本次赞赏的金额档位。";
                amountSegments.Focus();
                return;
            }
            string amountTier = AmountLabels[amountSegments.SelectedIndex];

            string payTime = (payTimeBox.Text ?? "").Trim();
            if (payTime.Length > 64) payTime = payTime.Substring(0, 64);
            if (!HasTimeHint(payTime)) {
                statusLbl.Text = "请补全付款日期与具体时间（例如 2026-12-21 18:08）。";
                payTimeBox.Focus();
                return;
            }

            string code = (codeBox.Text ?? "").Trim().ToUpperInvariant();
            if (String.IsNullOrEmpty(code)) code = claimCode;

            string desc = BuildClaimDescription(code, nick, channel, payerName, amountTier, payTime, AppRuntime.Version);
            var attachments = imageStrip.SnapshotAttachments();

            var store = feedbackStore ?? new FeedbackStore(null);
            var existing = FindExistingOpenClaim(store, code);
            if (existing != null) {
                statusLbl.Text = "暗号 " + code + " 已提交登记（#" + existing.Number + "），如需补发付款截图请到「我的反馈」选中 #" + existing.Number + " 点「补充资料」，无需重复提交。";
                return;
            }

            submitting = true;
            submitBtn.Enabled = false;
            statusLbl.Text = "正在安全提交登记…";
            System.Threading.ThreadPool.QueueUserWorkItem(delegate {
                FeedbackResult res;
                try {
                    var client = new FeedbackClient(FeedbackRelay.Url, new FeedbackHttp(), FeedbackSession.Current, 20000, store);
                    res = client.Submit("other", desc, "", System.Threading.CancellationToken.None, attachments);
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("supporter_claim", ex.GetType().Name);
                    res = new FeedbackResult(FeedbackResultKind.Unavailable);
                } finally {
                    if (attachments != null) {
                        for (int i = 0; i < attachments.Count; i++) {
                            if (attachments[i] != null) attachments[i].Dispose();
                        }
                    }
                }
                try {
                    if (!IsDisposed && IsHandleCreated) {
                        BeginInvoke((MethodInvoker)delegate {
                            submitting = false;
                            if (IsDisposed) return;
                            submitBtn.Enabled = true;
                            if (res != null && res.Kind == FeedbackResultKind.Success) {
                                DialogResult = DialogResult.OK;
                                Close();
                            } else if (res != null && res.Kind == FeedbackResultKind.RateLimited) {
                                statusLbl.Text = "提交过于频繁，请稍后再试。";
                            } else if (res != null && res.Failure == FeedbackFailure.ImagesUnavailable) {
                                statusLbl.Text = "图片上传通道暂不可用，可移除截图后仅提交文字信息重试。";
                            } else {
                                statusLbl.Text = "暂无法连接反馈通道，请检查网络后重试。";
                            }
                        });
                    }
                } catch (InvalidOperationException) {
                    submitting = false;
                }
            });
        }
    }
}
