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
using MyFinder.SharedUi;

namespace AtkBatteryTray {
    internal sealed partial class ControlCenterForm : Form {
        string supporterClaimCode;
        bool unbindingSupporter;

        string CurrentSupporterClaimCode {
            get {
                if (String.IsNullOrEmpty(supporterClaimCode)) {
                    supporterClaimCode = SupporterBadgeVerifier.GenerateClaimCode();
                }
                return supporterClaimCode;
            }
        }

        internal static FeedbackRecord FindLatestSupporterClaimRecord(FeedbackStore store, bool upgradeOnly = false, DateTime? nowUtc = null) {
            if (store == null) return null;
            var snap = store.Snapshot();
            if (snap == null || snap.Records == null) return null;
            DateTime cutoff = (nowUtc ?? DateTime.UtcNow).AddDays(-14);
            FeedbackRecord bestOpen = null;
            FeedbackRecord bestReady = null;
            for (int i = 0; i < snap.Records.Count; i++) {
                var r = snap.Records[i];
                if (r == null || r.Number <= 0) continue;
                bool match = upgradeOnly ? FeedbackStore.IsSupporterUpgradeRecord(r) : FeedbackStore.IsSupporterClaimRecord(r);
                if (!match) continue;
                if (r.CreatedAt < cutoff && !String.Equals(r.State, "open", StringComparison.OrdinalIgnoreCase)) continue;
                if (!String.Equals(r.State, "closed", StringComparison.OrdinalIgnoreCase)) {
                    if (bestOpen == null || r.CreatedAt > bestOpen.CreatedAt) bestOpen = r;
                } else if (r.Unread > 0 || (r.Comments != null && r.Comments.Exists(delegate(FeedbackComment c) { return c != null && c.Author == "maintainer"; }))) {
                    if (bestReady == null || r.CreatedAt > bestReady.CreatedAt) bestReady = r;
                }
            }
            if (bestReady != null && (bestOpen == null || bestReady.CreatedAt >= bestOpen.CreatedAt)) return bestReady;
            return bestOpen ?? bestReady;
        }

        static bool HasMaintainerReply(FeedbackRecord record) {
            return record != null && record.Comments != null && record.Comments.Exists(delegate(FeedbackComment c) { return c != null && c.Author == "maintainer"; });
        }

        void OpenOpenSourceContributorHonorPreview() {
            if (closing || IsDisposed) return;
            using (var dlg = SupporterHonorDialog.CreateOpenSourceContributorPreview(
                palette,
                dark,
                uiScale,
                null,
                null,
                delegate { OpenSupporterTokenDialog(); })) {
                dlg.ShowDialog(this);
            }
        }

        void OpenSupporterClaimDialog(bool startUpgrade = false) {
            if (closing || IsDisposed) return;
            string code = CurrentSupporterClaimCode;
            var pref = startUpgrade ? DeviceSettings.Current : null;
            var activeBadge = startUpgrade ? SupporterBadgeVerifier.ResolveActive(pref) : null;
            string initOldTier = startUpgrade
                ? (activeBadge != null && String.Equals(activeBadge.TierCode, "coffee", StringComparison.OrdinalIgnoreCase) ? "咖啡支持者" : "支持者")
                : null;
            string initNick = (startUpgrade && activeBadge != null) ? activeBadge.Nickname : null;
            string initOldQq = (startUpgrade && pref != null) ? pref.SupporterLastQqNumber : null;
            using (var dlg = new SupporterClaimDialog(palette, dark, code, owner.FeedbackReplies.Store, startUpgrade, initOldTier, initNick, initOldQq)) {
                if (dlg.ShowDialog(this) == DialogResult.OK) {
                    RebuildCurrentPage();
                    string submitted = startUpgrade
                        ? "升档登记已提交！审核通过后会自动提醒，也可随时点「查看升档进度」一键启用新档位。"
                        : "登记已提交！审核通过后会自动提醒，也可随时点「查看登记进度」一键领取。";
                    ShowNotice(dlg.ClaimGraceGranted && !String.IsNullOrEmpty(dlg.ClaimGraceMessage) ? submitted + " " + dlg.ClaimGraceMessage : submitted);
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

        Control BuildDevicePackRow() {
            var info = DevicePackDisplayInfo.Parse(owner.DevicePackDiagnostic);
            var badge = new ControlCenterBadge(info.BadgeText, palette, dark, subFont, ControlCenterBadgeTone.Muted, false, true, uiScale);
            var row = CreateSettingRow(Localization.T("diagnostics.device_pack.title", "型号数据包版本"), info.DescriptionText, badge, true);
            row.Name = "DiagnosticsDevicePackRow";
            return row;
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
                healthText + " · " + owner.DevicePackDiagnostic,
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
                owner.FeedbackReplies.Store.Unread > 0
                    ? Localization.Format("diagnostics.my_feedback.desc_unread", "{0} 条新回复 · 查看进度与回复", owner.FeedbackReplies.Store.Unread)
                    : Localization.T("diagnostics.my_feedback.desc", "查看进度与回复"),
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
                " · 开机启动：" + PopupPages.StartupState().Replace("目标失效", "自启路径已变") +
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
            envCard.Controls.Add(BuildDevicePackRow());
            envCard.Controls.Add(e1);

            var supportHeading = CreateSectionHeading(Localization.T("diagnostics.support.heading", "支持项目"), 16);
            var supportCard = BuildSupportCard();

            root.Controls.Add(supportCard);
            root.Controls.Add(supportHeading);
            root.Controls.Add(envCard);
            root.Controls.Add(envHeading);
            root.Controls.Add(card);
            var testerSpacer = new BufferedPanel { Dock = DockStyle.Top, Height = S(12), BackColor = palette.WindowBackground };
            var testerCard = BuildHardwareTesterCard();
            root.Controls.Add(testerSpacer);
            root.Controls.Add(testerCard);
            root.Controls.SetChildIndex(supportCard, 0);
            root.Controls.SetChildIndex(supportHeading, 1);
            root.Controls.SetChildIndex(envCard, 2);
            root.Controls.SetChildIndex(envHeading, 3);
            root.Controls.SetChildIndex(card, 4);
            root.Controls.SetChildIndex(testerSpacer, 5);
            root.Controls.SetChildIndex(testerCard, 6);
            testerCard.TabIndex = 0;
            card.TabIndex = 1;
            envHeading.TabIndex = 2;
            envCard.TabIndex = 3;
            supportHeading.TabIndex = 4;
            supportCard.TabIndex = 5;
            return root;
        }

        Control BuildHardwareTesterCard() {
            var testerCard = CreateCard(new Padding(16, 8, 16, 8));
            testerCard.Name = "DiagnosticsHardwareTesterCard";
            testerCard.Dock = DockStyle.Top;
            var openBtn = CreateActionButton(Localization.T("diagnostics.tester.open_btn", "打开体检台"), delegate {
                using (var dlg = new PeripheralHealthTesterDialog(palette, dark)) dlg.ShowDialog(this);
            });
            openBtn.Name = "OpenHardwareTesterButton";
            testerCard.Controls.Add(CreateSettingRow(
                Localization.T("diagnostics.tester.title", "键鼠硬件健康体检台"),
                Localization.T("diagnostics.tester.desc", "纯只读检测鼠标实际回报率曲线、微动双击连击、键盘全键无冲与轴体连击（不写入硬件、不记录输入）"),
                openBtn, false));
            return testerCard;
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
                    WeChatLabel = SupportDonationAssets.DefaultWeChatLabel
                };

            var supportCard = CreateCard(new Padding(18, 16, 18, 16));
            supportCard.Name = "SupportDonationCard";
            supportCard.Dock = DockStyle.Top;
            supportCard.AutoSize = true;
            supportCard.AutoSizeMode = AutoSizeMode.GrowAndShrink;

            Color cardSurface = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;
            int availCardW = (pageHost != null && !pageHost.IsDisposed && pageHost.ClientSize.Width > S(240))
                ? Math.Max(S(240), pageHost.ClientSize.Width - pageHost.Padding.Horizontal - S(40))
                : S(700);
            var inner = new BufferedTableLayoutPanel {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 0,
                BackColor = cardSurface,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            // Header row: title + "核心功能永久免费" pill
            var headerRow = new BufferedFlowLayoutPanel {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = cardSurface,
                Margin = new Padding(0, 0, 0, S(4)),
                Padding = Padding.Empty
            };
            var titleLbl = new Label {
                Name = "SupportDonationTitle",
                Text = String.IsNullOrWhiteSpace(cfg.Title) ? SupportDonationAssets.DefaultTitle : cfg.Title,
                Font = boldFont,
                ForeColor = palette.Foreground,
                BackColor = cardSurface,
                AutoSize = true,
                Margin = new Padding(0, S(1), S(8), 0)
            };
            var freePill = new ControlCenterBadge("核心功能永久免费", palette, dark, subFont, ControlCenterBadgeTone.Positive, false, false, uiScale);
            freePill.Name = "SupportFreeForeverBadge";
            freePill.Margin = new Padding(0, 0, 0, 0);
            headerRow.Controls.Add(titleLbl);
            headerRow.Controls.Add(freePill);
            inner.RowCount++;
            inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inner.Controls.Add(headerRow, 0, inner.RowCount - 1);

            var pref = DeviceSettings.Current;
            var activeBadge = SupporterBadgeVerifier.ResolveActive(pref);

            var descLbl = new Label {
                Name = "SupportDonationDesc",
                Text = String.IsNullOrWhiteSpace(cfg.Description) ? SupportDonationAssets.DefaultDescription : cfg.Description,
                Font = subFont,
                ForeColor = ControlCenterTokens.SecondaryText(palette, dark),
                BackColor = cardSurface,
                AutoSize = true,
                MaximumSize = new Size(Math.Max(S(240), availCardW - S(8)), 0),
                Margin = new Padding(0, 0, 0, S(12))
            };
            bool updatingDescW = false;
            supportCard.SizeChanged += delegate {
                if (updatingDescW) return;
                int w = Math.Max(S(240), supportCard.ClientSize.Width - supportCard.Padding.Horizontal - S(8));
                if (descLbl.MaximumSize.Width != w) {
                    updatingDescW = true;
                    try {
                        descLbl.MaximumSize = new Size(w, 0);
                        inner.PerformLayout();
                    } finally {
                        updatingDescW = false;
                    }
                }
            };
            inner.RowCount++;
            inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inner.Controls.Add(descLbl, 0, inner.RowCount - 1);

            if (activeBadge != null) {
                Color badgeAccent = VisualDesign.HighContrast ? palette.Accent : activeBadge.AccentColor(dark);
                Color bannerTone = (!VisualDesign.HighContrast && activeBadge.IsFounder)
                    ? (dark ? Color.FromArgb(245, 196, 81) : Color.FromArgb(196, 132, 18))
                    : badgeAccent;
                Color bannerFill = VisualDesign.HighContrast ? palette.Selected : ThemePalette.Blend(palette.Card, bannerTone, activeBadge.IsFounder ? (dark ? 28 : 18) : (dark ? 22 : 14));
                Color bannerBorder = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(activeBadge.IsFounder ? (dark ? 160 : 128) : (dark ? 115 : 90), bannerTone);
                float bannerBorderWidth = (!VisualDesign.HighContrast && activeBadge.IsFounder) ? 1.25f : 1f;
                Color bannerCardHost = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;
                var banner = new BufferedPanel {
                    Name = "SupportSupporterBanner",
                    BackColor = bannerFill,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Dock = DockStyle.Fill,
                    Margin = new Padding(0, 0, 0, S(12)),
                    Padding = Sp(14, 10, 14, 10)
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
                        CompactRenderer.Fill(g, rect, bannerFill, 10f);
                        if (!VisualDesign.HighContrast) {
                            using (var sheen = new Pen(Color.FromArgb(dark ? 55 : 42, bannerTone), 1.5f)) {
                                g.DrawLine(sheen, rect.Left + 10f, rect.Top + 1f, rect.Right - 10f, rect.Top + 1f);
                            }
                        }
                        using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 10f))
                        using (var pen = new Pen(bannerBorder, bannerBorderWidth)) {
                            g.DrawPath(pen, p);
                        }
                    } finally {
                        g.Restore(st);
                    }
                };
                string bindingSuffix = activeBadge.RequiresDeviceActivation
                    ? (" · 本机已绑定 " + activeBadge.BoundUsedDevices + "/" + activeBadge.BoundMaxDevices + " 台")
                    : " · 离线兼容生效";
                var bannerLbl = new Label {
                    Name = "SupportSupporterBannerLabel",
                    Dock = DockStyle.Fill,
                    Text = activeBadge.BannerText + bindingSuffix,
                    Font = subBoldFont,
                    ForeColor = VisualDesign.HighContrast ? palette.SelectedForeground : palette.Foreground,
                    BackColor = bannerFill,
                    AutoSize = true,
                    MaximumSize = new Size(Math.Max(S(200), availCardW - S(32)), 0),
                    Margin = Padding.Empty
                };
                bool updatingBannerW = false;
                banner.SizeChanged += delegate {
                    if (updatingBannerW) return;
                    int maxW = Math.Max(S(200), banner.ClientSize.Width - banner.Padding.Horizontal - S(4));
                    if (bannerLbl.MaximumSize.Width != maxW) {
                        updatingBannerW = true;
                        try {
                            bannerLbl.MaximumSize = new Size(maxW, 0);
                            banner.PerformLayout();
                        } finally {
                            updatingBannerW = false;
                        }
                    }
                };
                banner.Controls.Add(bannerLbl);
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(banner, 0, inner.RowCount - 1);
            }

            // Main body: left single WeChat QR tile + right free & 3-tier perks ladder
            var perksPanel = BuildSupportPerksComparisonPanel();
            if (supportAssets != null && supportAssets.IsConfigured && supportAssets.WeChatQr != null) {
                var mainSplit = new BufferedTableLayoutPanel {
                    Name = "SupportMainSplit",
                    Dock = DockStyle.Top,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    ColumnCount = 2,
                    RowCount = 1,
                    BackColor = cardSurface,
                    Margin = new Padding(0, 0, 0, S(10)),
                    Padding = Padding.Empty
                };
                mainSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(244)));
                mainSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                mainSplit.RowStyles.Add(new RowStyle(SizeType.AutoSize));

