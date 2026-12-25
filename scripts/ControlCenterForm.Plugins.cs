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
        static string SafeSkinBaseName(string skinFileName) {
            if (String.IsNullOrWhiteSpace(skinFileName)) return "默认皮肤";
            if (skinFileName.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return skinFileName;
            try {
                string stem = Path.GetFileNameWithoutExtension(skinFileName);
                return String.IsNullOrWhiteSpace(stem) ? skinFileName : stem;
            } catch (ArgumentException) {
                return skinFileName;
            }
        }

        // ==================== PAGE 4: DESKTOP PLUGINS ====================
        bool EnsureSkinPluginReady(string skinExe, out bool autoEnabledApi) {
            autoEnabledApi = false;
            if (skinExe == null) {
                ShowNotice("请先运行 plugins\\transparent-skin-widget\\build.ps1 构建插件");
                return false;
            }
            var curPref = DeviceSettings.Current;
            if (curPref.LocalApi != null && curPref.LocalApi.Enabled) return true;
            if (!UpdatePreference(delegate(AudioBindings p) {
                if (p.LocalApi == null) p.LocalApi = new LocalApiSettings();
                p.LocalApi.Enabled = true;
            })) {
                return false;
            }
            autoEnabledApi = true;
            if (owner.LocalApiRunning) return true;
            ShowNotice("无法启动本机只读开放接口：" + (owner.LocalApiError ?? "请检查端口占用后重试"));
            return false;
        }

        void SetCompanionFromControlCenter(string skinExe, CompanionWidgetInfo info, bool enable, bool startTrial) {
            string notice = enable
                ? Localization.Format("plugins.companion.enabled", "已启用桌面伴生摆件：{0}", info.Name)
                : Localization.Format("plugins.companion.disabled", "已停用桌面伴生摆件：{0}", info.Name);
            // Refuse an exhausted trial up front, so a try-out never leaves an unrequested form on the desktop.
            if (startTrial && !SupporterTrialManager.IsTrialActive && !SupporterTrialManager.CanStartTodayTrial) {
                SupporterTrialManager.TryStartTrial("gold", out notice);
                ShowNotice(notice);
                return;
            }
            bool autoEnabledApi;
            if (enable && !EnsureSkinPluginReady(skinExe, out autoEnabledApi)) return;
            bool autoEnabledAudioControl = false;
            if (enable && String.Equals(info.Id, "acoustic-console", StringComparison.Ordinal) && !DeviceSettings.Current.AllowCompanionAudioControl) {
                if (UpdatePreference(delegate(AudioBindings p) { p.AllowCompanionAudioControl = true; })) {
                    autoEnabledAudioControl = true;
                }
            }
            string err;
            if (!SkinPluginLauncher.SetCompanionEnabled(skinExe, info.Id, enable, out err)) {
                ShowNotice(err ?? Localization.T("plugins.companion.failed", "切换桌面伴生摆件失败"));
                return;
            }
            if (startTrial && !SupporterTrialManager.IsTrialActive) {
                SupporterTrialManager.TryStartTrial("gold", out notice);
                owner.NotifyLocalApiDataChanged();
            }
            if (autoEnabledAudioControl) {
                notice = notice + "（已同步授权独立音频控制令牌）"; // hygiene:allow-cjk
            }
            ShowNotice(notice);
            RebuildCurrentPage();
            skinStateTimer.Stop();
            skinStateTimer.Start();
        }

        // Small vector sketch of each form; the live art is drawn by the plugin process.
        static void PaintCompanionSketch(Graphics g, RectangleF r, string id, bool dark) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Action<Color, RectangleF, float> fill = delegate(Color c, RectangleF box, float radius) { CompactRenderer.Fill(g, box, c, radius); };
            fill(dark ? Color.FromArgb(255, 34, 37, 44) : Color.FromArgb(255, 232, 235, 240), r, 10f);
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
            Color orange = Color.FromArgb(255, 214, 98, 52);
            if (id == "flip-clock-vu") {
                for (int i = 0; i < 4; i++) fill(dark ? Color.FromArgb(255, 104, 97, 90) : Color.FromArgb(255, 48, 44, 41), new RectangleF(cx - 38 + i * 18 + (i > 1 ? 6 : 0), cy - 24, 16, 24), 3f);
                fill(Color.FromArgb(255, 242, 178, 84), new RectangleF(cx - 38, cy + 5, 76, 20), 3f);
                using (var needle = new Pen(Color.FromArgb(255, 150, 34, 20), 1.6f)) {
                    g.DrawLine(needle, cx, cy + 25, cx - 14, cy + 8);
                    g.DrawLine(needle, cx, cy + 25, cx + 16, cy + 9);
                }
            } else if (id == "figurine-pedestal") {
                using (var gold = new SolidBrush(Color.FromArgb(255, 222, 188, 122)))
                using (var top = new SolidBrush(Color.FromArgb(255, 44, 42, 46)))
                using (var rim = new Pen(Color.FromArgb(255, 96, 214, 240), 1.6f)) {
                    g.FillEllipse(gold, cx - 34, cy + 9, 68, 20);
                    g.FillEllipse(top, cx - 28, cy + 6, 56, 15);
                    g.DrawEllipse(rim, cx - 28, cy + 6, 56, 15);
                }
                fill(Color.FromArgb(255, 98, 106, 120), new RectangleF(cx - 11, cy - 26, 22, 38), 11f);
            } else if (id == "acoustic-console") {
                fill(Color.FromArgb(255, 44, 46, 50), new RectangleF(cx - 40, cy - 20, 80, 40), 8f);
                using (var cap = new SolidBrush(orange)) g.FillEllipse(cap, cx - 33, cy - 13, 26, 26);
                fill(Color.FromArgb(255, 18, 18, 20), new RectangleF(cx + 2, cy - 2, 32, 4), 2f);
                fill(Color.FromArgb(255, 150, 154, 162), new RectangleF(cx + 16, cy - 9, 7, 18), 2f);
            } else {
                string[] art = { "..####..", ".######.", "##.##.##", "##.##.##", "########", "########", ".######." };
                g.SmoothingMode = SmoothingMode.None;
                using (var body = new SolidBrush(Color.FromArgb(255, 238, 160, 78))) {
                    for (int y = 0; y < art.Length; y++) {
                        for (int x = 0; x < art[y].Length; x++) if (art[y][x] == '#') g.FillRectangle(body, cx - 24 + x * 6, cy - 21 + y * 6, 6, 6);
                    }
                }
            }
        }

        Control CreateCompanionGallery(string skinExe, bool skinRunning, SkinPluginOptions options, int userTierRank, bool hasBadge, bool trialUnlocked) {
            var card = CreateCard(new Padding(16, 8, 16, 8));
            card.Name = "CompanionGalleryCard";
            card.Dock = DockStyle.Top;
            var rows = new List<Control>();
            foreach (var info in CompanionWidgetInfo.All()) {
                CompanionWidgetInfo item = info;
                bool enabled = options.EnabledCompanions.Contains(item.Id);
                int topRank = LocalApiServer.TierRank(item.UpgradeTiers[item.UpgradeTiers.Length - 1]);
                bool locked = topRank > userTierRank;

                var row = new BufferedPanel { Name = "CompanionRow_" + item.Id, Dock = DockStyle.Top, Height = S(112), BackColor = palette.Card };
                var sketch = new BufferedPanel { Location = new Point(0, S(12)), Size = new Size(S(112), S(84)), BackColor = palette.Card };
                float scale = uiScale;
                sketch.Paint += delegate(object sender, PaintEventArgs e) {
                    e.Graphics.ScaleTransform(scale, scale);
                    PaintCompanionSketch(e.Graphics, new RectangleF(0, 0, 111, 83), item.Id, dark);
                };
                row.Controls.Add(sketch);

                var title = new Label { Text = item.Name, Font = boldFont, ForeColor = palette.Foreground, BackColor = palette.Card, AutoSize = true, Location = new Point(S(126), S(10)) };
                row.Controls.Add(title);
                var badges = new FlowLayoutPanel { Name = "CompanionBadges_" + item.Id, AutoSize = true, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty };
                var tiers = new List<string> { "free" };
                tiers.AddRange(item.UpgradeTiers);
                foreach (string tier in tiers) {
                    int rank = LocalApiServer.TierRank(tier);
                    string text = rank == 0 ? Localization.T("plugins.companion.free", "免费可用") : FormatSkinLockBadge(tier);
                    badges.Controls.Add(new ControlCenterBadge(text, palette, dark, subFont, rank <= userTierRank || trialUnlocked ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted, false, true, uiScale) { Margin = Sp(0, 0, 8, 0) });
                }
                badges.Location = new Point(S(126), S(33));
                row.Controls.Add(badges);
                var summary = new Label { Text = item.Summary, Font = subFont, ForeColor = secondary, BackColor = palette.Card, AutoSize = false, Location = new Point(S(126), S(60)) };
                row.Controls.Add(summary);

                var buttons = new FlowLayoutPanel { WrapContents = false, FlowDirection = FlowDirection.LeftToRight, BackColor = palette.Card, Margin = Padding.Empty };
                Action<string, Control> addButton = delegate(string name, Control button) {
                    button.Name = name + item.Id;
                    button.Margin = Sp(8, 0, 0, 0);
                    buttons.Controls.Add(button);
                };
                if (locked && !hasBadge) {
                    var tryBtn = CreateActionButton(trialUnlocked ? Localization.T("plugins.companion.trying", "试摆中") : Localization.T("plugins.companion.try", "5 分钟实景试摆"),
                        delegate { SetCompanionFromControlCenter(skinExe, item, true, true); });
                    tryBtn.Enabled = skinExe != null && !(trialUnlocked && enabled);
                    addButton("CompanionTry_", tryBtn);
                }
                if (locked) addButton("CompanionUpgrade_", CreateActionButton(Localization.T("plugins.companion.upgrade", "补差升档"), delegate { SelectPage(ControlCenterPage.Diagnostics); }));
                string toggleText = !enabled ? Localization.T("plugins.companion.enable", "启用")
                    : skinRunning ? Localization.T("plugins.companion.disable", "停用") : Localization.T("plugins.companion.start", "启动");
                var toggleBtn = CreateActionButton(toggleText, delegate { SetCompanionFromControlCenter(skinExe, item, !enabled || !skinRunning, false); }, false, !enabled || !skinRunning);
                toggleBtn.Enabled = skinExe != null || enabled;
                addButton("CompanionToggle_", toggleBtn);
                row.Controls.Add(buttons);

                Action place = delegate {
                    Size pref = buttons.GetPreferredSize(Size.Empty);
                    // Sized explicitly: the strip must not reach down over the summary below it.
                    buttons.Bounds = new Rectangle(Math.Max(S(126) + title.Width, row.ClientSize.Width - pref.Width), S(10), pref.Width, Math.Min(pref.Height, S(48)));
                    summary.Size = new Size(Math.Max(S(120), row.ClientSize.Width - S(130)), S(44));
                };
                row.Layout += delegate { place(); };
                place();
                rows.Add(row);
            }
            for (int i = rows.Count - 1; i >= 0; i--) card.Controls.Add(rows[i]);
            return card;
        }

        void LaunchOrSwitchSkinFromControlCenter(string skinExe, string skinFileName, string displayName) {
            bool autoEnabledApi;
            if (!EnsureSkinPluginReady(skinExe, out autoEnabledApi)) return;
            string launchErr;
            if (SkinPluginLauncher.LaunchOrSwitchSkin(skinExe, skinFileName, out launchErr)) {
                string label = String.IsNullOrWhiteSpace(displayName) ? (skinFileName ?? "默认皮肤") : displayName;
                ShowNotice(autoEnabledApi
                    ? "已自动开启本机只读开放接口并启用皮肤：" + label
                    : (SkinPluginLauncher.IsRunning() ? "已切换桌面插件皮肤：" + label : "已启动桌面插件：" + label));
                RebuildCurrentPage();
                skinStateTimer.Stop();
                skinStateTimer.Start();
            } else {
                ShowNotice(launchErr ?? "启动或切换桌面插件失败");
            }
        }

        bool UpdateSkinPluginOption(Action<SkinPluginOptions> mutate, string successNotice) {
            string err;
            if (!SkinPluginLauncher.UpdateOptions(mutate, out err)) {
                ShowNotice(err ?? "保存桌面插件设置失败");
                return false;
            }
            if (SkinPluginLauncher.IsRunning()) {
                SkinPluginLauncher.SendReload();
            }
            lastDataSignature = ComputeDataSignature();
            if (!String.IsNullOrEmpty(successNotice)) ShowNotice(successNotice);
            return true;
        }

        List<SkinJsonLivePreviewRenderer.PreviewDeviceData> BuildSkinPreviewDevices() {
            var list = new List<SkinJsonLivePreviewRenderer.PreviewDeviceData>();
            var all = BuildDeviceItems();
            for (int i = 0; i < all.Count && list.Count < 6; i++) {
                var it = all[i];
                if (it == null || it.IsShowcase || it.IsAudioOnly || it.Capability != DeviceBatteryCapability.Supported) continue;
                bool online = it.Battery != null && it.Battery.Fresh;
                bool charging = online && it.Battery.Charging;
                int? pct = it.Battery != null ? it.Battery.Percent : (int?)null;
                bool low = pct.HasValue && pct.Value <= DeviceSettings.Current.WarningThreshold && !charging;
                list.Add(new SkinJsonLivePreviewRenderer.PreviewDeviceData {
                    Id = it.Key,
                    Name = it.Name,
                    Kind = it.Kind,
                    Transport = it.Transport,
                    Percent = pct,
                    Charging = charging,
                    Low = low,
                    Online = online,
                    BudsLeft = it.Buds != null ? it.Buds.Left : (int?)null,
                    BudsRight = it.Buds != null ? it.Buds.Right : (int?)null,
                    BudsCase = it.Buds != null ? it.Buds.Case : (int?)null,
                    BudsLeftCharging = it.Buds != null && it.Buds.LeftCharging,
                    BudsRightCharging = it.Buds != null && it.Buds.RightCharging,
                    BudsCaseCharging = it.Buds != null && it.Buds.CaseCharging,
                    DpiCurrent = it.CurrentDpi
                });
            }
            return list;
        }

        static string FormatSkinLockBadge(string minTier) {
            string norm = LocalApiServer.NormalizeSupporterTier(minTier);
            if (norm == "founder") return Localization.T("plugins.lock.founder", "★ 曜金独占");
            if (norm == "coffee") return Localization.T("plugins.lock.coffee", "☕ 咖啡解锁");
            if (norm == "supporter") return Localization.T("plugins.lock.supporter", "✦ 支持者解锁");
            return "";
        }

        void AttachTierBadgeOverlay(Control card, string text, Color bgColor, Color fgColor, EventHandler onClick) {
            if (card == null || String.IsNullOrEmpty(text)) return;
            var badge = new Label {
                Name = "SkinTierBadgeOverlay",
                Text = text,
                AutoSize = true,
                Font = new Font(subFont.FontFamily, Math.Max(8f, subFont.Size - 1.2f), FontStyle.Bold),
                BackColor = bgColor,
                ForeColor = fgColor,
                Padding = Sp(6, 2, 6, 2),
                Cursor = Cursors.Hand,
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            card.Controls.Add(badge);
            badge.BringToFront();
            Action reposition = delegate {
                if (badge.IsDisposed || card.IsDisposed) return;
                badge.Location = new Point(Math.Max(S(8), card.ClientSize.Width - badge.Width - S(10)), S(10));
            };
            card.SizeChanged += delegate { reposition(); };
            card.Layout += delegate { reposition(); };
            reposition();
            if (onClick != null) badge.Click += onClick;
        }

        Control CreateSkinGalleryGrid(string name, List<SkinPluginEntry> entries, string selectedSkin, bool skinRunning, string skinExe, IList<SkinJsonLivePreviewRenderer.PreviewDeviceData> liveDevices, string userTier, bool trialActive) {
            int userRank = LocalApiServer.TierRank(userTier);
            int rows = (entries.Count + 1) / 2;
            int rowH = S(138);
            var grid = new TableLayoutPanel {
                Name = name,
                Dock = DockStyle.Top,
                ColumnCount = 2,
                RowCount = Math.Max(1, rows),
                Height = Math.Max(1, rows) * rowH,
                BackColor = palette.WindowBackground,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            for (int r = 0; r < rows; r++) {
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, rowH));
            }
            for (int i = 0; i < entries.Count; i++) {
                var item = entries[i];
                int reqRank = item.IsUserCustom ? 0 : LocalApiServer.TierRank(item.MinTier);
                bool lockedForTier = !item.IsUserCustom && reqRank > userRank && !trialActive;
                bool isSel = !lockedForTier && String.Equals(item.FileName, selectedSkin, StringComparison.OrdinalIgnoreCase);
                var card = new ControlCenterSkinGalleryCard(item, palette, dark, isSel, skinRunning, uiScale, liveDevices, lockedForTier);
                int col = i % 2;
                int row = i / 2;
                card.Margin = Sp(col == 0 ? 0 : 6, 0, col == 0 ? 6 : 0, 10);

                Action openLockedHook = delegate {
                    string lockLabel = FormatSkinLockBadge(item.MinTier);
                    if (userRank == 0) {
                        ShowNotice(Localization.Format("plugins.lock.free_prompt", "「{0}」为 {1}：可先体验 5 分钟实景试摆，或前往支持解锁永久常驻", item.DisplayName, lockLabel));
                    } else {
                        ShowNotice(Localization.Format("plugins.lock.upgrade_prompt", "「{0}」需 {1}：已购支持者可直接补差升档解锁，点击前往支持页", item.DisplayName, lockLabel));
                    }
                    using (var dlg = new SkinLivePreviewDialog(palette, dark, item, liveDevices, null, true, delegate {
                        SelectPage(ControlCenterPage.Diagnostics);
                    })) {
                        dlg.ShowDialog(this);
                    }
                };

                card.Chosen += delegate {
                    if (lockedForTier) {
                        openLockedHook();
                        return;
                    }
                    LaunchOrSwitchSkinFromControlCenter(skinExe, item.FileName, item.DisplayName);
                };
                card.PreviewRequested += delegate {
                    if (lockedForTier) {
                        openLockedHook();
                        return;
                    }
                    using (var dlg = new SkinLivePreviewDialog(
                        palette,
                        dark,
                        item,
                        liveDevices,
                        delegate { LaunchOrSwitchSkinFromControlCenter(skinExe, item.FileName, item.DisplayName); },
                        false,
                        null)) {
                        dlg.ShowDialog(this);
                    }
                };

                if (lockedForTier) {
                    string lockBadge = FormatSkinLockBadge(item.MinTier);
                    Color bBg = reqRank >= 3
                        ? Color.FromArgb(dark ? 225 : 240, 56, 40, 12)
                        : (reqRank == 2 ? Color.FromArgb(dark ? 225 : 240, 44, 34, 62) : Color.FromArgb(dark ? 220 : 235, 30, 41, 59));
                    Color bFg = reqRank >= 3
                        ? Color.FromArgb(255, 254, 240, 138)
                        : (reqRank == 2 ? Color.FromArgb(255, 216, 180, 254) : Color.FromArgb(255, 253, 230, 138));
                    AttachTierBadgeOverlay(card, lockBadge, bBg, bFg, delegate { openLockedHook(); });
                } else if (item.IsUserCustom && userRank >= 3) {
                    AttachTierBadgeOverlay(
                        card,
                        Localization.T("plugins.badge.founder_creator", "★ 曜金创作者"),
                        Color.FromArgb(230, 56, 40, 12),
                        Color.FromArgb(255, 254, 240, 138),
                        delegate { LaunchOrSwitchSkinFromControlCenter(skinExe, item.FileName, item.DisplayName); });
                }

                grid.Controls.Add(card, col, row);
            }
            return grid;
        }

        Control BuildDesktopPluginsPage() {
            var widgetJumpBtn = CreateActionButton(Localization.T("plugins.widget_btn", "内置悬浮小组件"), delegate {
                selectedPlacementCard = 1;
                SelectPage(ControlCenterPage.Placement);
            });
            widgetJumpBtn.Name = "DesktopPluginsOpenWidgetButton";
            var root = CreatePageRoot(
                Localization.T("plugins.title", "桌面插件"),
                Localization.T("plugins.subtitle", "常驻桌面的独立声明式 JSON 透明卡片插件，与内置悬浮小组件互不干扰，支持一键切换与热重载"),
                widgetJumpBtn);
            var pref = DeviceSettings.Current;
            string skinExe = SkinPluginLauncher.FindExecutable();
            bool skinRunning = SkinPluginLauncher.IsRunning();
            var pluginOpts = SkinPluginLauncher.ReadOptions();
            string selectedSkin = pluginOpts.SkinName ?? SkinPluginLauncher.DefaultSkinFileName;
            var discoveredSkins = SkinPluginLauncher.DiscoverSkins(skinExe);
            var activeBadge = SupporterBadgeVerifier.ResolveActive(pref);
            string userTier = LocalApiController.ResolveSupporterTier(activeBadge);
            int userTierRank = LocalApiServer.TierRank(userTier);
            bool trialUnlocked = activeBadge == null && SupporterTrialManager.IsTrialActive;

            var cardSkins = new List<SkinPluginEntry>();
            var compactSkins = new List<SkinPluginEntry>();
            var collectorSkins = new List<SkinPluginEntry>();
            var customSkins = new List<SkinPluginEntry>();
            string activeDisplayName = SafeSkinBaseName(selectedSkin);
            for (int i = 0; i < discoveredSkins.Count; i++) {
                var item = discoveredSkins[i];
                int reqRank = item.IsUserCustom ? 0 : LocalApiServer.TierRank(item.MinTier);
                if (String.Equals(item.FileName, selectedSkin, StringComparison.OrdinalIgnoreCase) && !String.IsNullOrWhiteSpace(item.DisplayName)) {
                    activeDisplayName = item.DisplayName;
                }
                if (item.IsUserCustom) {
                    customSkins.Add(item);
                } else if (reqRank > 0) {
                    collectorSkins.Add(item);
                } else if (String.Equals(item.Category, "card", StringComparison.OrdinalIgnoreCase)) {
                    cardSkins.Add(item);
                } else {
                    compactSkins.Add(item);
                }
            }

            // 1. Status & Auto-start card
            var statusCard = CreateCard(new Padding(16, 8, 16, 8));
            statusCard.Dock = DockStyle.Top;
            statusCard.Name = "SkinPluginCard";
            var statusRows = new List<Control>();

            var statusBtns = new FlowLayoutPanel {
                AutoSize = false,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = palette.Card,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            var statusBadge = new ControlCenterBadge(
                skinRunning ? Localization.T("plugins.badge.running", "运行中") : (skinExe != null ? Localization.T("plugins.badge.stopped", "未运行") : Localization.T("plugins.badge.unbuilt", "未构建")),
                palette,
                dark,
                subFont,
                skinRunning ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted,
                skinRunning,
                true,
                uiScale);
            statusBadge.Margin = Sp(0, 4, 10, 0);
            statusBtns.Controls.Add(statusBadge);

            if (skinRunning) {
                var rescueBtn = CreateActionButton(Localization.T("plugins.btn.rescue", "归位解锁"), delegate {
                    SkinPluginLauncher.SendRescue();
                    ShowNotice("已向桌面插件发送归位与解除穿透指令");
                });
                rescueBtn.Name = "SkinPluginRescueButton";
                rescueBtn.Margin = Sp(0, 0, 8, 0);
                statusBtns.Controls.Add(rescueBtn);

                var stopBtn = CreateActionButton(Localization.T("plugins.btn.stop", "停止插件"), delegate {
                    SkinPluginLauncher.SendExit();
                    ShowNotice("已发送停止信号，桌面插件即将优雅退出");
                    RebuildCurrentPage();
                    skinStateTimer.Stop();
                    skinStateTimer.Start();
                });
                stopBtn.Name = "SkinPluginStopButton";
                stopBtn.Margin = Padding.Empty;
                statusBtns.Controls.Add(stopBtn);
            } else {
                var launchBtn = CreateActionButton(skinExe != null ? Localization.T("plugins.btn.launch", "一键启动") : Localization.T("plugins.badge.unbuilt", "未构建"), delegate {
                    LaunchOrSwitchSkinFromControlCenter(skinExe, selectedSkin, activeDisplayName);
                }, false, skinExe != null);
                launchBtn.Name = "SkinPluginLaunchButton";
                launchBtn.Enabled = skinExe != null;
                launchBtn.Margin = Padding.Empty;
                statusBtns.Controls.Add(launchBtn);
            }
            if(skinExe!=null) {
                var recoverBtn=CreateActionButton("恢复并重启",delegate {
                    if(SkinPluginLauncher.IsRunning()) {
                        SkinPluginLauncher.SendRescue();
                        SkinPluginLauncher.Watchdog.ManualReset();
                        ShowNotice("已复位看门狗并恢复桌面插件");
                    } else {
                        SkinPluginLauncher.Watchdog.ManualReset();
                        LaunchOrSwitchSkinFromControlCenter(skinExe,selectedSkin,activeDisplayName);
                    }
                    RebuildCurrentPage();
                });
                recoverBtn.Name="SkinPluginRecoverButton";statusBtns.Controls.Add(recoverBtn);
            }
            statusBtns.PerformLayout();
            var skinBtnPref = statusBtns.GetPreferredSize(Size.Empty);
            statusBtns.Size = new Size(Math.Max(S(148), skinBtnPref.Width + S(6)), Math.Max(S(30), skinBtnPref.Height));

            string skinStatusSub = skinRunning
                ? "运行中 · 当前皮肤：" + activeDisplayName + "（按住 Ctrl+左Alt 可临时解锁拖动）"
                : skinExe != null
                    ? "未运行 · 点击右侧「一键启动」或下方任意卡片即可拉起（自动开启本机只读接口）"
                    : "未找到 MyFinderSkinWidget.exe（运行 plugins\\transparent-skin-widget\\build.ps1 生成）";
            if(!String.IsNullOrEmpty(owner.SkinWatchdogStatus))skinStatusSub+=" · "+owner.SkinWatchdogStatus;
            var skinStatusRow = CreateSettingRow(Localization.T("plugins.process.title", "透明桌面插件进程"), skinStatusSub, statusBtns, false);
            skinStatusRow.Name = "SkinPluginStatusRow";
            statusRows.Add(skinStatusRow);

            var skinAutoToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.SkinPluginAutoStart, Enabled = skinExe != null || pref.SkinPluginAutoStart };
            skinAutoToggle.Name = "SkinPluginAutoStartToggle";
            skinAutoToggle.Toggled += delegate {
                if (skinAutoToggle.Checked) {
                    if (SkinPluginLauncher.FindExecutable() == null) {
                        skinAutoToggle.Checked = false;
                        ShowNotice("未找到桌面插件程序，无法开启随主程序自动启动");
                        return;
                    }
                    if (!UpdatePreference(delegate(AudioBindings p) {
                        p.SkinPluginAutoStart = true;
                        if (p.LocalApi == null) p.LocalApi = new LocalApiSettings();
                        p.LocalApi.Enabled = true;
                    })) {
                        skinAutoToggle.Checked = false;
                        return;
                    }
                    ShowNotice(owner.LocalApiRunning
                        ? "已开启桌面插件随主程序自动启动（已同步启用本机只读接口）"
                        : "已开启随主程序自启，但本机只读接口未就绪：" + (owner.LocalApiError ?? "请检查端口占用"));
                } else {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.SkinPluginAutoStart = false; }, delegate {
                        ShowNotice("已关闭桌面插件随主程序自动启动（本机只读接口保持现状）");
                    });
                }
            };
            var skinAutoRow = CreateSettingRow(Localization.T("plugins.autostart.title", "随主程序自动启动"), Localization.T("plugins.autostart.desc", "主程序启动且本机只读接口就绪时，自动拉起上次选定的桌面插件皮肤"), skinAutoToggle, true);
            skinAutoRow.Name = "SkinPluginAutoStartRow";
            statusRows.Add(skinAutoRow);

            for (int i = statusRows.Count - 1; i >= 0; i--) statusCard.Controls.Add(statusRows[i]);

            // 2. Bidirectional plugin window options & custom folder card
            var behaviorCard = CreateCard(new Padding(16, 8, 16, 8));
            behaviorCard.Dock = DockStyle.Top;
            behaviorCard.Name = "SkinPluginBehaviorCard";
            var behaviorRows = new List<Control>();

            var clickThroughToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pluginOpts.ClickThrough };
            clickThroughToggle.Name = "SkinPluginClickThroughToggle";
            clickThroughToggle.Toggled += delegate {
                bool next = clickThroughToggle.Checked;
                if (!UpdateSkinPluginOption(delegate(SkinPluginOptions o) { o.ClickThrough = next; },
                    next ? "已开启桌面插件鼠标穿透（按住 Ctrl+左Alt 可临时解锁拖动）" : "已关闭桌面插件鼠标穿透，可直接拖动卡片")) {
                    clickThroughToggle.Checked = !next;
                }
            };
            var clickThroughRow = CreateSettingRow(Localization.T("plugins.click_through.title", "锁定位置（鼠标穿透）"), Localization.T("plugins.click_through.desc", "开启后点击直接穿透到底层窗口；按住 Ctrl+左Alt 可临时恢复拖动"), clickThroughToggle, false);
            clickThroughRow.Name = "SkinPluginClickThroughRow";
            behaviorRows.Add(clickThroughRow);

            var topMostToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pluginOpts.TopMost };
            topMostToggle.Name = "SkinPluginTopMostToggle";
            topMostToggle.Toggled += delegate {
                bool next = topMostToggle.Checked;
                if (!UpdateSkinPluginOption(delegate(SkinPluginOptions o) { o.TopMost = next; },
                    next ? "已开启桌面插件窗口置顶（总在最前）" : "已取消桌面插件置顶，适合常驻桌面壁纸")) {
                    topMostToggle.Checked = !next;
                }
            };
            var topMostRow = CreateSettingRow(Localization.T("plugins.topmost.title", "总在最前（窗口置顶）"), Localization.T("plugins.topmost.desc", "开启后悬浮于普通窗口之上；关闭时更适合作为常驻桌面壁纸卡片"), topMostToggle, true);
            topMostRow.Name = "SkinPluginTopMostRow";
            behaviorRows.Add(topMostRow);

            int[] opacityValues = { 60, 75, 90, 100 };
            string[] opacityLabels = { "60%", "75%", "90%", "100%" };
            int opacityIdx = 3;
            int minOpacityDiff = int.MaxValue;
            for (int i = 0; i < opacityValues.Length; i++) {
                int diff = Math.Abs(pluginOpts.OpacityPercent - opacityValues[i]);
                if (diff < minOpacityDiff) { minOpacityDiff = diff; opacityIdx = i; }
            }
            int committedOpacityIdx = opacityIdx;
            ControlCenterSegments opacitySeg = null;
            opacitySeg = (ControlCenterSegments)CreateSegmentedChoices(opacityLabels, opacityIdx, delegate(int idx) {
                int targetOpacity = opacityValues[idx];
                if (UpdateSkinPluginOption(delegate(SkinPluginOptions o) { o.OpacityPercent = targetOpacity; },
                    "桌面插件整体不透明度已调整为 " + targetOpacity + "%")) {
                    committedOpacityIdx = idx;
                } else if (opacitySeg != null && !opacitySeg.IsDisposed) {
                    opacitySeg.SetSelectedIndex(committedOpacityIdx);
                }
            });
            opacitySeg.Name = "SkinPluginOpacitySegments";
            var opacityRow = CreateSettingRow(Localization.T("plugins.opacity.title", "整体不透明度"), Localization.T("plugins.opacity.desc", "实时调节桌面插件的整体显示强度，支持 60%–100% 快捷档位"), opacitySeg, true);
            opacityRow.Name = "SkinPluginOpacityRow";
            behaviorRows.Add(opacityRow);

            var showPhotosToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.SkinPluginShowDevicePhotos };
            showPhotosToggle.Name = "SkinPluginShowPhotosToggle";
            showPhotosToggle.Toggled += delegate {
                bool next = showPhotosToggle.Checked;
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.SkinPluginShowDevicePhotos = next; }, delegate {
                    owner.NotifyLocalApiDataChanged();
                    ShowNotice(next ? "桌面插件已优先显示自定义设备真机图（未配图回退矢量图标）" : "桌面插件已切回经典矢量设备图标");
                });
            };
            var showPhotosRow = CreateSettingRow("优先显示设备真机图", "在桌面插件中绘制已配置的透明真机图；图片路径仅经令牌校验的本机接口交给桌面插件，未配图自动回退矢量图标", showPhotosToggle, true);
            showPhotosRow.Name = "SkinPluginShowPhotosRow";
            behaviorRows.Add(showPhotosRow);

            var openSkinDirBtn = CreateActionButton(Localization.T("plugins.folder.open_btn", "打开目录"), delegate {
                try {
                    if (SkinPluginLauncher.HasReparsePointInPath(SkinPluginLauncher.UserSkinsDirectory)) {
                        ShowNotice(Localization.T("plugins.folder.symlink_blocked", "自定义皮肤目录包含符号链接，已拒绝打开"));
                        return;
                    }
                    string dir = SkinPluginLauncher.OpenUserSkinsFolder(skinExe);
                    ShowNotice(Localization.Format("plugins.folder.opened", "已打开自定义皮肤目录（升级主程序不覆盖）：{0}", dir));
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("skin_plugin", "open_folder_ui:" + ex.GetType().Name);
                    ShowNotice(Localization.Format("plugins.folder.open_failed", "无法打开自定义皮肤目录：{0}", SafeDiagnostic.Clean(ex.Message)));
                }
            });
            openSkinDirBtn.Name = "SkinPluginOpenFolderButton";
            var skinFolderRow = CreateSettingRow(Localization.T("plugins.folder.title", "自定义皮肤目录"), Localization.T("plugins.folder.desc", "将 .json 皮肤放入该目录即可实时热重载，主程序升级不会覆盖"), openSkinDirBtn, true);
            skinFolderRow.Name = "SkinPluginFolderRow";
            behaviorRows.Add(skinFolderRow);

            // OpenUI-style AI skin prompt copy, coffee/founder preset picker & tier-gated clipboard import row
            int customSlotLimit = SkinClipboardImporter.ResolveCustomSkinSlotLimit(userTier);
            int customUsedCount = customSkins.Count;
            string slotSummary = customSlotLimit >= Int32.MaxValue
                ? Localization.T("plugins.ai.slot_unlimited", "无限套数")
                : Localization.Format("plugins.ai.slot_quota", "{0}/{1} 套", customUsedCount, customSlotLimit);

            var aiBtns = new FlowLayoutPanel {
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = palette.Card,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            var copyPromptBtn = CreateActionButton(Localization.T("plugins.ai.copy_prompt_btn", "复制 AI 皮肤生成提示词"), delegate {
                try {
                    Clipboard.SetText(SkinClipboardImporter.BuildAiSkinPrompt(userTier, "default"));
                    ShowNotice(Localization.T("plugins.ai.copy_prompt_ok", "已复制 Schema v1.2 提示词模板，粘贴给任意 AI 描述你想要的桌搭风格即可生成 JSON"));
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("skin_plugin", "copy_ai_prompt:" + ex.GetType().Name);
                    ShowNotice(Localization.T("plugins.ai.clipboard_unavailable", "无法访问系统剪贴板，请稍后重试"));
                }
            });
            copyPromptBtn.Name = "SkinPluginCopyAiPromptButton";
            copyPromptBtn.Margin = Sp(0, 0, 8, 0);
            aiBtns.Controls.Add(copyPromptBtn);

            if (userTierRank >= 2) {
                var presetBtn = CreateActionButton(Localization.T("plugins.ai.preset_btn", "风格预设 ▾"), delegate { });
                presetBtn.Name = "SkinPluginAiPresetButton";
                presetBtn.Margin = Sp(0, 0, 8, 0);
                presetBtn.Click += delegate {
                    var cm = new ContextMenuStrip();
                    Action<string, string, bool> addPreset = delegate(string label, string presetKey, bool founderOnly) {
                        var mi = new ToolStripMenuItem(label) { Enabled = !founderOnly || userTierRank >= 3 };
                        mi.Click += delegate {
                            try {
                                Clipboard.SetText(SkinClipboardImporter.BuildAiSkinPrompt(userTier, presetKey));
                                ShowNotice(Localization.Format("plugins.ai.preset_copied", "已复制「{0}」AI 风格预设提示词模板", label));
                            } catch (Exception ex) {
                                SafeDiagnostic.Transition("skin_plugin", "copy_ai_preset:" + ex.GetType().Name);
                                ShowNotice(Localization.T("plugins.ai.clipboard_unavailable", "无法访问系统剪贴板，请稍后重试"));
                            }
                        };
                        cm.Items.Add(mi);
                    };
                    addPreset(Localization.T("plugins.ai.preset.carbon", "碳纤维金属舱（咖啡+）"), "carbon-pro", false);
                    addPreset(Localization.T("plugins.ai.preset.brushed", "拉丝金属战术 HUD（咖啡+）"), "brushed-hud", false);
                    addPreset(Localization.T("plugins.ai.preset.splitflap", "航站机械翻页牌（咖啡+）"), "split-flap", false);
                    cm.Items.Add(new ToolStripSeparator());
                    addPreset(Localization.T("plugins.ai.preset.founder_gold", "★ 18K 曜金声学殿堂（曜金独占）"), "founder-gold", true);
                    addPreset(Localization.T("plugins.ai.preset.holo_prism", "★ 全息棱镜流光矩阵（曜金独占）"), "holo-prism", true);
                    cm.Show(presetBtn, new Point(0, presetBtn.Height));
                };
                aiBtns.Controls.Add(presetBtn);
            }

            var importClipBtn = CreateActionButton(Localization.T("plugins.ai.import_clipboard_btn", "从剪贴板导入皮肤"), delegate {
                string clipText = null;
                try {
                    if (Clipboard.ContainsText()) clipText = Clipboard.GetText();
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("skin_plugin", "read_ai_clipboard:" + ex.GetType().Name);
                    ShowNotice(Localization.T("plugins.ai.clipboard_unavailable", "无法访问系统剪贴板，请稍后重试"));
                    return;
                }
                if (clipText != null && clipText.Length > SkinClipboardImporter.MaxClipboardChars) {
                    ShowNotice(Localization.T("plugins.ai.err.too_large", "皮肤 JSON 超过 256 KiB 安全上限"));
                    return;
                }
                string savedFile, skinName, impErr;
                if (!SkinClipboardImporter.TryImportFromClipboardText(clipText, SkinPluginLauncher.UserSkinsDirectory, userTier, out savedFile, out skinName, out impErr)) {
                    ShowNotice(impErr ?? Localization.T("plugins.ai.import_failed", "剪贴板中未检测到有效的声明式皮肤 JSON"));
                    return;
                }
                if (SkinPluginLauncher.IsRunning()) {
                    string switchErr;
                    if (SkinPluginLauncher.LaunchOrSwitchSkin(skinExe, savedFile, out switchErr)) {
                        ShowNotice(Localization.Format("plugins.ai.import_applied", "已安全校验并热加载新皮肤：{0}（{1}）", skinName, savedFile));
                    } else {
                        SkinPluginLauncher.SendReload();
                        ShowNotice(Localization.Format("plugins.ai.import_saved", "已导入自定义皮肤到用户目录：{0}（{1}）", skinName, savedFile));
                    }
                } else {
                    ShowNotice(Localization.Format("plugins.ai.import_saved", "已导入自定义皮肤到用户目录：{0}（{1}）", skinName, savedFile));
                }
                RebuildCurrentPage();
            }, false, true);
            importClipBtn.Name = "SkinPluginImportClipboardButton";
            importClipBtn.Margin = Padding.Empty;
            aiBtns.Controls.Add(importClipBtn);

            var aiSkinRow = CreateSettingRow(
                Localization.Format("plugins.ai.title_with_slot", "AI 一句话造皮肤（Schema v1.2 · {0}）", slotSummary),
                Localization.T("plugins.ai.desc", "复制自描述 Schema v1.2 提示词给任意 AI 生成皮肤 JSON，回贴剪贴板即可自动剥离围栏、零脚本白名单校验并热加载"),
                aiBtns,
                true);
            aiSkinRow.Name = "SkinPluginAiRow";
            behaviorRows.Add(aiSkinRow);

            // Local-only unmatched brand category pack hint row (01..08, 10-35 MB; never fetches single images online)
            var currentDevices = BuildDeviceItems();
            var packHints = CardImagePackMatcher.BuildUnmatchedPackHints(currentDevices, pref);
            string packDesc = packHints.Count > 0
                ? CardImagePackMatcher.FormatUnmatchedPackSummary(packHints)
                : Localization.T("plugins.pack_hint.all_matched", "当前在线设备均已配置本地真机图；也可以随时按需导入 01–08 品类分包 ZIP（10–35 MB）");
            var packBtns = new FlowLayoutPanel {
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = palette.Card,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            var getPackBtn = CreateActionButton(Localization.T("plugins.pack_hint.mirror_btn", "获取品类分包 ▾"), delegate { });
            getPackBtn.Click += delegate {
                UpdateCloudMirrorMenu.Show(
                    getPackBtn,
                    delegate(string url) { ControlCenterTokens.SafeOpenWebUrl(url); },
                    CustomDeviceCardImageStore.OfficialCardImagePackMirrors,
                    UpdateCloudMirrorMenu.CopyExtractCodeSafely);
            };
            getPackBtn.Name = "SkinPluginCategoryPackMirrorButton";
            getPackBtn.Margin = Sp(0, 0, 8, 0);
            packBtns.Controls.Add(getPackBtn);

            var importZipBtn = CreateActionButton(Localization.T("plugins.pack_hint.import_zip_btn", "ZIP 免解压导入"), delegate {
                using (var ofd = new OpenFileDialog {
                    Title = Localization.T("plugins.pack_hint.zip_dialog_title", "选择外设透明图品类分包 (.zip)"),
                    Filter = "ZIP (*.zip)|*.zip",
                    CheckFileExists = true
                }) {
                    if (ofd.ShowDialog(this) != DialogResult.OK || String.IsNullOrWhiteSpace(ofd.FileName)) return;
                    var devs = BuildDeviceItems();
                    var candidates = CardImagePackMatcher.MatchZip(ofd.FileName, devs);
                    using (var dlg = new CardImageBatchMatchDialog(palette, dark, Path.GetFileName(ofd.FileName), candidates)) {
                        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.SelectedCandidates == null || dlg.SelectedCandidates.Count == 0) return;
                        int applied = 0;
                        string applyErr = null;
                        if (UpdatePreference(delegate(AudioBindings p) {
                            CardImagePackMatcher.ApplySelectedMatches(ofd.FileName, true, dlg.SelectedCandidates, p, out applied, out applyErr);
                        })) {
                            if (!String.IsNullOrEmpty(applyErr)) ShowNotice(applyErr);
                            else {
                                owner.NotifyLocalApiDataChanged();
                                ShowNotice(Localization.Format("plugins.pack_hint.zip_applied", "已从品类分包免解压匹配并应用 {0} 台设备真机图", applied));
                                RebuildCurrentPage();
                            }
                        }
                    }
                }
            });
            importZipBtn.Name = "SkinPluginImportPackZipButton";
            importZipBtn.Margin = Padding.Empty;
            packBtns.Controls.Add(importZipBtn);

            var packHintRow = CreateSettingRow(
                Localization.T("plugins.pack_hint.title", "外设真机图品类分包（01–08）"),
                packDesc,
                packBtns,
                true);
            packHintRow.Name = "SkinPluginPackHintRow";
            behaviorRows.Add(packHintRow);

            for (int i = behaviorRows.Count - 1; i >= 0; i--) behaviorCard.Controls.Add(behaviorRows[i]);

            // Assemble sections top-to-bottom
            var sections = new List<Control>();
            var livePreviewDevices = BuildSkinPreviewDevices();
            sections.Add(CreateSectionHeading(Localization.T("plugins.section.status", "运行状态与启动"), 2));
            sections.Add(statusCard);
            sections.Add(CreateSectionHeading(Localization.T("plugins.section.companions", "桌面伴生摆件（4 大新形态）"), 16));
            sections.Add(CreateCompanionGallery(skinExe, skinRunning, pluginOpts, userTierRank, activeBadge != null, trialUnlocked));

            if (cardSkins.Count > 0) {
                sections.Add(CreateSectionHeading(Localization.Format("plugins.section.card_skins", "常驻桌面卡片（{0} 套）", cardSkins.Count), 16));
                sections.Add(CreateSkinGalleryGrid("SkinGalleryCardGrid", cardSkins, selectedSkin, skinRunning, skinExe, livePreviewDevices, userTier, trialUnlocked));
            }
            if (compactSkins.Count > 0) {
                sections.Add(CreateSectionHeading(Localization.Format("plugins.section.compact_skins", "经典紧凑皮肤（{0} 套）", compactSkins.Count), 12));
                sections.Add(CreateSkinGalleryGrid("SkinGalleryCompactGrid", compactSkins, selectedSkin, skinRunning, skinExe, livePreviewDevices, userTier, trialUnlocked));
            }
            if (customSkins.Count > 0) {
                string customHeading = userTierRank >= 3
                    ? Localization.Format("plugins.section.custom_skins_founder", "我的自定义皮肤（{0} 套 · ★ 曜金创作者）", customSkins.Count)
                    : Localization.Format("plugins.section.custom_skins", "我的自定义皮肤（{0} 套）", customSkins.Count);
                sections.Add(CreateSectionHeading(customHeading, 12));
                sections.Add(CreateSkinGalleryGrid("SkinGalleryCustomGrid", customSkins, selectedSkin, skinRunning, skinExe, livePreviewDevices, userTier, trialUnlocked));
            }
            if (cardSkins.Count == 0 && compactSkins.Count == 0 && customSkins.Count == 0) {
                sections.Add(CreateSectionHeading(Localization.T("plugins.section.gallery", "皮肤画廊"), 16));
                var emptySkinsCard = CreateCard(new Padding(16));
                emptySkinsCard.Dock = DockStyle.Top;
                emptySkinsCard.Controls.Add(new Label {
                    Text = Localization.T("plugins.gallery.empty", "未发现可用皮肤文件。请先构建桌面插件或在下方自定义目录中放入 .json 皮肤。"),
                    Font = subFont,
                    ForeColor = secondary,
                    BackColor = palette.Card,
                    AutoSize = true
                });
                sections.Add(emptySkinsCard);
            }

            if (collectorSkins.Count > 0) {
                string collectorHeading = trialUnlocked
                    ? Localization.Format("plugins.section.collector_trial", "典藏透明桌面皮肤（{0} 套 · {1}）", collectorSkins.Count, SupporterTrialManager.CurrentTrialBadgeText)
                    : (userTierRank >= 3
                        ? Localization.Format("plugins.section.collector_unlocked_all", "典藏透明桌面皮肤（{0} 套 · 全部已解锁）", collectorSkins.Count)
                        : Localization.Format("plugins.section.collector_locked", "典藏透明桌面皮肤（{0} 套 · 点击大图试看）", collectorSkins.Count));
                sections.Add(CreateSectionHeading(collectorHeading, 14));
                sections.Add(CreateSkinGalleryGrid("SkinGalleryCollectorGrid", collectorSkins, selectedSkin, skinRunning, skinExe, livePreviewDevices, userTier, trialUnlocked));
            }

            if (userTierRank < 3) {
                var teaserCard = CreateCard(new Padding(16, 10, 16, 10));
                teaserCard.Name = "CollectorSkinsTeaserCard";
                teaserCard.Dock = DockStyle.Top;
                var openSupportBtn = CreateActionButton(
                    userTierRank == 0
                        ? Localization.T("plugins.collector.open_support_btn", "了解支持项目 →")
                        : Localization.T("plugins.collector.upgrade_btn", "补差升档直达 →"),
                    delegate {
                        SelectPage(ControlCenterPage.Diagnostics);
                    });
                openSupportBtn.Name = "CollectorSkinsTeaserButton";
                string teaserTitle = userTierRank == 0
                    ? Localization.Format("plugins.collector.teaser_title", "典藏透明桌面皮肤（{0} 套可选）", collectorSkins.Count)
                    : Localization.T("plugins.collector.upgrade_title", "支持老用户补差升档解锁更高阶典藏皮肤与无限 AI 槽位");
                string teaserDesc = userTierRank == 0
                    ? Localization.Format("plugins.collector.teaser_desc", "核心皮肤全部永久免费；支持项目后可额外解锁以上 {0} 套典藏卡片皮肤并在桌面常驻启用", collectorSkins.Count)
                    : Localization.T("plugins.collector.upgrade_desc", "老支持者既有 6 套典藏零缩水；补差升档咖啡/曜金可解锁机械翻页牌、新粗野主义、香槟声学殿堂、全息棱镜与无限 AI 皮肤导入");
                var teaserRow = CreateSettingRow(teaserTitle, teaserDesc, openSupportBtn, false);
                teaserCard.Controls.Add(teaserRow);
                sections.Add(CreateSpacer(10));
                sections.Add(teaserCard);
            }

            sections.Add(CreateSectionHeading(Localization.T("plugins.section.behavior", "窗口行为与自定义目录"), 12));
            sections.Add(behaviorCard);
            sections.Add(CreateSpacer(18));

            // DockStyle.Top stacks bottom-to-top in child index order; assign TabIndex top-to-bottom so initial focus stays at top
            int z = 0;
            for (int i = sections.Count - 1; i >= 0; i--) {
                sections[i].TabIndex = i;
                root.Controls.Add(sections[i]);
                root.Controls.SetChildIndex(sections[i], z++);
            }
            return root;
        }

    }
}