                var qrCol = new BufferedTableLayoutPanel {
                    Name = "SupportQrRow",
                    Dock = DockStyle.Top,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    ColumnCount = 1,
                    RowCount = 2,
                    BackColor = cardSurface,
                    Margin = new Padding(0, 0, S(14), 0),
                    Padding = Padding.Empty
                };
                qrCol.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                qrCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                qrCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));

                var weChatTile = CreateSupportQrTile(
                    "SupportWeChatQrBox",
                    String.IsNullOrWhiteSpace(cfg.WeChatLabel) ? SupportDonationAssets.DefaultWeChatLabel : cfg.WeChatLabel,
                    "微信扫一扫 · 无需填写备注",
                    Color.FromArgb(7, 193, 96),
                    supportAssets.WeChatQr);
                weChatTile.Margin = Padding.Empty;
                weChatTile.Dock = DockStyle.Top;
                qrCol.Controls.Add(weChatTile, 0, 0);

                var payeeWrap = new BufferedTableLayoutPanel {
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Dock = DockStyle.Top,
                    ColumnCount = 1,
                    RowCount = 2,
                    BackColor = cardSurface,
                    Margin = new Padding(0, S(8), 0, 0),
                    Padding = Padding.Empty
                };
                payeeWrap.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                payeeWrap.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                payeeWrap.RowStyles.Add(new RowStyle(SizeType.AutoSize));

                var payeeLbl = new Label {
                    Name = "SupportDonationPayeeHint",
                    Text = cfg.PayeeHint,
                    Font = subBoldFont,
                    ForeColor = palette.Foreground,
                    BackColor = cardSurface,
                    AutoSize = true,
                    MaximumSize = new Size(S(226), 0),
                    Margin = new Padding(0, 0, 0, S(3))
                };
                var amountsHintLbl = new Label {
                    Name = "SupportAmountsSummary",
                    Text = "微信固定档位：¥1 · ¥5 · ¥6.60 · ¥9.90 · ¥19.90 · ¥50",
                    Font = subFont,
                    ForeColor = ControlCenterTokens.SecondaryText(palette, dark),
                    BackColor = cardSurface,
                    AutoSize = true,
                    MaximumSize = new Size(S(226), 0),
                    Margin = Padding.Empty
                };
                payeeWrap.Controls.Add(payeeLbl, 0, 0);
                payeeWrap.Controls.Add(amountsHintLbl, 0, 1);
                qrCol.Controls.Add(payeeWrap, 0, 1);

                perksPanel.Margin = Padding.Empty;
                mainSplit.Controls.Add(qrCol, 0, 0);
                mainSplit.Controls.Add(perksPanel, 1, 0);

                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(mainSplit, 0, inner.RowCount - 1);
            } else {
                var pendingLbl = new Label {
                    Name = "SupportDonationPending",
                    Text = "微信赞赏二维码暂未配置（维护者放入收款码并重新构建后将在此显示）",
                    Font = subFont,
                    ForeColor = palette.Muted,
                    BackColor = cardSurface,
                    AutoSize = true,
                    MaximumSize = new Size(Math.Max(S(240), availCardW - S(8)), 0),
                    Margin = new Padding(0, 0, 0, S(10))
                };
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(pendingLbl, 0, inner.RowCount - 1);

                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(perksPanel, 0, inner.RowCount - 1);
            }

            if (activeBadge != null) {
                var badgePanel = new BufferedPanel {
                    Name = "SupportSupporterControls",
                    Dock = DockStyle.Top,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = cardSurface,
                    Margin = Sp(0, 10, 0, 0),
                    Padding = Padding.Empty
                };

                var styleRow = new BufferedFlowLayoutPanel {
                    Dock = DockStyle.Top,
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = cardSurface,
                    Margin = Padding.Empty,
                    Padding = Padding.Empty
                };
                var styleLabel = new Label {
                    Text = "勋章样式：",
                    Font = subFont,
                    ForeColor = palette.Muted,
                    BackColor = cardSurface,
                    AutoSize = true,
                    Margin = Sp(0, 6, 6, 4)
                };
                styleRow.Controls.Add(styleLabel);
                for (int i = 0; i < SupporterBadgeVerifier.AllStyles.Length; i++) {
                    string styleId = SupporterBadgeVerifier.AllStyles[i];
                    styleRow.Controls.Add(CreateSupporterStyleButton(styleId, String.Equals(activeBadge.BadgeStyle, styleId, StringComparison.Ordinal)));
                }

                var actionRow = new BufferedFlowLayoutPanel {
                    Dock = DockStyle.Top,
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = cardSurface,
                    Margin = Padding.Empty,
                    Padding = Sp(0, 8, 0, 0)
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
                    BackColor = cardSurface,
                    AutoSize = true,
                    Margin = Sp(0, 6, 16, 4)
                };
                var customizeHonorBtn = CreateActionButton("定制荣誉卡片与质感", delegate { OpenSupporterHonorDialog(); });
                customizeHonorBtn.Name = "CustomizeSupporterHonorButton";
                customizeHonorBtn.Margin = Sp(0, 0, 8, 4);
                var changeTokenBtn = CreateActionButton("更换感谢码", delegate { OpenSupporterTokenDialog(); });
                changeTokenBtn.Name = "ActivateSupporterTokenButton";
                changeTokenBtn.Margin = Sp(0, 0, 8, 4);
                actionRow.Controls.AddRange(new Control[] { showRailToggle, showRailLbl, customizeHonorBtn, changeTokenBtn });
                var qqGroupBtn = CreateActionButton("VIP QQ 群", delegate { OpenSupporterQqGroupDialog(); });
                qqGroupBtn.Name = "OpenSupporterQqGroupButton";
                qqGroupBtn.Margin = Sp(0, 0, 8, 4);
                actionRow.Controls.Add(qqGroupBtn);
                var latestUpgrade = FindLatestSupporterClaimRecord(owner.FeedbackReplies.Store, true);
                if (latestUpgrade != null && !activeBadge.IsFounder) {
                    bool upReady = String.Equals(latestUpgrade.State, "closed", StringComparison.OrdinalIgnoreCase) || HasMaintainerReply(latestUpgrade);
                    long upNum = latestUpgrade.Number;
                    var upStatusBtn = CreateActionButton(upReady ? "领取新档位" : "查看升档进度", delegate { owner.OpenMyFeedback(upNum); }, false, upReady, upReady ? "sparkles" : null);
                    upStatusBtn.Name = "OpenSupporterClaimStatusButton";
                    upStatusBtn.Margin = Sp(0, 0, 8, 4);
                    actionRow.Controls.Add(upStatusBtn);
                }
                if (!activeBadge.IsFounder) {
                    var upgradeBtn = CreateActionButton("补差价升档", delegate { OpenSupporterClaimDialog(true); }, false, true, "sparkles");
                    upgradeBtn.Name = "UpgradeSupporterTierButton";
                    upgradeBtn.Margin = Sp(0, 0, 8, 4);
                    actionRow.Controls.Add(upgradeBtn);
                }
                if (activeBadge.RequiresDeviceActivation) {
                    var unbindBtn = CreateActionButton(unbindingSupporter ? "解绑中…" : "解绑本机名额", delegate { UnbindCurrentSupporterDevice(); });
                    unbindBtn.Name = "UnbindSupporterDeviceButton";
                    unbindBtn.Enabled = !unbindingSupporter;
                    unbindBtn.Margin = Sp(0, 0, 8, 4);
                    actionRow.Controls.Add(unbindBtn);
                }
                var ossHonorBtn = CreateActionButton("开源共创荣誉证", delegate { OpenOpenSourceContributorHonorPreview(); }); // hygiene:allow-cjk
                ossHonorBtn.Name = "OpenSourceContributorHonorButton";
                ossHonorBtn.Margin = Sp(0, 0, 8, 4);
                actionRow.Controls.Add(ossHonorBtn);
                var clearTokenBtn = CreateActionButton("仅清除本地记录", delegate {
                    if (!ConfirmAction(
                        "仅清除本地记录",
                        "清除前请确认已备份感谢码；此操作仅删除本机记录，不会释放电脑绑定名额（换电脑请用「解绑本机名额」）。确定清除吗？")) {
                        return;
                    }
                    if (UpdatePreference(delegate(AudioBindings p) {
                        p.SupporterToken = null;
                        p.SupporterActivationLease = null;
                        p.SupporterLastQqNumber = null;
                        ClearOffline2fa(p);
                        p.SupporterBadgeStyle = null;
                        p.SupporterBadgeTheme = null;
                        p.HideSupporterBadge = false;
                    })) {
                        SyncSupporterRail();
                        ShowNotice("已清除本机支持者记录");
                    }
                });
                clearTokenBtn.Name = "ClearSupporterTokenButton";
                clearTokenBtn.Margin = Sp(0, 0, 0, 4);
                actionRow.Controls.Add(clearTokenBtn);
                badgePanel.Controls.Add(actionRow);
                badgePanel.Controls.Add(styleRow);

                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(badgePanel, 0, inner.RowCount - 1);
            } else {
                string claimCode = CurrentSupporterClaimCode;
                var footBar = new BufferedTableLayoutPanel {
                    Name = "SupporterClaimFooterBar",
                    Dock = DockStyle.Top,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    ColumnCount = 1,
                    RowCount = 2,
                    BackColor = cardSurface,
                    Margin = Sp(0, 4, 0, 0),
                    Padding = Padding.Empty
                };
                footBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                footBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                footBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));

                var claimHintRow = new BufferedFlowLayoutPanel {
                    Name = "SupporterClaimCodeRow",
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = cardSurface,
                    Margin = Padding.Empty,
                    Padding = Padding.Empty
                };
                var claimLbl = new Label {
                    Name = "SupporterClaimCodeLabel",
                    Text = "2 步完成：① 微信扫码赞赏（无需填写备注） → ② 点下方登记按钮填付款信息，审核后可在「我的反馈」一键领取",
                    Font = subFont,
                    ForeColor = ControlCenterTokens.SecondaryText(palette, dark),
                    BackColor = cardSurface,
                    AutoSize = true,
                    MaximumSize = new Size(Math.Max(S(240), availCardW - S(8)), 0),
                    Margin = Sp(0, 6, 8, 4)
                };
                claimHintRow.Controls.Add(claimLbl);
                footBar.Controls.Add(claimHintRow, 0, 0);

                var activateRow = new BufferedFlowLayoutPanel {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = cardSurface,
                    Margin = Sp(0, 8, 0, 0),
                    Padding = Padding.Empty
                };
                var claimBtn = CreateActionButton("已赞赏？登记领取感谢码", delegate { OpenSupporterClaimDialog(); }, false, true, "sparkles");
                claimBtn.Name = "ClaimSupporterTokenButton";
                claimBtn.Margin = Sp(0, 0, 8, 4);
                activateRow.Controls.Add(claimBtn);
                var latestClaim = FindLatestSupporterClaimRecord(owner.FeedbackReplies.Store, false);
                if (latestClaim != null) {
                    bool claimReady = String.Equals(latestClaim.State, "closed", StringComparison.OrdinalIgnoreCase) || HasMaintainerReply(latestClaim);
                    long claimNum = latestClaim.Number;
                    var claimStatusBtn = CreateActionButton(claimReady ? "一键领取感谢码" : "查看登记进度", delegate { owner.OpenMyFeedback(claimNum); }, false, claimReady, claimReady ? "sparkles" : null);
                    claimStatusBtn.Name = "OpenSupporterClaimStatusButton";
                    claimStatusBtn.Margin = Sp(0, 0, 8, 4);
                    activateRow.Controls.Add(claimStatusBtn);
                }
                var activateBtn = CreateActionButton("已有感谢码？点此激活", delegate { OpenSupporterTokenDialog(); });
                activateBtn.Name = "ActivateSupporterTokenButton";
                activateBtn.Margin = Sp(0, 0, 8, 4);
                activateRow.Controls.Add(activateBtn);
                var ossHonorBtn = CreateActionButton("开源共创荣誉证", delegate { OpenOpenSourceContributorHonorPreview(); }); // hygiene:allow-cjk
                ossHonorBtn.Name = "OpenSourceContributorHonorButton";
                ossHonorBtn.Margin = Sp(0, 0, 0, 4);
                activateRow.Controls.Add(ossHonorBtn);
                footBar.Controls.Add(activateRow, 0, 1);

                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(footBar, 0, inner.RowCount - 1);
            }

            supportCard.Controls.Add(inner);
            return supportCard;
        }

        // Light mode darkens the tier accent until the price is readable (>= 5:1) on its tinted pill.
        internal static Color TierPillForeground(Color accent, Color surface, bool dark) {
            if (dark) return ThemePalette.Blend(accent, Color.White, 85);
            Color pill = ThemePalette.Blend(surface, accent, 28);
            for (int a = 0; a < 255; a += 8) {
                Color ink = ThemePalette.Blend(accent, Color.Black, a);
                if (UpdateBadge.Contrast(ink, pill) >= 5.0) return ink;
            }
            return Color.Black;
        }

        Control BuildSupportPerksComparisonPanel() {
            Color cardSurface = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;
            int availTierW = (pageHost != null && !pageHost.IsDisposed && pageHost.ClientSize.Width > S(520))
                ? Math.Max(S(240), pageHost.ClientSize.Width - pageHost.Padding.Horizontal - S(320))
                : S(460);
            var stack = new BufferedTableLayoutPanel {
                Name = "SupportPerksComparisonPanel",
                Dock = DockStyle.Top,
                ColumnCount = 1,
                RowCount = 3,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = cardSurface,
                Margin = new Padding(0, 0, 0, S(10)),
                Padding = Padding.Empty
            };
            stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int r = 0; r < 3; r++) stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            Color cardHost = cardSurface;
            Color freeBg = VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(palette.Card, palette.Border, dark ? 22 : 13);
            Color freeBorder = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 112 : 84, palette.Border);
            Color supAccent = VisualDesign.HighContrast ? palette.Accent : (dark ? Color.FromArgb(94, 234, 212) : Color.FromArgb(13, 148, 136));
            Color coffeeAccent = VisualDesign.HighContrast ? palette.Accent : (dark ? Color.FromArgb(245, 166, 62) : Color.FromArgb(196, 104, 16));
            Color founderAccent = VisualDesign.HighContrast ? palette.Accent : (dark ? Color.FromArgb(245, 196, 81) : Color.FromArgb(186, 126, 16));

            Func<string, string, string, string, string, string, string, Color, Color, Color, int, Control> makeTierBox = delegate(string name, string tierKey, string fallbackIconId, string titleText, string amountTag, string extraTag, string descText, Color accent, Color bg, Color border, int bottomGap) {
                bool isMetallicTier = accent != Color.Empty;
                var box = new BufferedPanel {
                    Name = name,
                    Dock = DockStyle.Fill,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    MinimumSize = new Size(0, S(38)),
                    BackColor = bg,
                    Padding = Sp(45, 5, 11, 5),
                    Margin = new Padding(0, 0, 0, S(bottomGap))
                };
                box.Paint += delegate(object sender, PaintEventArgs e) {
                    var g = e.Graphics;
                    g.Clear(cardHost);
                    float cs = ControlCenterTokens.ScaleFor(box, uiScale);
                    var st = g.Save();
                    g.ScaleTransform(cs, cs);
                    try {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        float lw = Math.Max(4f, box.Width / cs - 1f);
                        float lh = Math.Max(4f, box.Height / cs - 1f);
                        var rect = new RectangleF(0.5f, 0.5f, lw, lh);
                        using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 9f)) {
                            using (var fb = new SolidBrush(bg)) g.FillPath(fb, p);
                            // Soft top-right corner ambient glow (clipped strictly inside the rounded card)
                            if (!VisualDesign.HighContrast && isMetallicTier) {
                                var clipSt = g.Save();
                                try {
                                    g.SetClip(p, CombineMode.Intersect);
                                    float glowRx = Math.Max(48f, lw * 0.42f);
                                    float glowRy = Math.Max(34f, lh * 0.85f);
                                    var glowRect = new RectangleF(rect.Right - glowRx * 1.15f, rect.Top - glowRy * 0.42f, glowRx * 1.75f, glowRy * 1.55f);
                                    using (var gp = new GraphicsPath()) {
                                        gp.AddEllipse(glowRect);
                                        using (var pgb = new PathGradientBrush(gp)) {
                                            pgb.CenterColor = Color.FromArgb(dark ? 44 : 26, accent);
                                            pgb.SurroundColors = new[] { Color.Transparent };
                                            g.FillPath(pgb, gp);
                                        }
                                    }
                                    // Subtle top specular hairline
                                    using (var topRim = new Pen(Color.FromArgb(dark ? 42 : 120, ThemePalette.Blend(accent, Color.White, 165)), 1f)) {
                                        g.DrawLine(topRim, rect.X + 9f, rect.Y + 0.9f, rect.Right - 9f, rect.Y + 0.9f);
                                    }
                                } finally { g.Restore(clipSt); }
                            }
                            // 1px full-perimeter metallic tinted hairline border (replaces legacy left thick stripe)
                            if (VisualDesign.HighContrast || !isMetallicTier) {
                                using (var pen = new Pen(border, 1f)) g.DrawPath(pen, p);
                            } else {
                                Color edgeHi = Color.FromArgb(dark ? 168 : 140, ThemePalette.Blend(accent, Color.White, dark ? 90 : 30));
                                Color edgeMid = Color.FromArgb(dark ? 78 : 66, accent);
                                Color edgeLo = Color.FromArgb(dark ? 112 : 90, border);
                                using (var borderBrush = new LinearGradientBrush(rect, edgeHi, edgeLo, 145f)) {
                                    var cb = new ColorBlend(3);
                                    cb.Positions = new[] { 0f, 0.48f, 1f };
                                    cb.Colors = new[] { edgeHi, edgeMid, edgeLo };
                                    borderBrush.InterpolationColors = cb;
                                    using (var pen = new Pen(borderBrush, 1f)) g.DrawPath(pen, p);
                                }
                            }
                        }
                        float badgeSize = 26f;
                        float badgeY = Math.Max(5f, (lh - badgeSize) / 2f);
                        var iconRect = new RectangleF(10f, badgeY, badgeSize, badgeSize);
                        if (!UiV2Assets.Shared.TryDraw(g, "b1-titanium-18-" + tierKey + "-2x", iconRect)) {
                            Color fallbackColor = VisualDesign.HighContrast ? SystemColors.WindowText : (isMetallicTier ? accent : palette.Foreground);
                            VectorIconRegistry.Draw(g, fallbackIconId, RectangleF.Inflate(iconRect, -3f, -3f), fallbackColor, VisualDesign.HighContrast ? IconRenderMode.Outline : IconRenderMode.Duotone);
                        }
                    } finally { g.Restore(st); }
                };

                var tbl = new BufferedTableLayoutPanel {
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Dock = DockStyle.Fill,
                    ColumnCount = 1,
                    RowCount = 2,
                    BackColor = bg,
                    Margin = Padding.Empty,
                    Padding = Padding.Empty
                };
                tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                tbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                tbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));

                var headerRow = new BufferedTableLayoutPanel {
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Dock = DockStyle.Fill,
                    ColumnCount = 2,
                    RowCount = 1,
                    BackColor = bg,
                    Margin = new Padding(0, 0, 0, S(2)),
                    Padding = Padding.Empty
                };
                headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                headerRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

                var topLine = new BufferedFlowLayoutPanel {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = false,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Dock = DockStyle.Fill,
                    BackColor = bg,
                    Margin = Padding.Empty,
                    Padding = Padding.Empty
                };
                var headLbl = new Label {
                    Text = titleText,
                    Font = subBoldFont,
                    ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : (accent == Color.Empty ? palette.Foreground : ThemePalette.Blend(palette.Foreground, accent, dark ? 42 : 55)),
                    BackColor = bg,
                    UseMnemonic = false,
                    AutoSize = true,
                    Margin = new Padding(0, S(1), S(8), 0)
                };
                topLine.Controls.Add(headLbl);
                if (!isMetallicTier && !String.IsNullOrEmpty(amountTag)) {
                    var amtLbl = new Label {
                        Text = amountTag,
                        Font = subBoldFont,
                        ForeColor = VisualDesign.HighContrast ? palette.Accent : accent,
                        BackColor = bg,
                        AutoSize = true,
                        Margin = new Padding(0, S(1), S(8), 0)
                    };
                    topLine.Controls.Add(amtLbl);
                }
                if (!String.IsNullOrEmpty(extraTag)) {
                    var tagLbl = new Label {
                        Text = extraTag,
                        Font = subFont,
                        ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : ControlCenterTokens.SecondaryText(palette, dark),
                        BackColor = bg,
                        AutoSize = true,
                        Margin = new Padding(0, S(1), 0, 0)
                    };
                    topLine.Controls.Add(tagLbl);
                }
                headerRow.Controls.Add(topLine, 0, 0);

                if (isMetallicTier && !String.IsNullOrEmpty(amountTag)) {
                    var pillCtrl = new BufferedPanel {
                        Name = name + "Badge",
                        Text = amountTag,
                        AccessibleName = amountTag,
                        BackColor = bg,
                        Margin = new Padding(S(8), 0, 0, 0),
                        Padding = Padding.Empty,
                        Anchor = AnchorStyles.Top | AnchorStyles.Right
                    };
                    int pillWpx;
                    using (var mb = new Bitmap(1, 1))
                    using (var mg = Graphics.FromImage(mb)) {
                        pillWpx = S((int)Math.Ceiling(Math.Max(46f, CompactRenderer.MeasureSingleLineWidth(mg, amountTag, 10.5f, true) + 16f)));
                    }
                    pillCtrl.Size = new Size(pillWpx, S(18));
                    pillCtrl.Paint += delegate(object ps, PaintEventArgs pe) {
                        var pg = pe.Graphics;
                        pg.Clear(bg);
                        float pcs = ControlCenterTokens.ScaleFor(pillCtrl, uiScale);
                        var pst = pg.Save();
                        pg.ScaleTransform(pcs, pcs);
                        try {
                            pg.SmoothingMode = SmoothingMode.AntiAlias;
                            float pw = Math.Max(4f, pillCtrl.Width / pcs - 1f);
                            float ph = Math.Max(4f, pillCtrl.Height / pcs - 1f);
                            var pr = new RectangleF(0.5f, 0.5f, pw, ph);
                            Color pillBg = VisualDesign.HighContrast ? SystemColors.Window : Color.FromArgb(dark ? 48 : 28, accent);
                            Color pillBorder = VisualDesign.HighContrast ? palette.Accent : Color.FromArgb(dark ? 156 : 122, accent);
                            Color pillFg = VisualDesign.HighContrast ? palette.Accent : TierPillForeground(accent, bg, dark);
                            CompactRenderer.Fill(pg, pr, pillBg, ph / 2f);
                            using (var pp = VisualDesign.RoundRect(pr.X, pr.Y, pr.Width, pr.Height, ph / 2f))
                            using (var ppen = new Pen(pillBorder, 1f)) pg.DrawPath(ppen, pp);
                            CompactRenderer.DrawLabel(pg, amountTag, pr, 10.5f, true, pillFg, StringAlignment.Center, StringTrimming.None);
                        } finally { pg.Restore(pst); }
                    };
                    headerRow.Controls.Add(pillCtrl, 1, 0);
                }

                var bodyLbl = new Label {
                    Text = descText,
                    Font = subFont,
                    ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : secondary,
                    BackColor = bg,
                    UseMnemonic = false,
                    AutoSize = true,
                    MaximumSize = new Size(Math.Max(S(160), availTierW - S(40)), 0),
                    Margin = Padding.Empty
                };
                bool updatingBodyW = false;
                box.SizeChanged += delegate {
                    if (updatingBodyW) return;
                    int maxW = Math.Max(S(160), box.ClientSize.Width - box.Padding.Horizontal - S(6));
                    if (bodyLbl.MaximumSize.Width != maxW) {
                        updatingBodyW = true;
                        try {
                            bodyLbl.MaximumSize = new Size(maxW, 0);
                            tbl.PerformLayout();
                            box.PerformLayout();
                        } finally {
                            updatingBodyW = false;
                        }
                    }
                };
                tbl.Controls.Add(headerRow, 0, 0);
                tbl.Controls.Add(bodyLbl, 0, 1);
                box.Controls.Add(tbl);
                return box;
            };

            var freeBox = makeTierBox(
                "SupportPerksFree",
                "free",
                "check-circle",
                "✓ 永久免费核心功能",
                "¥0",
                "",
                "全品类外设电量读取 · 托盘/任务栏/桌面组件 · 自定义真机图墙 · DPI 与音源切换 · 备份迁移 · Webhook 推送 · 场景自动联动",
                Color.Empty, freeBg, freeBorder, 6);

            var supWrap = new BufferedTableLayoutPanel {
                Name = "SupportPerksSupporter",
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = cardSurface,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            supWrap.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int r = 0; r < 3; r++) supWrap.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            supWrap.Controls.Add(makeTierBox(
                "SupportTierSupporter",
                "supporter",
                "battery-ok",
                "支持者",
                "¥1 / ¥5 / ¥6.60",
                "最多绑定 3 台设备",
                Localization.T("support.tier.supporter.desc", "6 套典藏皮肤 · 3 个 AI 皮肤槽 · 无水印海报与 4 款底纹 · 墨晶装备展匣与经典像素伴侣 · 专属群称号"),
                supAccent,
                VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(palette.Card, supAccent, dark ? 15 : 9),
                VisualDesign.HighContrast ? palette.Accent : Color.FromArgb(dark ? 95 : 75, supAccent),
                5), 0, 0);

            supWrap.Controls.Add(makeTierBox(
                "SupportTierCoffee",
                "coffee_tier",
                "bolt",
                "咖啡支持者（推荐）",
                "¥9.90",
                "最多绑定 3 台设备",
                Localization.T("support.tier.coffee.desc", "含支持者权益 · 一键高速直连更新 · 机械翻页牌/撞色海报皮肤（共 22 套）· 无限 AI 槽位 · 翻页钟/双针电量表/声学控台 · 立体荣誉证与操作音效"),
                coffeeAccent,
                VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(palette.Card, coffeeAccent, dark ? 18 : 11),
                VisualDesign.HighContrast ? palette.Accent : Color.FromArgb(dark ? 115 : 92, coffeeAccent),
                5), 0, 1);

            supWrap.Controls.Add(makeTierBox(
                "SupportTierFounder",
                "founder",
                "sun",
                Localization.T("support.tier.founder.title", "核心赞助者（曜金顶配）"),
                "¥19.90 / ¥50",
                "最多绑定 5 台设备",
                Localization.T("support.tier.founder.desc", "含咖啡权益 · 香槟声学/全息棱镜皮肤（全量 24 套）· 曜金火漆印章/全彩像素猫猫/曜金装备展匣/大师音效 · 优先更新通道与三倍许愿票"),
                founderAccent,
                VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(palette.Card, founderAccent, dark ? 22 : 14),
                VisualDesign.HighContrast ? palette.Accent : Color.FromArgb(dark ? 140 : 110, founderAccent),
                0), 0, 2);

            var quotaNote = new Label {
                Name = "SupportActivationPolicyNote",
                Text = "注：新感谢码首次激活需联网绑定本机名额，绑定后纯离线生效；支持每 90 天自助换机解绑 1 次（已发放的老码继续纯离线兼容）。",
                Font = subFont,
                ForeColor = ControlCenterTokens.SecondaryText(palette, dark),
                BackColor = cardSurface,
                AutoSize = true,
                MaximumSize = new Size(availTierW, 0),
                Margin = new Padding(0, S(6), 0, 0)
            };
            bool updatingQuotaW = false;
            stack.SizeChanged += delegate {
                if (updatingQuotaW) return;
                int maxW = Math.Max(S(160), stack.ClientSize.Width - S(4));
                if (quotaNote.MaximumSize.Width != maxW) {
                    updatingQuotaW = true;
                    try {
                        quotaNote.MaximumSize = new Size(maxW, 0);
                        stack.PerformLayout();
                    } finally {
                        updatingQuotaW = false;
                    }
                }
            };

            stack.Controls.Add(freeBox, 0, 0);
            stack.Controls.Add(supWrap, 0, 1);
            stack.Controls.Add(quotaNote, 0, 2);
            return stack;
        }

        Control CreateSupporterStyleButton(string styleId, bool selected) {
            var btn = CreateActionButton(SupporterBadgeVerifier.LabelForStyle(styleId), delegate(object sender, EventArgs e) {
                var source = sender as Control;
                bool hadFocus = source != null && source.Focused;
                if (UpdatePreference(delegate(AudioBindings p) { p.SupporterBadgeStyle = styleId; })) {
                    ShowNotice("已切换支持者勋章样式：" + SupporterBadgeVerifier.LabelForStyle(styleId));
                    // The page was rebuilt; keep keyboard users on the badge they just picked.
                    if (hadFocus) {
                        var rebuilt = pageHost.Controls.Find("SupporterStyle_" + styleId, true);
                        if (rebuilt.Length > 0) rebuilt[0].Focus();
                    }
                }
            }, false, selected, styleId);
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

            var tile = new BufferedTableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 3,
                BackColor = surfaceColor,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            tile.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            tile.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            tile.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            tile.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            int plateSize = S(164);
            int boxSize = S(148);
            int innerPad = Math.Max(2, (plateSize - boxSize) / 2);
            var whiteWrap = new BufferedPanel {
                BackColor = Color.White,
                Size = new Size(plateSize, plateSize),
                Anchor = AnchorStyles.None,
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

            var brandRow = new BufferedFlowLayoutPanel {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = surfaceColor,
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
                BackColor = surfaceColor,
                AutoSize = true,
                Margin = Padding.Empty
            };
            brandRow.Controls.Add(brandDot);
            brandRow.Controls.Add(caption);

            var scanHint = new Label {
                Text = scanHintText,
                Font = subFont,
                ForeColor = ControlCenterTokens.SecondaryText(pal, isDark),
                BackColor = surfaceColor,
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

    // 赞赏感谢码免登录登记弹窗：仅微信赞赏通道，匹配 6 挡固定金额与实时权益预览，支持拖拽或 Ctrl+V 附付款截图（去 EXIF）。
    internal sealed class SupporterClaimDialog : ThemedDialog {
        static readonly string[] AmountLabels = { "¥1", "¥5", "¥6.60", "¥9.90", "¥19.90", "¥50", "其他金额" };
        static readonly string[] AmountIds = { "1", "5", "660", "990", "1990", "50", "other" };

        sealed class AmountPill : Control {
            readonly ThemePalette pal;
            readonly bool isDark;
            readonly Color accent;
            bool hovered;
            bool selected;
            internal readonly string AmountLabel;

            internal bool Selected {
                get { return selected; }
                set {
                    if (selected == value) return;
                    selected = value;
                    Invalidate();
                }
            }

            internal AmountPill(string name, string text, ThemePalette palette, bool dark, Color accentColor, string accessiblePrefix = "赞赏金额 ") {
                Name = name;
                Text = text;
                AmountLabel = text;
                AccessibleName = (accessiblePrefix ?? "") + text;
                AccessibleRole = AccessibleRole.RadioButton;
                pal = palette;
                isDark = dark;
                accent = accentColor;
                Cursor = Cursors.Hand;
                TabStop = true;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            }

            protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { hovered = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
            protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
            protected override void OnKeyDown(KeyEventArgs e) {
                if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) {
                    OnClick(EventArgs.Empty);
                    e.Handled = true;
                    return;
                }
                base.OnKeyDown(e);
            }

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                Color host = Parent != null ? Parent.BackColor : pal.Card;
                g.Clear(host);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                var rect = new RectangleF(1f, 1f, Math.Max(4f, Width - 2f), Math.Max(4f, Height - 2f));
                Color fill;
                Color border;
                Color textColor;
                float bw = selected ? 1.4f : 1f;
                if (VisualDesign.HighContrast) {
                    fill = selected ? pal.Selected : SystemColors.Window;
                    border = selected ? pal.Accent : SystemColors.WindowText;
                    textColor = selected ? pal.SelectedForeground : SystemColors.WindowText;
                } else if (selected) {
                    fill = ThemePalette.Blend(pal.Card, accent, isDark ? 36 : 20);
                    border = Color.FromArgb(isDark ? 215 : 190, accent);
                    textColor = ThemePalette.Blend(pal.Foreground, accent, isDark ? 38 : 50);
                } else if (hovered) {
                    fill = ThemePalette.Blend(pal.Card, accent, isDark ? 16 : 9);
                    border = Color.FromArgb(isDark ? 130 : 105, accent);
                    textColor = pal.Foreground;
                } else {
                    fill = pal.RaisedSurface;
                    border = Color.FromArgb(isDark ? 115 : 92, pal.Border);
                    textColor = pal.Foreground;
                }
                CompactRenderer.Fill(g, rect, fill, 8f);
                using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 8f))
                using (var pen = new Pen(border, bw)) {
                    g.DrawPath(pen, p);
                }
                if (Focused && ShowFocusCues) {
                    CompactRenderer.FocusRing(g, rect, pal.Accent, 8f, 1f);
                }
                var txtRect = new Rectangle(0, 0, Width, Height);
                TextRenderer.DrawText(g, Text, Font, txtRect, textColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }
        }

        readonly ThemePalette palette;
        readonly bool dark;
        readonly string claimCode;
        readonly FeedbackStore feedbackStore;
        Font pillBoldFont;
        readonly float pillFontPx;
        readonly TableLayoutPanel formGrid, modeGrid, upgradeGrid, oldTierGrid, amountGrid;
        readonly TextBox nickBox;
        readonly TextBox payerBox;
        readonly Label amountRowLbl;
        readonly AmountPill modeNewPill;
        readonly AmountPill modeUpgradePill;
        readonly Control upgradeExtraRow;
        readonly AmountPill oldTierSupporterPill;
        readonly AmountPill oldTierCoffeePill;
        readonly TextBox oldQqBox;
        readonly AmountPill[] amountPills;
        readonly BufferedPanel tierPreviewCard;
        readonly Label tierPreviewLbl;
        readonly TextBox payTimeBox;
        readonly TextBox codeBox;
        readonly FeedbackImageStrip imageStrip;
        readonly Label statusLbl;
        readonly ThemedButton submitBtn;
        readonly ThemedButton redactBtn;
        bool isUpgradeMode;
        string selectedOldTier = "支持者";
        string selectedAmount = "";
        Color previewAccent = Color.FromArgb(7, 193, 96);
        bool submitting;
        string privacyWarnedFingerprint;

        // 测试注入：(解码后的原图, 序号, 总数) -> 打码后的新图（null 表示跳过），避免单元测试弹出模态窗口。
        internal static Func<Bitmap, int, int, Bitmap> RedactionEditorOverride;

        internal bool ClaimGraceGranted { get; private set; }
        internal string ClaimGraceMessage { get; private set; }

        internal bool IsUpgradeMode {
            get { return isUpgradeMode; }
        }

        internal void SetUpgradeMode(bool upgrade) {
            isUpgradeMode = upgrade;
            if (modeNewPill != null) modeNewPill.Selected = !upgrade;
            if (modeUpgradePill != null) modeUpgradePill.Selected = upgrade;
            if (amountRowLbl != null) amountRowLbl.Text = upgrade ? "补差金额" : "赞赏金额";
            if (upgradeExtraRow != null) upgradeExtraRow.Visible = upgrade;
            UpdateTierPreview();
            if (!IsDisposed) {
                PerformLayout();
                FitToWorkingArea(false);
            }
        }

        internal void SelectOldTier(string tierLabel) {
            selectedOldTier = String.Equals((tierLabel ?? "").Trim(), "咖啡支持者", StringComparison.Ordinal) ? "咖啡支持者" : "支持者";
            if (oldTierSupporterPill != null) oldTierSupporterPill.Selected = (selectedOldTier == "支持者");
            if (oldTierCoffeePill != null) oldTierCoffeePill.Selected = (selectedOldTier == "咖啡支持者");
        }

        internal string SelectedAmountLabel {
            get { return selectedAmount; }
        }

        internal void SelectAmount(string label) {
            string clean = (label ?? "").Trim();
            string matched = "";
            for (int i = 0; i < AmountLabels.Length; i++) {
                if (String.Equals(AmountLabels[i], clean, StringComparison.OrdinalIgnoreCase)) {
                    matched = AmountLabels[i];
                    break;
                }
            }
            selectedAmount = matched;
            if (amountPills != null) {
                for (int i = 0; i < amountPills.Length; i++) {
                    amountPills[i].Selected = (amountPills[i].AmountLabel == selectedAmount);
                }
            }
            UpdateTierPreview();
            if (!IsDisposed) {
                PerformLayout();
                FitToWorkingArea(false);
            }
        }

        internal static string BuildClaimDescription(string code, string displayNick, string channel, string payerName, string amountTier, string payTime, string appVersion) {
            return BuildClaimDescription(code, displayNick, channel, payerName, amountTier, payTime, appVersion, false, "", "");
        }

        internal static string BuildClaimDescription(string code, string displayNick, string channel, string payerName, string amountTier, string payTime, string appVersion, bool isUpgrade, string oldTier, string oldQq) {
            string safeCode = (code ?? "").Trim().ToUpperInvariant();
            string safeNick = (displayNick ?? "").Trim();
            string safeChannel = String.IsNullOrWhiteSpace(channel) ? "微信" : channel.Trim();
            string safePayer = (payerName ?? "").Trim();
            string safeAmount = (amountTier ?? "").Trim();
            string safeTime = (payTime ?? "").Trim();
            string safeVer = (appVersion ?? "").Trim();
            string payerLine = safeChannel == "微信"
                ? ("付款微信名：" + (safePayer.Length > 0 ? safePayer : "未填写"))
                : ("付款方：" + (safePayer.Length > 0 ? safePayer : "未填写"));
            if (isUpgrade) {
                string safeOldTier = String.IsNullOrWhiteSpace(oldTier) ? "支持者" : oldTier.Trim();
                string safeOldQq = (oldQq ?? "").Trim();
                bool qqValid = safeOldQq.Length >= 5 && safeOldQq.Length <= 16 && System.Text.RegularExpressions.Regex.IsMatch(safeOldQq, @"^\d+$");
                var sb = new System.Text.StringBuilder();
                sb.Append("[赞赏升档登记][").Append(safeCode).Append("]\r\n")
                  .Append("登记类型：补差价升档\r\n")
                  .Append("原档位：").Append(safeOldTier).Append("\r\n");
                if (qqValid) {
                    sb.Append("原绑定QQ：").Append(safeOldQq).Append("\r\n");
                }
                sb.Append("昵称：").Append(safeNick).Append("\r\n")
                  .Append(payerLine).Append("\r\n")
                  .Append("渠道：").Append(safeChannel).Append("\r\n")
                  .Append("赞赏金额：").Append(safeAmount.Length > 0 ? safeAmount : "未选择").Append("\r\n")
                  .Append("暗号：").Append(safeCode).Append("\r\n")
                  .Append("付款时间：").Append(safeTime.Length > 0 ? safeTime : "未填写").Append("\r\n")
                  .Append("版本：").Append(safeVer);
                return sb.ToString();
            }
            return "[赞赏感谢码登记][" + safeCode + "]\r\n"
                + "昵称：" + safeNick + "\r\n"
                + payerLine + "\r\n"
                + "渠道：" + safeChannel + "\r\n"
                + "赞赏金额：" + (safeAmount.Length > 0 ? safeAmount : "未选择") + "\r\n"
                + "暗号：" + safeCode + "\r\n"
                + "付款时间：" + (safeTime.Length > 0 ? safeTime : "未填写") + "\r\n"
                + "版本：" + safeVer;
        }

        sealed class ClaimImageSection : ThemedSection {
            readonly FeedbackImageStrip strip;
            internal ClaimImageSection(DialogTheme theme, FeedbackImageStrip strip) : base(theme) {
                this.strip = strip;
                strip.Dock = DockStyle.Fill;
                Controls.Add(strip);
                AutoSizeMode = AutoSizeMode.GrowAndShrink;
                AutoSize = true;
            }
            public override Size GetPreferredSize(Size proposedSize) {
                if (strip == null) return base.GetPreferredSize(proposedSize);
                int width = proposedSize.Width > 0 ? proposedSize.Width : Width;
                int innerWidth = Math.Max(1, width - Padding.Horizontal);
                return new Size(width, strip.GetPreferredSize(new Size(innerWidth, 0)).Height + Padding.Vertical);
            }
        }

        internal SupporterClaimDialog(
            ThemePalette palette,
            bool dark,
            string claimCode,
            FeedbackStore feedbackStore,
            bool startInUpgradeMode = false,
            string initialOldTier = null,
            string initialNickname = null,
            string initialOldQq = null)
            : base(dark) {
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            this.claimCode = String.IsNullOrWhiteSpace(claimCode) ? SupporterBadgeVerifier.GenerateClaimCode() : claimCode.Trim();
            this.feedbackStore = feedbackStore;

            Text = "登记领取支持者感谢码";
            Name = "SupporterClaimDialog";
            ClientSize = new Size(560, 686);
            BackColor = this.palette.WindowBackground;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            AllowDrop = true;
            StartPosition = FormStartPosition.CenterParent;
            HandleCreated += delegate { ThemedTitleBar.Apply(Handle, Theme, this.palette.WindowBackground); };

            // Pixel units, so the DPI pass below controls the size on every monitor.
            pillFontPx = Font.Size * 96f / 72f;
            pillBoldFont = new Font(Font.FontFamily, pillFontPx, FontStyle.Bold, GraphicsUnit.Pixel);

            Color weChatGreen = Color.FromArgb(7, 193, 96);
            Color winBg = this.palette.WindowBackground;
            Color cardBg = this.palette.Card;
            Color hFill = VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(cardBg, weChatGreen, dark ? 18 : 10);
            Color hBorder = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 115 : 88, weChatGreen);

            var root = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                Padding = new Padding(22, 16, 22, 10),
                BackColor = winBg
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            // 1. Top WeChat emerald header card
            var headCard = new BufferedPanel {
                Name = "ClaimWeChatHeaderCard",
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = hFill,
                Padding = new Padding(VisualDesign.HighContrast ? 14 : 28, 11, 14, 11),
                Margin = new Padding(0, 0, 0, 12)
            };
            headCard.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(winBg);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new RectangleF(0.5f, 0.5f, Math.Max(4f, headCard.Width - 1f), Math.Max(4f, headCard.Height - 1f));
                CompactRenderer.Fill(g, rect, hFill, 10f);
                if (!VisualDesign.HighContrast) {
                    using (var dot = new SolidBrush(weChatGreen)) {
                        g.FillEllipse(dot, rect.Left + 12f, rect.Top + 16f, 8f, 8f);
                    }
                }
                using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 10f))
                using (var pen = new Pen(hBorder, 1f)) {
                    g.DrawPath(pen, p);
                }
            };
            var headInner = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = hFill,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            headInner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            headInner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            headInner.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var headTitle = Caption("微信赞赏核对登记 · 收款方：胖子不会水", true, false);
            headTitle.BackColor = hFill;
            headTitle.ForeColor = this.palette.Foreground;
            headTitle.Margin = new Padding(0, 0, 0, 4);
            var headSub = Caption("微信赞赏码不支持付款备注且双方单号后 6 位不同；请填写付款微信昵称、点选实际赞赏金额并核对付款时间（强烈建议 Ctrl+V 粘贴账单截图，核对最快）。付款昵称、金额、时间与截图仅存入维护者私密核验区，不在公开页面展示。确认后感谢码会回复到「我的反馈」，一键即可激活。", false, true);
            headSub.Name = "ClaimChannelGuideLabel";
            headSub.BackColor = hFill;
            headSub.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            headSub.MaximumSize = new Size(468, 0);
            headSub.Margin = Padding.Empty;
            headCard.SizeChanged += delegate {
                int w = Math.Max(220, headCard.ClientSize.Width - headCard.Padding.Horizontal - 4);
                if (headSub.MaximumSize.Width != w) headSub.MaximumSize = new Size(w, 0);
            };
            headInner.Controls.Add(headTitle, 0, 0);
            headInner.Controls.Add(headSub, 0, 1);
            headCard.Controls.Add(headInner);
            root.Controls.Add(headCard, 0, 0);

            // 2. Form card (opaque cardBg rounded panel so ThemedButton children never inherit Transparent)
            var formCard = new BufferedPanel {
                Name = "ClaimFormCard",
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = cardBg,
                Padding = new Padding(16, 14, 16, 14),
                Margin = new Padding(0, 0, 0, 10)
            };
            formCard.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(winBg);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new RectangleF(0.5f, 0.5f, Math.Max(4f, formCard.Width - 1f), Math.Max(4f, formCard.Height - 1f));
                CompactRenderer.Fill(g, rect, cardBg, 10f);
                Color fBorder = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 115 : 88, this.palette.Border);
                using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 10f))
                using (var pen = new Pen(fBorder, 1f)) {
                    g.DrawPath(pen, p);
                }
            };
            var grid = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 8,
                BackColor = cardBg,
                Margin = Padding.Empty
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 106f));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int r = 0; r < 8; r++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var lMode = Caption("登记类型", false, false);
            lMode.BackColor = cardBg;
            lMode.Margin = new Padding(0, 8, 8, 8);
            var modeRow = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = cardBg,
                Margin = new Padding(0, 0, 0, 8)
            };
            modeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            modeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            modeRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            modeNewPill = new AmountPill("ClaimModeNew", "首次赞赏", this.palette, dark, weChatGreen, "登记类型 ") {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 6, 0),
                Font = pillBoldFont,
                Selected = true
            };
            modeUpgradePill = new AmountPill("ClaimModeUpgrade", "补差价升档", this.palette, dark, Color.FromArgb(245, 166, 62), "登记类型 ") {
                Dock = DockStyle.Fill,
                Margin = Padding.Empty,
                Font = pillBoldFont,
                Selected = false
            };
            modeNewPill.Click += delegate { SetUpgradeMode(false); };
            modeUpgradePill.Click += delegate { SetUpgradeMode(true); };
            modeRow.Controls.Add(modeNewPill, 0, 0);
            modeRow.Controls.Add(modeUpgradePill, 1, 0);
            grid.Controls.Add(lMode, 0, 0);
            grid.Controls.Add(modeRow, 1, 0);

            var upgradePanel = new TableLayoutPanel {
                Name = "ClaimUpgradeRow",
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 3,
                RowCount = 1,
                BackColor = cardBg,
                Margin = new Padding(0, 0, 0, 8),
                Visible = false
            };
            upgradePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 102f));
            upgradePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 186f));
            upgradePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            upgradePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var lOldTier = Caption("原档位 / QQ", false, false);
            lOldTier.BackColor = cardBg;
            lOldTier.Margin = new Padding(0, 8, 8, 0);
            var oldTierRow = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = cardBg,
                Margin = new Padding(0, 0, 8, 0)
            };
            oldTierRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44f));
            oldTierRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56f));
            oldTierRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            oldTierSupporterPill = new AmountPill("ClaimOldTierSupporter", "支持者", this.palette, dark, dark ? Color.FromArgb(94, 234, 212) : Color.FromArgb(13, 148, 136), "原档位 ") {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 4, 0),
                Font = Font,
                Selected = true
            };
            oldTierCoffeePill = new AmountPill("ClaimOldTierCoffee", "咖啡支持者", this.palette, dark, dark ? Color.FromArgb(245, 166, 62) : Color.FromArgb(196, 104, 16), "原档位 ") {
                Dock = DockStyle.Fill,
                Margin = Padding.Empty,
                Font = Font,
                Selected = false
            };
            oldTierSupporterPill.Click += delegate { SelectOldTier("支持者"); };
            oldTierCoffeePill.Click += delegate { SelectOldTier("咖啡支持者"); };
            oldTierRow.Controls.Add(oldTierSupporterPill, 0, 0);
            oldTierRow.Controls.Add(oldTierCoffeePill, 1, 0);
            oldQqBox = new TextBox { Name = "ClaimOldQqBox", MaxLength = 16, AccessibleName = "原绑定 QQ（选填，仅存私密核验区）" };
            var oldQqWrap = new ThemedTextBox(Theme, oldQqBox) { Dock = DockStyle.Fill, Margin = Padding.Empty };
            upgradePanel.Controls.Add(lOldTier, 0, 0);
            upgradePanel.Controls.Add(oldTierRow, 1, 0);
            upgradePanel.Controls.Add(oldQqWrap, 2, 0);
            upgradeExtraRow = upgradePanel;
            grid.SetColumnSpan(upgradePanel, 2);
            grid.Controls.Add(upgradePanel, 0, 1);

            var lNick = Caption("展示昵称", false, false);
            lNick.BackColor = cardBg;
            lNick.Margin = new Padding(0, 10, 8, 8);
            nickBox = new TextBox { Name = "ClaimNicknameBox" };
            var nickWrap = new ThemedTextBox(Theme, nickBox) { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 8) };
            grid.Controls.Add(lNick, 0, 2);
            grid.Controls.Add(nickWrap, 1, 2);

            var lPayer = Caption("付款微信昵称", false, false);
            lPayer.Name = "ClaimPayerNameLabel";
            lPayer.BackColor = cardBg;
            lPayer.Margin = new Padding(0, 10, 8, 8);
            var payerRow = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = cardBg,
                Margin = new Padding(0, 2, 0, 8)
            };
            payerRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            payerRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            payerBox = new TextBox { Name = "ClaimPayerNameBox" };
            var payerWrap = new ThemedTextBox(Theme, payerBox) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 8, 0) };
            var sameNickBtn = new ThemedButton(Theme) { Name = "ClaimSameNickButton", Text = "同展示昵称", AutoSize = true, Anchor = AnchorStyles.None, Margin = Padding.Empty };
            sameNickBtn.Click += delegate {
                string n = (nickBox.Text ?? "").Trim();
                if (n.Length > 0) {
                    payerBox.Text = n;
                    payerBox.SelectionStart = payerBox.Text.Length;
                }
            };
            payerRow.Controls.Add(payerWrap, 0, 0);
            payerRow.Controls.Add(sameNickBtn, 1, 0);
            grid.Controls.Add(lPayer, 0, 3);
            grid.Controls.Add(payerRow, 1, 3);

            amountRowLbl = Caption("赞赏金额", false, false);
            amountRowLbl.Name = "ClaimAmountRowLabel";
            amountRowLbl.BackColor = cardBg;
            amountRowLbl.Margin = new Padding(0, 10, 8, 6);
            var amtGrid = new TableLayoutPanel {
                Name = "ClaimAmountGrid",
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 4,
                RowCount = 2,
                BackColor = cardBg,
                Margin = new Padding(0, 2, 0, 8)
            };
            for (int c = 0; c < 4; c++) amtGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
            amtGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 36f));
            amtGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 36f));

            Color supAccent = dark ? Color.FromArgb(94, 234, 212) : Color.FromArgb(13, 148, 136);
            Color coffeeAccent = dark ? Color.FromArgb(245, 166, 62) : Color.FromArgb(196, 104, 16);
            Color founderAccent = dark ? Color.FromArgb(245, 196, 81) : Color.FromArgb(186, 126, 16);
            Color otherAccent = this.palette.Accent;
            Color[] pillAccents = { supAccent, supAccent, supAccent, coffeeAccent, founderAccent, founderAccent, otherAccent };

            amountPills = new AmountPill[AmountLabels.Length];
            for (int i = 0; i < AmountLabels.Length; i++) {
                string lbl = AmountLabels[i];
                var pill = new AmountPill("ClaimAmount_" + AmountIds[i], lbl, this.palette, dark, pillAccents[i]) {
                    Dock = DockStyle.Fill,
                    Margin = new Padding(0, 0, (i == 3 || i == 6) ? 0 : 6, i < 4 ? 6 : 0),
                    Font = pillBoldFont
                };
                string captured = lbl;
                pill.Click += delegate { SelectAmount(captured); };
                amountPills[i] = pill;
                if (i == 6) {
                    amtGrid.SetColumnSpan(pill, 2);
                    amtGrid.Controls.Add(pill, 2, 1);
                } else {
                    amtGrid.Controls.Add(pill, i % 4, i / 4);
                }
            }
            grid.Controls.Add(amountRowLbl, 0, 4);
            grid.Controls.Add(amtGrid, 1, 4);

            Color initPreviewFill = PreviewFillColor();
            tierPreviewCard = new BufferedPanel {
                Name = "ClaimTierPreviewCard",
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = initPreviewFill,
                Padding = new Padding(10, 7, 10, 7),
                Margin = new Padding(0, 0, 0, 10)
            };
            tierPreviewCard.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(cardBg);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new RectangleF(0.5f, 0.5f, Math.Max(4f, tierPreviewCard.Width - 1f), Math.Max(4f, tierPreviewCard.Height - 1f));
                Color fill = PreviewFillColor();
                Color border = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 110 : 88, previewAccent);
                CompactRenderer.Fill(g, rect, fill, 8f);
                using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 8f))
                using (var pen = new Pen(border, 1f)) {
                    g.DrawPath(pen, p);
                }
            };
            tierPreviewLbl = Caption("", false, true);
            tierPreviewLbl.Name = "ClaimTierPreviewLabel";
            tierPreviewLbl.Dock = DockStyle.Fill;
            tierPreviewLbl.BackColor = initPreviewFill;
            tierPreviewLbl.ForeColor = this.palette.Foreground;
            tierPreviewLbl.MaximumSize = new Size(460, 0);
            tierPreviewLbl.Margin = Padding.Empty;
            tierPreviewCard.SizeChanged += delegate {
                int w = Math.Max(220, tierPreviewCard.ClientSize.Width - tierPreviewCard.Padding.Horizontal - 4);
                if (tierPreviewLbl.MaximumSize.Width != w) tierPreviewLbl.MaximumSize = new Size(w, 0);
            };
            tierPreviewCard.Controls.Add(tierPreviewLbl);
            grid.SetColumnSpan(tierPreviewCard, 2);
            grid.Controls.Add(tierPreviewCard, 0, 5);

            var lTime = Caption("付款日期时间", false, false);
            lTime.BackColor = cardBg;
            lTime.Margin = new Padding(0, 10, 8, 8);
            var timeRow = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = cardBg,
                Margin = new Padding(0, 2, 0, 8)
            };
            timeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            timeRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            payTimeBox = new TextBox {
                Name = "ClaimPayTimeBox",
                Text = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                MaxLength = 32
            };
            // 光标停在开头，窄宽度下从年份起完整可见，不再截掉「2026-」前缀。
            payTimeBox.SelectionStart = 0;
            payTimeBox.SelectionLength = 0;
            var timeWrap = new ThemedTextBox(Theme, payTimeBox) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 8, 0), MinimumSize = new Size(150, 0) };
            var nowBtn = new ThemedButton(Theme) { Name = "ClaimNowTimeButton", Text = "填当前时间", AutoSize = true, Anchor = AnchorStyles.None, Margin = Padding.Empty };
            nowBtn.Click += delegate {
                payTimeBox.Text = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                payTimeBox.SelectionStart = 0;
                payTimeBox.SelectionLength = 0;
            };
            timeRow.Controls.Add(timeWrap, 0, 0);
            timeRow.Controls.Add(nowBtn, 1, 0);
            grid.Controls.Add(lTime, 0, 6);
            grid.Controls.Add(timeRow, 1, 6);

            var lCode = Caption("工单核验号", false, false);
            lCode.BackColor = cardBg;
            lCode.Margin = new Padding(0, 10, 8, 2);
            var codePanel = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = cardBg,
                Margin = new Padding(0, 2, 0, 2),
                Padding = Padding.Empty
            };
            codePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            codePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            codePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            codeBox = new TextBox { Name = "ClaimCodeBox", Text = this.claimCode };
            var codeWrap = new ThemedTextBox(Theme, codeBox) { Dock = DockStyle.Fill, Margin = Padding.Empty };
            var codeHint = Caption("自动生成用于关联反馈工单，无需在微信支付中填写", false, true);
            codeHint.Name = "ClaimCodeHintLabel";
            codeHint.BackColor = cardBg;
            codeHint.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            codeHint.Margin = new Padding(0, 3, 0, 0);
            codePanel.Controls.Add(codeWrap, 0, 0);
            codePanel.Controls.Add(codeHint, 0, 1);
            grid.Controls.Add(lCode, 0, 7);
            grid.Controls.Add(codePanel, 1, 7);

            formGrid = grid;
            modeGrid = modeRow;
            upgradeGrid = upgradePanel;
            oldTierGrid = oldTierRow;
            amountGrid = amtGrid;
            formCard.Controls.Add(grid);
            root.Controls.Add(formCard, 0, 1);

            // 3. Optional screenshot strip
            imageStrip = new FeedbackImageStrip(Theme) {
                Name = "ClaimImageStrip",
                Font = statusFontFallback()
            };
            var imgSection = new ClaimImageSection(Theme, imageStrip) {
                Name = "ClaimImagesSection",
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 10)
            };
            imageStrip.ImagesChanged += delegate {
                if (!IsDisposed) {
                    PerformLayout();
                    FitToWorkingArea(false);
                }
            };
            imageStrip.StatusMessage += delegate(string message) {
                if (!submitting && !IsDisposed) statusLbl.Text = message;
            };
            root.Controls.Add(imgSection, 0, 2);

            // 4. Footer status + buttons
            var footWrap = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = winBg,
                Padding = new Padding(22, 8, 22, 14),
                Margin = Padding.Empty
            };
            footWrap.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            footWrap.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            footWrap.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            statusLbl = Caption("推荐：直接 Ctrl+V 粘贴或拖拽微信赞赏账单截图（截图仅供核对，请遮住订单号），无需 GitHub 账号即可提交。", false, true);
            statusLbl.Name = "ClaimStatusLabel";
            statusLbl.BackColor = winBg;
            statusLbl.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            statusLbl.MaximumSize = new Size(512, 0);
            statusLbl.Margin = new Padding(0, 2, 0, 8);
            footWrap.SizeChanged += delegate {
                int w = Math.Max(220, footWrap.ClientSize.Width - footWrap.Padding.Horizontal - 4);
                if (statusLbl.MaximumSize.Width != w) statusLbl.MaximumSize = new Size(w, 0);
            };
            footWrap.Controls.Add(statusLbl, 0, 0);

            var foot = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                BackColor = winBg,
                Margin = Padding.Empty
            };
            var cancelBtn = new ThemedButton(Theme) { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true };
            submitBtn = new ThemedButton(Theme, ThemedButtonKind.Primary) { Name = "SubmitSupporterClaimButton", Text = "提交登记", AutoSize = true };
            submitBtn.Click += delegate { SubmitClaim(); };
            redactBtn = new ThemedButton(Theme) { Name = "ClaimRedactButton", Text = Localization.T("claim.redact.button", "截图打码"), AutoSize = true, Enabled = false };
            redactBtn.Click += delegate { OpenRedactionEditor(); };
            imageStrip.ImagesChanged += delegate {
                if (!IsDisposed) redactBtn.Enabled = !submitting && imageStrip.ImageCount > 0;
            };
            foot.Controls.Add(cancelBtn);
            foot.Controls.Add(submitBtn);
            foot.Controls.Add(redactBtn);
            footWrap.Controls.Add(foot, 0, 1);

            root.Controls.Add(footWrap, 0, 3);

            UpdateTierPreview();
            if (!String.IsNullOrWhiteSpace(initialNickname)) nickBox.Text = initialNickname.Trim();
            if (!String.IsNullOrWhiteSpace(initialOldQq) && oldQqBox != null) oldQqBox.Text = initialOldQq.Trim();
            if (!String.IsNullOrWhiteSpace(initialOldTier)) SelectOldTier(initialOldTier);
            if (startInUpgradeMode) SetUpgradeMode(true);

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
            Func<int, int> measureContentHeight = delegate(int bodyWidth) {
                int innerW = Math.Max(220, bodyWidth - root.Padding.Horizontal);
                int headTextW = Math.Max(180, innerW - headCard.Padding.Horizontal - 4);
                if (headSub.MaximumSize.Width != headTextW) headSub.MaximumSize = new Size(headTextW, 0);
                int previewTextW = Math.Max(180, innerW - formCard.Padding.Horizontal - tierPreviewCard.Padding.Horizontal - 4);
                if (tierPreviewLbl.MaximumSize.Width != previewTextW) tierPreviewLbl.MaximumSize = new Size(previewTextW, 0);
                root.Width = Math.Max(260, bodyWidth);
                root.PerformLayout();
                int h = root.Padding.Vertical;
                for (int idx = 0; idx < root.Controls.Count; idx++) {
                    var ctrl = root.Controls[idx];
                    if (ctrl == null || !ctrl.Visible) continue;
                    h += ctrl.GetPreferredSize(new Size(innerW, 0)).Height + ctrl.Margin.Vertical;
                }
                return Math.Max(240, h);
            };
            ConfigureLayout(root, footWrap, measureContentHeight, measureContentHeight);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
            if (keyData == (Keys.Control | Keys.V) && !submitting) {
                if (FeedbackClipboardHelper.TryPasteInto(imageStrip)) return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        Font statusFontFallback() {
            using (var probe = Caption("", false, true)) return probe.Font;
        }

        // Absolute cell sizes are set from their 96-DPI values, so repeated scale passes never compound.
        protected override void OnDpiScaled(float scale) {
            base.OnDpiScaled(scale);
            if (formGrid == null) return;
            formGrid.ColumnStyles[0].Width = 106f * scale;
            modeGrid.RowStyles[0].Height = 32f * scale;
            upgradeGrid.ColumnStyles[0].Width = 102f * scale;
            upgradeGrid.ColumnStyles[1].Width = 186f * scale;
            oldTierGrid.RowStyles[0].Height = 32f * scale;
            for (int i = 0; i < amountGrid.RowStyles.Count; i++) amountGrid.RowStyles[i].Height = 36f * scale;
            // The new font already sized these boxes; the scale pass that followed enlarged them a second time.
            foreach (TextBox box in new[] { nickBox, payerBox, oldQqBox, payTimeBox, codeBox }) {
                var wrap = box.Parent as ThemedTextBox;
                if (wrap != null) wrap.Height = box.PreferredHeight + wrap.Padding.Vertical;
            }
            var oldFont = pillBoldFont;
            pillBoldFont = new Font(oldFont.FontFamily, pillFontPx * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            modeNewPill.Font = pillBoldFont;
            modeUpgradePill.Font = pillBoldFont;
            for (int i = 0; i < amountPills.Length; i++) amountPills[i].Font = pillBoldFont;
            oldFont.Dispose();
        }

        Color PreviewFillColor() {
            return VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(this.palette.Card, previewAccent, dark ? 16 : 9);
        }

        protected override void Dispose(bool disposing) {
            if (disposing && pillBoldFont != null) {
                pillBoldFont.Dispose();
            }
            base.Dispose(disposing);
        }

        void UpdateTierPreview() {
            if (isUpgradeMode) {
                previewAccent = dark ? Color.FromArgb(245, 166, 62) : Color.FromArgb(196, 104, 16);
                tierPreviewLbl.Text = String.IsNullOrEmpty(selectedAmount)
                    ? "补差价升档 · 请点选本次补差金额，右框选填原绑定 QQ（仅存私密核验区，方便衔接 VIP 群头衔）。"
                    : ("补差价升档（本次补差 " + selectedAmount + "）· 维护者核对历史赞赏与本次补差后签发目标新档位感谢码；原档位与原 QQ 仅存私密核验区。");
            } else if (selectedAmount == "¥1" || selectedAmount == "¥5" || selectedAmount == "¥6.60") {
                previewAccent = dark ? Color.FromArgb(94, 234, 212) : Color.FromArgb(13, 148, 136);
                tierPreviewLbl.Text = Localization.T("claim.preview.supporter", "支持者（最多 3 台设备）：6 套典藏皮肤 · 3 个 AI 皮肤槽 · 无水印海报与 4 款底纹 · 墨晶装备展匣与经典像素伴侣");
            } else if (selectedAmount == "¥9.90") {
                previewAccent = dark ? Color.FromArgb(245, 166, 62) : Color.FromArgb(196, 104, 16);
                tierPreviewLbl.Text = Localization.T("claim.preview.coffee", "咖啡支持者（最多 3 台设备）：含支持者权益 · 一键高速直连更新 · 共 22 套皮肤 · 无限 AI 槽位 · 翻页钟/双针电量表/声学控台");
            } else if (selectedAmount == "¥19.90" || selectedAmount == "¥50") {
                previewAccent = dark ? Color.FromArgb(245, 196, 81) : Color.FromArgb(186, 126, 16);
                tierPreviewLbl.Text = Localization.T("claim.preview.founder", "核心赞助者（最多 5 台设备）：含咖啡权益 · 全量 24 套皮肤 · 曜金印章/像素猫猫/曜金装备展匣/大师音效 · 三倍许愿票");
            } else if (selectedAmount == "其他金额") {
                previewAccent = this.palette.Accent;
                tierPreviewLbl.Text = "将由维护者按实际到账金额核对发放对应档位感谢码（建议附微信账单截图以便快速核对）。";
            } else {
                previewAccent = Color.FromArgb(7, 193, 96);
                tierPreviewLbl.Text = "请点选上方微信赞赏金额档位，此处将即时显示对应的权益与设备绑定名额。";
            }
            Color fill = PreviewFillColor();
            if (tierPreviewCard != null && !tierPreviewCard.IsDisposed) {
                tierPreviewCard.BackColor = fill;
                if (tierPreviewLbl != null && !tierPreviewLbl.IsDisposed) tierPreviewLbl.BackColor = fill;
                tierPreviewCard.PerformLayout();
                tierPreviewCard.Invalidate();
            }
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

        // 中继仅在 HTTP 201 Created 且回执合法时才返回 Success；仅在附带付款截图的首次赞赏登记后授予一次性 15 分钟宽限（升档用户已有权益，不消耗）。
        internal static bool TryGrantGraceAfterSubmit(FeedbackResult result, int receiptImageCount, bool isUpgrade, out string message) {
            message = null;
            if (result == null || result.Kind != FeedbackResultKind.Success || isUpgrade) return false;
            const int RelayCreatedStatus = 201;
            return SupporterTrialManager.TryGrantClaimPendingGrace(receiptImageCount > 0, RelayCreatedStatus, out message);
        }

        void OpenRedactionEditor() {
            if (submitting) return;
            if (imageStrip.ImageCount == 0) {
                statusLbl.Text = Localization.T("claim.redact.need_image", "请先粘贴或拖入付款截图，再进行打码。");
                return;
            }
            int applied;
            bool failed;
            RedactAttachments(imageStrip, RunRedactionEditor, out applied, out failed);
            if (failed) statusLbl.Text = Localization.T("claim.redact.failed", "打码后的截图处理失败，已保留原图，请重试。");
            else if (applied > 0) statusLbl.Text = Localization.Format("claim.redact.applied", "已为 {0} 张截图应用打码遮罩，上传的将是打码后的图片。", applied);
        }

        Bitmap RunRedactionEditor(Bitmap preview, int index, int total) {
            var hook = RedactionEditorOverride;
            if (hook != null) return hook(preview, index, total);
            using (var dlg = new ReceiptRedactionDialog(dark, preview, index, total)) {
                if (dlg.ShowDialog(this) != DialogResult.OK || !dlg.HasMasks) return null;
                return dlg.RenderRedacted();
            }
        }

        // 逐张解码→交给编辑器打码→重新编码（去 EXIF）后整体替换，确保未打码原图不会被上传。
        internal static void RedactAttachments(FeedbackImageStrip strip, Func<Bitmap, int, int, Bitmap> editor, out int applied, out bool failed) {
            applied = 0;
            failed = false;
            if (strip == null || editor == null || strip.ImageCount == 0) return;
            var originals = strip.CloneAttachments();
            var updated = new List<FeedbackImageAttachment>(originals.Count);
            try {
                for (int i = 0; i < originals.Count; i++) {
                    Bitmap redacted = null;
                    using (var preview = FeedbackImageEncoder.CreatePreviewBitmap(originals[i])) {
                        if (preview != null) redacted = editor(preview, i, originals.Count);
                    }
                    if (redacted == null) {
                        updated.Add(originals[i].Clone());
                        continue;
                    }
                    using (redacted) {
                        var encoded = FeedbackImageEncoder.EncodeImage(redacted, originals[i].Name);
                        if (encoded.Attachment == null) {
                            failed = true;
                            updated.Add(originals[i].Clone());
                            continue;
                        }
                        updated.Add(encoded.Attachment);
                        applied++;
                    }
                }
                if (applied > 0) strip.SetAttachments(updated);
            } finally {
                for (int i = 0; i < originals.Count; i++) originals[i].Dispose();
                for (int i = 0; i < updated.Count; i++) updated[i].Dispose();
            }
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

            string payerName = (payerBox.Text ?? "").Trim();
            if (payerName.Length > 32) payerName = payerName.Substring(0, 32);
            if (payerName.Length < 1) {
                statusLbl.Text = "请填写微信账单「来自 XXX」处的付款微信昵称（可点击右侧「同展示昵称」）。";
                payerBox.Focus();
                return;
            }

            if (String.IsNullOrEmpty(selectedAmount)) {
                statusLbl.Text = "请先点选你本次微信赞赏的金额档位。";
                if (amountPills != null && amountPills.Length > 0) amountPills[0].Focus();
                return;
            }
            string amountTier = selectedAmount;

            string payTime = (payTimeBox.Text ?? "").Trim();
            if (payTime.Length > 64) payTime = payTime.Substring(0, 64);
            DateTime parsedPayTime;
            string payTimeError;
            if (!SupporterClaimInputGuards.TryParsePayTime(payTime, DateTime.Now, out parsedPayTime, out payTimeError)) {
                statusLbl.Text = payTimeError;
                payTimeBox.Focus();
                payTimeBox.SelectionStart = 0;
                payTimeBox.SelectionLength = payTimeBox.TextLength;
                return;
            }
            payTime = SupporterClaimInputGuards.FormatPayTime(parsedPayTime);

            string oldQq = oldQqBox != null ? (oldQqBox.Text ?? "").Trim() : "";
            if (isUpgradeMode && oldQq.Length > 0 && (oldQq.Length < 5 || oldQq.Length > 16 || !System.Text.RegularExpressions.Regex.IsMatch(oldQq, @"^\d+$"))) {
                statusLbl.Text = "原 QQ 号请填写 5–16 位纯数字（或留空）。";
                if (oldQqBox != null) oldQqBox.Focus();
                return;
            }

            string code = (codeBox.Text ?? "").Trim().ToUpperInvariant();
            if (String.IsNullOrEmpty(code)) code = claimCode;

            // 提交前隐私温和提醒：昵称 / 付款名中的长连续数字可能是订单号或手机号；同一内容提醒一次，再次点击即继续。
            string privacyFingerprint = nick + "\n" + payerName;
            if (SupporterClaimInputGuards.HasLongDigitRun(nick) || SupporterClaimInputGuards.HasLongDigitRun(payerName)) {
                if (!String.Equals(privacyWarnedFingerprint, privacyFingerprint, StringComparison.Ordinal)) {
                    privacyWarnedFingerprint = privacyFingerprint;
                    statusLbl.Text = Localization.T("claim.privacy.digits_warning", "检测到昵称或付款名中含有较长的连续数字（可能是订单号或手机号）。为保护隐私，建议删除后再提交；确认无误请再次点击「提交登记」。");
                    return;
                }
            }
            string desc = BuildClaimDescription(code, nick, "微信", payerName, amountTier, payTime, AppRuntime.Version, isUpgradeMode, selectedOldTier, oldQq);
            var attachments = imageStrip.SnapshotAttachments();
            int receiptImageCount = attachments != null ? attachments.Count : 0;
            bool upgradeAtSubmit = isUpgradeMode;

            var store = feedbackStore ?? new FeedbackStore(null);
            var existing = FindExistingOpenClaim(store, code);
            if (existing != null) {
                statusLbl.Text = "编号 " + code + " 已提交登记（#" + existing.Number + "），如需补发付款截图请到「我的反馈」选中 #" + existing.Number + " 点「补充资料」，无需重复提交。";
                return;
            }

            submitting = true;
            submitBtn.Enabled = false;
            redactBtn.Enabled = false;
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
                            redactBtn.Enabled = imageStrip.ImageCount > 0;
                            if (res != null && res.Kind == FeedbackResultKind.Success) {
                                string graceMessage;
                                ClaimGraceGranted = TryGrantGraceAfterSubmit(res, receiptImageCount, upgradeAtSubmit, out graceMessage);
                                ClaimGraceMessage = ClaimGraceGranted ? graceMessage : null;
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

    // 赞赏登记输入守卫：严格付款时间解析与长数字串（订单号 / 手机号）隐私提醒。
    internal static class SupporterClaimInputGuards {
        internal const int LongDigitRunThreshold = 9;
        internal const int FutureToleranceMinutes = 10;
        internal const int MaxPastDays = 366;
        static readonly string[] PayTimeFormats = {
            "yyyy-MM-dd HH:mm", "yyyy-MM-dd H:mm", "yyyy-M-d HH:mm", "yyyy-M-d H:mm",
            "yyyy-MM-dd HH:mm:ss", "yyyy-M-d H:mm:ss",
            "yyyy/MM/dd HH:mm", "yyyy/M/d H:mm", "yyyy/MM/dd HH:mm:ss", "yyyy/M/d H:mm:ss",
            "yyyy.M.d H:mm", "yyyy.M.d H:mm:ss",
            "yyyy年M月d日 H:mm", "yyyy年M月d日H:mm", "yyyy年M月d日 H:mm:ss" // hygiene:allow-cjk
        };

        internal static string NormalizePayTimeInput(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            bool lastSpace = false;
            foreach (char c0 in raw.Trim()) {
                char c = c0 == '\uFF1A' ? ':' : c0 == '\u3000' ? ' ' : c0;
                if (c >= '\uFF10' && c <= '\uFF19') c = (char)('0' + (c - '\uFF10'));
                if (Char.IsWhiteSpace(c)) {
                    if (!lastSpace) sb.Append(' ');
                    lastSpace = true;
                    continue;
                }
                lastSpace = false;
                sb.Append(c);
            }
            return sb.ToString();
        }

        internal static bool TryParsePayTime(string raw, DateTime nowLocal, out DateTime value, out string error) {
            value = DateTime.MinValue;
            error = null;
            string text = NormalizePayTimeInput(raw);
            DateTime parsed;
            if (text.Length < 12 || text.Length > 32 ||
                !DateTime.TryParseExact(text, PayTimeFormats, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out parsed)) {
                error = Localization.T("claim.pay_time.invalid", "付款时间格式无效，请按「2026-12-22 16:40」格式填写真实存在的付款日期与时间（可点击右侧「填当前时间」）。");
                return false;
            }
            if (parsed > nowLocal.AddMinutes(FutureToleranceMinutes)) {
                error = Localization.T("claim.pay_time.future", "付款时间晚于当前时间，请核对微信账单后重新填写。");
                return false;
            }
            if (parsed < nowLocal.AddDays(-MaxPastDays)) {
                error = Localization.T("claim.pay_time.too_old", "付款时间早于一年前，请核对微信账单后重新填写。");
                return false;
            }
            value = parsed;
            return true;
        }

        internal static string FormatPayTime(DateTime value) {
            return value.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        // 连续数字（允许单个空格或连字符分隔，如「138 0013 8000」）计数达到阈值即视为疑似订单号 / 手机号。
        internal static List<string> FindLongDigitRuns(string text, int threshold = LongDigitRunThreshold) {
            var runs = new List<string>();
            if (String.IsNullOrEmpty(text)) return runs;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"[0-9０-９](?:[ \-]?[0-9０-９])+")) {
                int digits = 0;
                foreach (char c in m.Value) if (Char.IsDigit(c)) digits++;
                if (digits >= threshold) runs.Add(m.Value);
            }
            return runs;
        }

        internal static bool HasLongDigitRun(string text) {
            return FindLongDigitRuns(text).Count > 0;
        }
    }

    // 付款截图打码数学与状态：视图↔图像坐标换算、矩形归一化、遮罩烧录。
    internal static class ReceiptRedaction {
        internal const int MinMaskSide = 3;
        internal static readonly Color MaskColor = Color.FromArgb(255, 20, 20, 24);

        internal static Rectangle NormalizeDrag(Point a, Point b) {
            return Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
        }

        internal static Rectangle FitImage(Size image, Rectangle viewport) {
            if (image.Width <= 0 || image.Height <= 0 || viewport.Width <= 0 || viewport.Height <= 0) return Rectangle.Empty;
            double scale = Math.Min((double)viewport.Width / image.Width, (double)viewport.Height / image.Height);
            int w = Math.Max(1, (int)Math.Round(image.Width * scale));
            int h = Math.Max(1, (int)Math.Round(image.Height * scale));
            return new Rectangle(viewport.X + (viewport.Width - w) / 2, viewport.Y + (viewport.Height - h) / 2, w, h);
        }

        internal static Rectangle ViewToImage(Rectangle viewRect, Rectangle displayRect, Size imageSize) {
            if (displayRect.Width <= 0 || displayRect.Height <= 0 || imageSize.Width <= 0 || imageSize.Height <= 0) return Rectangle.Empty;
            var clipped = Rectangle.Intersect(viewRect, displayRect);
            if (clipped.Width <= 0 || clipped.Height <= 0) return Rectangle.Empty;
            double sx = (double)imageSize.Width / displayRect.Width;
            double sy = (double)imageSize.Height / displayRect.Height;
            int left = (int)Math.Floor((clipped.Left - displayRect.Left) * sx);
            int top = (int)Math.Floor((clipped.Top - displayRect.Top) * sy);
            int right = (int)Math.Ceiling((clipped.Right - displayRect.Left) * sx);
            int bottom = (int)Math.Ceiling((clipped.Bottom - displayRect.Top) * sy);
            return Rectangle.Intersect(Rectangle.FromLTRB(left, top, right, bottom), new Rectangle(Point.Empty, imageSize));
        }

        internal static Rectangle ImageToView(Rectangle imageRect, Rectangle displayRect, Size imageSize) {
            if (displayRect.Width <= 0 || displayRect.Height <= 0 || imageSize.Width <= 0 || imageSize.Height <= 0) return Rectangle.Empty;
            double sx = (double)displayRect.Width / imageSize.Width;
            double sy = (double)displayRect.Height / imageSize.Height;
            int left = displayRect.Left + (int)Math.Floor(imageRect.Left * sx);
            int top = displayRect.Top + (int)Math.Floor(imageRect.Top * sy);
            int right = displayRect.Left + (int)Math.Ceiling(imageRect.Right * sx);
            int bottom = displayRect.Top + (int)Math.Ceiling(imageRect.Bottom * sy);
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        // 纯色不透明遮罩直接覆盖像素（不做模糊 / 半透明），保证上传图片中无法还原被遮挡的单号。
        internal static Bitmap ApplyMasks(Bitmap source, IList<Rectangle> masks) {
            if (source == null) return null;
            var output = new Bitmap(source.Width, source.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try {
                using (var g = Graphics.FromImage(output)) {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
                    g.SmoothingMode = SmoothingMode.None;
                    if (masks != null) {
                        using (var brush = new SolidBrush(MaskColor)) {
                            var bounds = new Rectangle(0, 0, source.Width, source.Height);
                            for (int i = 0; i < masks.Count; i++) {
                                var r = Rectangle.Intersect(masks[i], bounds);
                                if (r.Width > 0 && r.Height > 0) g.FillRectangle(brush, r);
                            }
                        }
                    }
                }
                return output;
            } catch {
                output.Dispose();
                throw;
            }
        }
    }

    internal sealed class ReceiptRedactionState {
        readonly List<Rectangle> masks = new List<Rectangle>();
        readonly Size imageSize;

        internal ReceiptRedactionState(Size imageSize) {
            this.imageSize = imageSize;
        }

        internal IList<Rectangle> Masks { get { return masks.AsReadOnly(); } }
        internal int Count { get { return masks.Count; } }
        internal Size ImageSize { get { return imageSize; } }

        internal bool TryAdd(Rectangle imageRect) {
            var r = Rectangle.Intersect(imageRect, new Rectangle(Point.Empty, imageSize));
            if (r.Width < ReceiptRedaction.MinMaskSide || r.Height < ReceiptRedaction.MinMaskSide) return false;
            masks.Add(r);
            return true;
        }

        internal bool Undo() {
            if (masks.Count == 0) return false;
            masks.RemoveAt(masks.Count - 1);
            return true;
        }

        internal void Reset() {
            masks.Clear();
        }
    }

    // Bob 式橡皮筋框选画布：按住左键拖动绘制深色遮罩矩形。
    internal sealed class ReceiptRedactionCanvas : Control {
        readonly Bitmap image;
        readonly ReceiptRedactionState state;
        bool dragging;
        Point dragStart;
        Point dragEnd;

        internal event EventHandler MasksChanged;

        internal ReceiptRedactionCanvas(Bitmap image, ReceiptRedactionState state) {
            this.image = image;
            this.state = state;
            Name = "ReceiptRedactionCanvas";
            AccessibleName = "ReceiptRedactionCanvas";
            Cursor = Cursors.Cross;
            TabStop = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        }

        internal Rectangle DisplayRect {
            get {
                var view = new Rectangle(8, 8, Math.Max(1, ClientSize.Width - 16), Math.Max(1, ClientSize.Height - 16));
                return image == null ? Rectangle.Empty : ReceiptRedaction.FitImage(image.Size, view);
            }
        }

        // 供测试 / 无障碍调用：以视图坐标模拟一次拖拽框选。
        internal bool CommitViewRect(Rectangle viewRect) {
            bool added = image != null && state.TryAdd(ReceiptRedaction.ViewToImage(viewRect, DisplayRect, image.Size));
            if (added) RaiseMasksChanged();
            Invalidate();
            return added;
        }

        internal void RaiseMasksChanged() {
            var handler = MasksChanged;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left && image != null) {
                Focus();
                dragging = true;
                dragStart = dragEnd = e.Location;
                Capture = true;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            if (dragging) {
                dragEnd = e.Location;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e) {
            if (dragging && e.Button == MouseButtons.Left) {
                dragging = false;
                Capture = false;
                CommitViewRect(ReceiptRedaction.NormalizeDrag(dragStart, e.Location));
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseCaptureChanged(EventArgs e) {
            if (dragging) {
                dragging = false;
                Invalidate();
            }
            base.OnMouseCaptureChanged(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            g.Clear(BackColor);
            if (image == null) return;
            var display = DisplayRect;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(image, display);
            using (var mask = new SolidBrush(ReceiptRedaction.MaskColor)) {
                foreach (var r in state.Masks) g.FillRectangle(mask, ReceiptRedaction.ImageToView(r, display, image.Size));
            }
            if (dragging) {
                var live = Rectangle.Intersect(ReceiptRedaction.NormalizeDrag(dragStart, dragEnd), display);
                if (live.Width > 0 && live.Height > 0) {
                    using (var fill = new SolidBrush(Color.FromArgb(150, ReceiptRedaction.MaskColor)))
                    using (var pen = new Pen(Color.FromArgb(230, 255, 196, 0), 1.5f) { DashStyle = DashStyle.Dash }) {
                        g.FillRectangle(fill, live);
                        g.DrawRectangle(pen, live);
                    }
                }
            }
            using (var border = new Pen(Color.FromArgb(90, ForeColor), 1f)) {
                g.DrawRectangle(border, display.X - 1, display.Y - 1, display.Width + 1, display.Height + 1);
            }
        }
    }

    // 本地付款截图预览与打码弹窗：拖拽框选遮罩，一键撤销 / 重置；仅本地处理，不联网。
    internal sealed class ReceiptRedactionDialog : ThemedDialog {
        readonly Bitmap source;
        readonly ReceiptRedactionState state;
        readonly ReceiptRedactionCanvas canvas;
        readonly Label hint;
        readonly ThemedButton undoBtn;
        readonly ThemedButton resetBtn;
        readonly ThemedButton applyBtn;

        internal ReceiptRedactionDialog(bool dark, Bitmap source, int index, int total) : base(dark) {
            this.source = source;
            state = new ReceiptRedactionState(source != null ? source.Size : Size.Empty);
            Name = "ReceiptRedactionDialog";
            Text = total > 1
                ? Localization.Format("claim.redact.title_multi", "付款截图隐私打码（{0}/{1}）", index + 1, total)
                : Localization.T("claim.redact.title", "付款截图隐私打码");
            ClientSize = new Size(760, 600);
            Padding = new Padding(16);

            var root = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Padding = Padding.Empty,
                Margin = Padding.Empty,
                BackColor = Theme.Card
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            hint = Caption(Localization.T("claim.redact.hint", "按住鼠标左键拖动框选订单号、交易单号或手机号，松开即覆盖深色遮罩；遮罩会直接烧录进上传的图片，可随时撤销或重置。"), false, true);
            hint.Name = "ReceiptRedactionHint";
            hint.Dock = DockStyle.Fill;
            hint.AutoSize = true;
            hint.MaximumSize = new Size(720, 0);
            hint.Margin = new Padding(0, 0, 0, 8);

            canvas = new ReceiptRedactionCanvas(source, state) {
                Dock = DockStyle.Fill,
                BackColor = Theme.Card,
                ForeColor = Theme.Foreground,
                Margin = Padding.Empty
            };

            var buttons = new FlowLayoutPanel {
                Name = "ReceiptRedactionButtons",
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(0, 10, 0, 0),
                Margin = Padding.Empty,
                BackColor = Theme.Card
            };
            var cancelBtn = new ThemedButton(Theme) { Name = "ReceiptRedactionCancel", Text = Localization.T("claim.redact.cancel", "取消"), AutoSize = true, DialogResult = DialogResult.Cancel };
            applyBtn = new ThemedButton(Theme, ThemedButtonKind.Primary) { Name = "ReceiptRedactionApply", Text = Localization.T("claim.redact.apply", "应用打码"), AutoSize = true, DialogResult = DialogResult.OK, Enabled = false };
            resetBtn = new ThemedButton(Theme) { Name = "ReceiptRedactionReset", Text = Localization.T("claim.redact.reset", "重置"), AutoSize = true, Enabled = false };
            undoBtn = new ThemedButton(Theme) { Name = "ReceiptRedactionUndo", Text = Localization.T("claim.redact.undo", "撤销"), AutoSize = true, Enabled = false };
            undoBtn.Click += delegate { Undo(); };
            resetBtn.Click += delegate { ResetMasks(); };
            buttons.Controls.Add(cancelBtn);
            buttons.Controls.Add(applyBtn);
            buttons.Controls.Add(resetBtn);
            buttons.Controls.Add(undoBtn);

            canvas.MasksChanged += delegate { UpdateButtons(); };
            root.Controls.Add(hint, 0, 0);
            root.Controls.Add(canvas, 0, 1);
            root.Controls.Add(buttons, 0, 2);
            Controls.Add(root);
            AcceptButton = applyBtn;
            CancelButton = cancelBtn;
            ConfigureLayout(root, buttons, delegate(int width) {
                int safeW = Math.Max(260, width);
                hint.MaximumSize = new Size(safeW, 0);
                return hint.GetPreferredSize(new Size(safeW, 0)).Height + hint.Margin.Vertical + (int)Math.Round(220f * Math.Max(1f, DialogDpi.Scale(this)));
            });
        }

        protected override void OnDpiScaled(float scale) {
            base.OnDpiScaled(scale);
            if (hint != null && !hint.IsDisposed) {
                float sc = Math.Max(1f, Math.Min(5f, scale));
                hint.MaximumSize = new Size(Math.Max(320, (int)Math.Round(720f * sc)), 0);
            }
        }

        internal ReceiptRedactionState State { get { return state; } }
        internal ReceiptRedactionCanvas Canvas { get { return canvas; } }
        internal bool HasMasks { get { return state.Count > 0; } }

        internal bool Undo() {
            bool changed = state.Undo();
            canvas.Invalidate();
            UpdateButtons();
            return changed;
        }

        internal void ResetMasks() {
            state.Reset();
            canvas.Invalidate();
            UpdateButtons();
        }

        internal Bitmap RenderRedacted() {
            return ReceiptRedaction.ApplyMasks(source, state.Masks);
        }

        void UpdateButtons() {
            bool any = state.Count > 0;
            undoBtn.Enabled = any;
            resetBtn.Enabled = any;
            applyBtn.Enabled = any;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
            if (keyData == (Keys.Control | Keys.Z)) {
                Undo();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    // 诊断页「型号数据包版本」：解析 DevicePackManager.Diagnostic 公共诊断文本（不修改 DevicePackStore）。
    internal sealed class DevicePackDisplayInfo {
        internal long Version;
        internal DateTime? PublishedDate;
        internal int BuildOfDay;
        internal string LastSuccessCheck = "";
        internal bool InUse;

        internal static DevicePackDisplayInfo Parse(string diagnostic) {
            var info = new DevicePackDisplayInfo();
            string text = diagnostic ?? "";
            var ver = System.Text.RegularExpressions.Regex.Match(text, @"(?:型号数据包：|Device pack:)\s*(\d{1,10})(?:\s|\||$)");
            long version;
            if (ver.Success && Int64.TryParse(ver.Groups[1].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out version) && version > 0) {
                info.Version = version;
                info.InUse = true;
                string digits = ver.Groups[1].Value;
                DateTime day;
                if (digits.Length == 10 && DateTime.TryParseExact(digits.Substring(0, 8), "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out day)) {
                    info.PublishedDate = day;
                    info.BuildOfDay = Int32.Parse(digits.Substring(8, 2), System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            var check = System.Text.RegularExpressions.Regex.Match(text, @"(?:上次成功检查：|Last successful check:)\s*([^|]+)");
            if (check.Success) info.LastSuccessCheck = check.Groups[1].Value.Trim();
            // DescriptionText shows its own localized text when no check has succeeded yet.
            if (info.LastSuccessCheck == "未成功" || info.LastSuccessCheck == "never") info.LastSuccessCheck = "";
            return info;
        }

        internal string BadgeText {
            get { return InUse ? "v" + Version.ToString(System.Globalization.CultureInfo.InvariantCulture) : "—"; }
        }

        internal string PublishedText {
            get {
                if (!PublishedDate.HasValue) return Localization.T("diagnostics.device_pack.unknown_date", "发布时间未知");
                return Localization.Format("diagnostics.device_pack.published", "{0}（当日第 {1} 版）",
                    PublishedDate.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), BuildOfDay);
            }
        }

        internal string DescriptionText {
            get {
                string lastCheck = String.IsNullOrEmpty(LastSuccessCheck) ? Localization.T("diagnostics.device_pack.never", "未成功") : LastSuccessCheck;
                if (!InUse) return Localization.Format("diagnostics.device_pack.none", "未使用型号数据包（使用内置读取器）· 上次成功检查：{0}", lastCheck);
                return Localization.Format("diagnostics.device_pack.desc", "版本 {0} · 发布于 {1} · 上次成功检查：{2}",
                    Version.ToString(System.Globalization.CultureInfo.InvariantCulture), PublishedText, lastCheck);
            }
        }
    }
}
