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
                ShowNotice(Localization.T("plugins.notice.missing", "未找到桌面插件程序，请检查安装文件"));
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
            // The pedestal exists to show the user's own device, so switch its photo on with it.
            bool autoEnabledPhotos = enable && String.Equals(info.Id, "figurine-pedestal", StringComparison.Ordinal) && !DeviceSettings.Current.SkinPluginShowDevicePhotos
                && UpdatePreference(delegate(AudioBindings p) { p.SkinPluginShowDevicePhotos = true; });
            string err;
            if (!SkinPluginLauncher.SetCompanionEnabled(skinExe, info.Id, enable, out err)) {
                ShowNotice(err ?? Localization.T("plugins.companion.failed", "切换桌面伴生摆件失败"));
                return;
            }
            if (startTrial && !SupporterTrialManager.IsTrialActive) {
                SupporterTrialManager.TryStartTrial("gold", out notice);
                owner.NotifyLocalApiDataChanged();
            } else if (autoEnabledPhotos) {
                owner.NotifyLocalApiDataChanged();
            }
            if (autoEnabledAudioControl) notice += Localization.T("plugins.companion.audio_on", "（已开启音量与静音控制，可在设置中关闭）");
            if (autoEnabledPhotos) notice += Localization.T("plugins.companion.photos_on", "（已同步开启真机图展示）");
            if (!enable && String.Equals(info.Id, "acoustic-console", StringComparison.Ordinal) && DeviceSettings.Current.AllowCompanionAudioControl) {
                notice = Localization.T("plugins.companion.audio_off", "已停用声学微控台；如需回收音量控制权可前往「设置」关闭");
            }
            ShowNotice(notice);
            RebuildCurrentPage();
            skinStateTimer.Stop();
            skinStateTimer.Start();
        }

        // Chosen preview per companion, kept so a page rebuild does not jump back to the default look.
        readonly Dictionary<string, int> companionLooks = new Dictionary<string, int>(StringComparer.Ordinal);
        // 0 = follow current Control Center theme, 1 = Day (light), 2 = Night (dark)
        int pluginsPreviewThemeMode;
        // MERGE_HOOK: pass previewDark into SkinJsonLivePreviewRenderer.DrawCachedPreview
        bool previewDark;
        internal bool PluginsPreviewDark { get { return previewDark; } }

        void ApplyPluginsPreviewThemeInPlace(Control root) {
            previewDark = pluginsPreviewThemeMode == 1 ? false : (pluginsPreviewThemeMode == 2 ? true : dark);
            if (root == null || root.IsDisposed) return;
            PropagatePluginsPreviewTheme(root);
        }

        void PropagatePluginsPreviewTheme(Control parent) {
            if (parent == null || parent.IsDisposed) return;
            var stage = parent as CompanionStage;
            if (stage != null) stage.SetPreviewDark(previewDark);
            var galleryCard = parent as ControlCenterSkinGalleryCard;
            if (galleryCard != null) galleryCard.PreviewDarkTheme = previewDark;
            var children = parent.Controls;
            for (int i = 0; i < children.Count; i++) {
                PropagatePluginsPreviewTheme(children[i]);
            }
        }

        void OpenSupportFromPlugins(bool hasBadge) {
            OpenSupportSection(hasBadge);
        }

        static string CompanionCardCopy(string id) {
            if (id == "flip-clock-vu") return Localization.T("plugins.card.clock", "翻页报时，一眼看清设备电量");
            if (id == "figurine-pedestal") return Localization.T("plugins.card.figurine", "把你的外设收入桌面精工展匣");
            if (id == "acoustic-console") return Localization.T("plugins.card.console", "一键静音麦克风，推子调音量");
            return Localization.T("plugins.card.pixel", "电量越足，小伙伴越有精神");
        }

        Control CreateCompanionGallery(string skinExe, bool skinRunning, SkinPluginOptions options, int userTierRank, bool hasBadge, bool trialUnlocked) {
            var companions = CompanionWidgetInfo.All();
            int rowCount = (companions.Count + 1) / 2;
            var grid = new TableLayoutPanel { Name = "CompanionGalleryGrid", Dock = DockStyle.Top, ColumnCount = 2, RowCount = rowCount, BackColor = palette.WindowBackground, Margin = Padding.Empty, Padding = Padding.Empty };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            // Each card reports the height it needs at a given width; both cards of a row share the larger one.
            var heights = new List<Func<int, int>>();
            for (int i = 0; i < companions.Count; i++) {
                Func<int, int> heightFor;
                var card = CreateCompanionCard(companions[i], skinExe, skinRunning, options, userTierRank, hasBadge, trialUnlocked, out heightFor);
                card.Margin = Sp(i % 2 == 0 ? 0 : 6, 0, i % 2 == 0 ? 6 : 0, 12);
                heights.Add(heightFor);
                grid.Controls.Add(card, i % 2, i / 2);
            }
            for (int r = 0; r < rowCount; r++) grid.RowStyles.Add(new RowStyle(SizeType.Absolute, S(340)));
            Action measure = delegate {
                int cardWidth = Math.Max(S(200), grid.ClientSize.Width / 2 - S(6)), total = 0;
                for (int r = 0; r < rowCount; r++) {
                    int need = heights[r * 2](cardWidth);
                    if (r * 2 + 1 < heights.Count) need = Math.Max(need, heights[r * 2 + 1](cardWidth));
                    need += S(12);
                    if ((int)grid.RowStyles[r].Height != need) grid.RowStyles[r].Height = need;
                    total += need;
                }
                if (grid.Height != total) grid.Height = total;
            };
            grid.SizeChanged += delegate { measure(); };
            measure();
            return grid;
        }

        Control CreateCompanionCard(CompanionWidgetInfo item, string skinExe, bool skinRunning, SkinPluginOptions options, int userTierRank, bool hasBadge, bool trialUnlocked, out Func<int, int> heightFor) {
            var looks = CompanionLook.For(item);
            bool enabled = options.EnabledCompanions.Contains(item.Id);
            bool active = enabled && skinRunning;
            bool locked = LocalApiServer.TierRank(item.UpgradeTiers[item.UpgradeTiers.Length - 1]) > userTierRank;
            bool ownsUpgrade = trialUnlocked || LocalApiServer.TierRank(item.UpgradeTiers[0]) <= userTierRank;

            var card = CreateCard(new Padding(12, 12, 12, 12));
            card.Name = "CompanionCard_" + item.Id;
            card.AutoSize = false;
            card.Dock = DockStyle.Fill;

            int shown;
            if (!companionLooks.TryGetValue(item.Id, out shown) || shown < 0 || shown >= looks.Count) shown = item.Id == "pixel-companion" ? looks.Count - 2 : looks.Count - 1;
            var stage = new CompanionStage(palette, previewDark, uiScale, true) { Name = "CompanionStage_" + item.Id, TabIndex = 0, AccessibleName = item.Name };
            Action<int> showLook = delegate(int index) {
                companionLooks[item.Id] = shown = index;
                stage.SetLook(looks[index], looks[index].Label);
            };
            showLook(shown);
            stage.Click += delegate {
                using (var dlg = new CompanionPreviewDialog(palette, previewDark, item, userTierRank, hasBadge, trialUnlocked, active, skinExe != null,
                    delegate { SetCompanionFromControlCenter(skinExe, item, true, false); },
                    delegate { SetCompanionFromControlCenter(skinExe, item, true, true); },
                    delegate { OpenSupportFromPlugins(hasBadge); },
                    looks[shown].Tier)) {
                    dlg.ShowDialog(this);
                }
            };
            card.Controls.Add(stage);

            var labels = new string[looks.Count];
            for (int i = 0; i < labels.Length; i++) labels[i] = looks[i].Label;
            var chips = (ControlCenterSegments)CreateSegmentedChoices(labels, shown, showLook);
            chips.Name = "CompanionTierChips_" + item.Id;
            chips.TabIndex = 1;
            card.Controls.Add(chips);

            var title = new Label { Text = item.Name, Font = boldFont, ForeColor = palette.Foreground, BackColor = palette.Card, AutoSize = false, AutoEllipsis = true, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft };
            var copy = new Label { Text = CompanionCardCopy(item.Id), Font = subFont, ForeColor = secondary, BackColor = palette.Card, AutoSize = false, AutoEllipsis = true, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft };
            card.Controls.Add(title);
            card.Controls.Add(copy);

            var buttons = new FlowLayoutPanel { WrapContents = true, FlowDirection = FlowDirection.LeftToRight, BackColor = palette.Card, Margin = Padding.Empty, TabIndex = 2 };
            Action<string, Control> addButton = delegate(string name, Control button) {
                button.Name = name + item.Id;
                button.Margin = Sp(0, 0, 8, 6);
                buttons.Controls.Add(button);
            };
            if (locked && userTierRank < 3) {
                bool trying = trialUnlocked && active;
                var tryBtn = CreateActionButton(trying ? Localization.T("plugins.companion.trying", "试摆中") : Localization.T("plugins.companion.try", "5 分钟实景试摆"),
                    delegate { SetCompanionFromControlCenter(skinExe, item, true, true); }, false, true);
                tryBtn.Enabled = skinExe != null && !trying;
                addButton("CompanionTry_", tryBtn);
            }
            if (locked) {
                addButton("CompanionUpgrade_", CreateActionButton(hasBadge ? Localization.T("plugins.companion.upgrade", "补差升档") : Localization.T("plugins.companion.unlock", "解锁常驻"),
                    delegate { OpenSupportFromPlugins(hasBadge); }));
            }
            string toggleText = active ? Localization.T("plugins.companion.disable", "停用")
                : enabled ? Localization.T("plugins.companion.start", "启动")
                : ownsUpgrade ? Localization.T("plugins.companion.enable", "启用") : Localization.T("plugins.look.enable_free", "启用免费版");
            var toggleBtn = CreateActionButton(toggleText, delegate { SetCompanionFromControlCenter(skinExe, item, !active, false); }, false, !active && !locked);
            toggleBtn.Enabled = skinExe != null || enabled;
            addButton("CompanionToggle_", toggleBtn);
            card.Controls.Add(buttons);

            int stageHeight = S(174), gap = S(10), titleHeight = S(24), copyHeight = S(20);
            heightFor = delegate(int width) {
                int inner = Math.Max(1, width - card.Padding.Horizontal);
                return card.Padding.Vertical + stageHeight + gap + chips.Height + gap + titleHeight + copyHeight + gap + buttons.GetPreferredSize(new Size(inner + S(8), 0)).Height;
            };
            card.Layout += delegate {
                int x = card.Padding.Left, y = card.Padding.Top, inner = Math.Max(1, card.ClientSize.Width - card.Padding.Horizontal);
                stage.Bounds = new Rectangle(x, y, inner, stageHeight);
                y += stageHeight + gap;
                chips.FitMaxWidth(inner);
                chips.Location = new Point(x, y);
                y += chips.Height + gap;
                title.Bounds = new Rectangle(x, y, inner, titleHeight);
                y += titleHeight;
                copy.Bounds = new Rectangle(x, y, inner, copyHeight);
                y += copyHeight + gap;
                // The last button's right margin may hang over the padding, so a row is not broken early.
                buttons.Bounds = new Rectangle(x, y, inner + S(8), Math.Max(1, card.ClientSize.Height - y - S(4)));
            };
            return card;
        }

        void StartSkinTrial(string skinExe, SkinPluginEntry item) {
            string notice = null;
            if (!SupporterTrialManager.IsTrialActive && !SupporterTrialManager.CanStartTodayTrial) {
                SupporterTrialManager.TryStartTrial("gold", out notice);
                ShowNotice(notice);
                return;
            }
            bool autoEnabledApi;
            if (!EnsureSkinPluginReady(skinExe, out autoEnabledApi)) return;
            string launchErr;
            if (!SkinPluginLauncher.LaunchOrSwitchSkin(skinExe, item.FileName, out launchErr)) {
                ShowNotice(launchErr ?? Localization.T("plugins.notice.launch_failed", "启动或切换桌面皮肤失败"));
                return;
            }
            if (!SupporterTrialManager.IsTrialActive) {
                SupporterTrialManager.TryStartTrial("gold", out notice);
                owner.NotifyLocalApiDataChanged();
            }
            ShowNotice(notice ?? Localization.Format("plugins.notice.trying_skin", "正在试摆：{0}", item.DisplayName));
            RebuildCurrentPage();
            skinStateTimer.Stop();
            skinStateTimer.Start();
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
            if (norm == "coffee") return Localization.T("plugins.lock.coffee", "咖啡解锁").Replace("\u2615", "").Trim(); // The cup emoji renders unevenly in GDI labels.
            if (norm == "supporter") return Localization.T("plugins.lock.supporter", "✦ 支持者解锁");
            return "";
        }

        Control CreateSkinGalleryGrid(string name, List<SkinPluginEntry> entries, string selectedSkin, bool skinRunning, string skinExe, IList<SkinJsonLivePreviewRenderer.PreviewDeviceData> liveDevices, string userTier, bool hasBadge, bool trialActive) {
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
                // MERGE_HOOK: pass previewDark into SkinJsonLivePreviewRenderer.DrawCachedPreview
                var card = new ControlCenterSkinGalleryCard(item, palette, dark, isSel, skinRunning, uiScale, liveDevices, lockedForTier, previewDark);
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
                    using (var dlg = new SkinLivePreviewDialog(palette, previewDark, item, liveDevices, null, true, null, userRank, hasBadge,
                        skinExe != null ? delegate { StartSkinTrial(skinExe, item); } : (Action)null,
                        delegate { OpenSupportFromPlugins(hasBadge); })) {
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
                        previewDark,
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
                    card.SetTierBadge(lockBadge, bBg, bFg);
                    card.TierBadgeClicked += delegate { openLockedHook(); };
                } else if (item.IsUserCustom && userRank >= 3 && !isSel) {
                    card.SetTierBadge(
                        Localization.T("plugins.badge.founder_creator", "★ 曜金创作者"),
                        Color.FromArgb(230, 56, 40, 12),
                        Color.FromArgb(255, 254, 240, 138));
                    card.TierBadgeClicked += delegate { LaunchOrSwitchSkinFromControlCenter(skinExe, item.FileName, item.DisplayName); };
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
                Localization.T("plugins.subtitle", "桌面皮肤与摆件"),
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
            bool trialUnlocked = userTierRank < 3 && SupporterTrialManager.IsTrialActive;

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
            // One state for badge and subtitle: a launch in progress must not read as "not running".
            string watchdogStatus = owner.SkinWatchdogStatus ?? "";
            bool skinStarting = !skinRunning && skinExe != null && !SkinPluginLauncher.Watchdog.CircuitOpen
                && (watchdogStatus.Contains("正在启动") || watchdogStatus.Contains("正在自动重启"));
            string startingText = Localization.T("plugins.status.starting", "正在启动…");
            var statusBadge = new ControlCenterBadge(
                skinStarting ? startingText : skinRunning ? Localization.T("plugins.badge.running", "运行中") : (skinExe != null ? Localization.T("plugins.badge.stopped", "未运行") : Localization.T("plugins.badge.missing", "未安装")),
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
                var launchBtn = CreateActionButton(skinExe != null ? Localization.T("plugins.btn.launch", "一键启动") : Localization.T("plugins.badge.missing", "未安装"), delegate {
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
                        ShowNotice(Localization.T("plugins.notice.recovered", "已恢复桌面插件"));
                    } else {
                        SkinPluginLauncher.Watchdog.ManualReset();
                        LaunchOrSwitchSkinFromControlCenter(skinExe,selectedSkin,activeDisplayName);
                    }
                    RebuildCurrentPage();
                });
                recoverBtn.Name="SkinPluginRecoverButton";recoverBtn.Margin=Sp(8,0,0,0);statusBtns.Controls.Add(recoverBtn);
            }
            statusBtns.PerformLayout();
            var skinBtnPref = statusBtns.GetPreferredSize(Size.Empty);
            statusBtns.Size = new Size(Math.Max(S(148), skinBtnPref.Width + S(6)), Math.Max(S(30), skinBtnPref.Height));

            string skinStatusSub = skinRunning
                ? "运行中 · 当前皮肤：" + activeDisplayName + "（按住 Ctrl+左Alt 可临时解锁拖动）"
                : skinStarting ? startingText
                : skinExe != null
                    ? Localization.T("plugins.status.stopped_hint", "未运行 · 点击「一键启动」或任意皮肤卡片即可显示")
                    : Localization.T("plugins.notice.missing", "未找到桌面插件程序，请检查安装文件");
            if (!skinRunning && !skinStarting && skinExe != null && watchdogStatus.Length > 0) skinStatusSub += " · " + watchdogStatus;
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
            var skinAutoRow = CreateSettingRow(Localization.T("plugins.autostart.title", "随主程序自动启动"), Localization.T("plugins.autostart.desc", "主程序启动后，自动显示上次选择的桌面皮肤"), skinAutoToggle, true);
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
            var showPhotosRow = CreateSettingRow("优先显示设备真机图", "在桌面皮肤与摆件中显示你设置的设备图片，未设置时使用默认外观", showPhotosToggle, true);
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
            var skinFolderRow = CreateSettingRow(Localization.T("plugins.folder.title", "自定义皮肤目录"), Localization.T("plugins.folder.desc", "把皮肤文件放进这个目录即可使用，升级不会覆盖"), openSkinDirBtn, true);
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
                    ShowNotice(Localization.T("plugins.ai.copy_prompt_ok", "已复制提示词，粘贴给 AI 并描述你想要的风格即可"));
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
                    ThemedDropdownHelper.ShowToggleMenu(this, presetBtn, cm, "ai_preset_menu");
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
                    ShowNotice(Localization.T("plugins.ai.err.too_large", "皮肤内容过大，无法导入"));
                    return;
                }
                string savedFile, skinName, impErr;
                if (!SkinClipboardImporter.TryImportFromClipboardText(clipText, SkinPluginLauncher.UserSkinsDirectory, userTier, out savedFile, out skinName, out impErr)) {
                    ShowNotice(impErr ?? Localization.T("plugins.ai.import_failed", "剪贴板里没有可用的皮肤，请重新复制 AI 的完整回复"));
                    return;
                }
                if (SkinPluginLauncher.IsRunning()) {
                    string switchErr;
                    if (SkinPluginLauncher.LaunchOrSwitchSkin(skinExe, savedFile, out switchErr)) {
                        ShowNotice(Localization.Format("plugins.ai.import_applied", "已导入并启用新皮肤：{0}（{1}）", skinName, savedFile));
                    } else {
                        SkinPluginLauncher.SendReload();
                        ShowNotice(Localization.Format("plugins.ai.import_saved", "已导入新皮肤：{0}（{1}）", skinName, savedFile));
                    }
                } else {
                    ShowNotice(Localization.Format("plugins.ai.import_saved", "已导入新皮肤：{0}（{1}）", skinName, savedFile));
                }
                RebuildCurrentPage();
            }, false, true);
            importClipBtn.Name = "SkinPluginImportClipboardButton";
            importClipBtn.Margin = Sp(0, 0, 8, 0);
            aiBtns.Controls.Add(importClipBtn);

            var importFileBtn = CreateActionButton(Localization.T("plugins.ai.import_file_btn", "导入文件 / ZIP…"), delegate {
                using (var ofd = new OpenFileDialog {
                    Title = Localization.T("plugins.ai.import_file_title", "选择皮肤文件（.json）或素材分享包（.zip）"),
                    Filter = "皮肤或素材包 (*.json;*.zip)|*.json;*.zip",
                    CheckFileExists = true,
                    Multiselect = false
                }) {
                    if (ofd.ShowDialog(this) != DialogResult.OK) return;
                    var prefCopy = DeviceSettings.Current.Clone();
                    var devRefs = new List<AssetPackDeviceRef>();
                    var curDevs = BuildDeviceItems();
                    for (int i = 0; i < curDevs.Count; i++) {
                        var cd = curDevs[i];
                        if (cd != null && !String.IsNullOrEmpty(cd.Key)) devRefs.Add(new AssetPackDeviceRef(cd.Key, cd.Name));
                    }
                    UserAssetPackSummary sum;
                    string impErr;
                    if (!UserAssetPackArchive.ImportAssetPack(ofd.FileName, prefCopy, devRefs, out sum, out impErr)) {
                        ShowNotice(impErr ?? Localization.T("plugins.ai.import_failed", "未在所选文件中找到可用的皮肤内容"));
                        return;
                    }
                    if (sum.CardImageCount > 0) {
                        UpdatePreference(delegate(AudioBindings p) {
                            p.DeviceCustomCardImages = prefCopy.DeviceCustomCardImages;
                            p.DeviceCustomCardImageFits = prefCopy.DeviceCustomCardImageFits;
                        });
                        CustomDeviceCardImageStore.ClearCache();
                    }
                    if (SkinPluginLauncher.IsRunning()) SkinPluginLauncher.SendReload();
                    ShowNotice(Localization.Format("studio.assets.import_ok", "导入成功：真机图 {0} 张、皮肤 {1} 套、主题 {2} 项（原有设置未变动）", sum.CardImageCount, sum.SkinCount, sum.ThemeCount));
                    RebuildCurrentPage();
                }
            });
            importFileBtn.Name = "SkinPluginImportFileButton";
            importFileBtn.Margin = Padding.Empty;
            aiBtns.Controls.Add(importFileBtn);

            var aiSkinRow = CreateSettingRow(
                Localization.Format("plugins.ai.title_with_slot", "AI 一句话造皮肤（{0}）", slotSummary),
                Localization.T("plugins.ai.desc", "复制提示词给 AI，再粘贴生成结果即可导入"),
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
            previewDark = pluginsPreviewThemeMode == 1 ? false : (pluginsPreviewThemeMode == 2 ? true : dark);
            var sections = new List<Control>();
            var livePreviewDevices = BuildSkinPreviewDevices();

            var topPreviewBar = new TableLayoutPanel {
                Name = "PluginsTopPreviewHeader",
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = palette.WindowBackground,
                Margin = Padding.Empty,
                Padding = Sp(2, 2, 2, 8)
            };
            topPreviewBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            topPreviewBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            topPreviewBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var compHeadingLabel = new Label {
                Text = Localization.T("plugins.section.companions", "桌面伴生摆件"),
                Font = subBoldFont,
                ForeColor = secondary,
                BackColor = palette.WindowBackground,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = Padding.Empty
            };
            var previewSwitchWrap = new FlowLayoutPanel {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = palette.WindowBackground,
                Anchor = AnchorStyles.Right,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            var previewThemeLabels = new[] {
                Localization.T("plugins.preview.follow", "跟随当前"),
                Localization.T("plugins.preview.day", "☀ 白昼"),
                Localization.T("plugins.preview.night", "🌙 暗夜")
            };
            var previewThemeSegments = (ControlCenterSegments)CreateSegmentedChoices(previewThemeLabels, pluginsPreviewThemeMode, delegate(int idx) {
                pluginsPreviewThemeMode = idx;
                ApplyPluginsPreviewThemeInPlace(root);
            });
            previewThemeSegments.Name = "PluginsPreviewThemeSegments";
            previewThemeSegments.BackColor = palette.WindowBackground;
            previewThemeSegments.Margin = Padding.Empty;
            previewSwitchWrap.Controls.Add(previewThemeSegments);
            topPreviewBar.Controls.Add(compHeadingLabel, 0, 0);
            topPreviewBar.Controls.Add(previewSwitchWrap, 1, 0);

            sections.Add(topPreviewBar);
            sections.Add(CreateCompanionGallery(skinExe, skinRunning, pluginOpts, userTierRank, activeBadge != null, trialUnlocked));
            sections.Add(CreateSectionHeading(Localization.T("plugins.section.status", "运行状态与启动"), 6));
            sections.Add(statusCard);

            if (cardSkins.Count > 0) {
                sections.Add(CreateSectionHeading(Localization.Format("plugins.section.card_skins", "常驻桌面卡片（{0} 套）", cardSkins.Count), 16));
                sections.Add(CreateSkinGalleryGrid("SkinGalleryCardGrid", cardSkins, selectedSkin, skinRunning, skinExe, livePreviewDevices, userTier, activeBadge != null, trialUnlocked));
            }
            if (compactSkins.Count > 0) {
                sections.Add(CreateSectionHeading(Localization.Format("plugins.section.compact_skins", "经典紧凑皮肤（{0} 套）", compactSkins.Count), 12));
                sections.Add(CreateSkinGalleryGrid("SkinGalleryCompactGrid", compactSkins, selectedSkin, skinRunning, skinExe, livePreviewDevices, userTier, activeBadge != null, trialUnlocked));
            }
            if (customSkins.Count > 0) {
                string customHeading = userTierRank >= 3
                    ? Localization.Format("plugins.section.custom_skins_founder", "我的自定义皮肤（{0} 套 · ★ 曜金创作者）", customSkins.Count)
                    : Localization.Format("plugins.section.custom_skins", "我的自定义皮肤（{0} 套）", customSkins.Count);
                sections.Add(CreateSectionHeading(customHeading, 12));
                sections.Add(CreateSkinGalleryGrid("SkinGalleryCustomGrid", customSkins, selectedSkin, skinRunning, skinExe, livePreviewDevices, userTier, activeBadge != null, trialUnlocked));
            }
            if (discoveredSkins.Count == 0) {
                sections.Add(CreateSectionHeading(Localization.T("plugins.section.gallery", "皮肤画廊"), 16));
                var emptySkinsCard = CreateCard(new Padding(16));
                emptySkinsCard.Dock = DockStyle.Top;
                emptySkinsCard.Controls.Add(new Label {
                    Text = Localization.T("plugins.gallery.none", "未找到可用皮肤，请检查安装文件"),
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
                sections.Add(CreateSkinGalleryGrid("SkinGalleryCollectorGrid", collectorSkins, selectedSkin, skinRunning, skinExe, livePreviewDevices, userTier, activeBadge != null, trialUnlocked));
            }

            if (userTierRank < 3) {
                var teaserCard = CreateCard(new Padding(16, 10, 16, 10));
                teaserCard.Name = "CollectorSkinsTeaserCard";
                teaserCard.Dock = DockStyle.Top;
                var openSupportBtn = CreateActionButton(
                    userTierRank == 0
                        ? Localization.T("plugins.collector.open_support_btn", "了解支持项目 →")
                        : Localization.T("plugins.collector.upgrade_btn", "补差升档直达 →"),
                    delegate { OpenSupportFromPlugins(activeBadge != null); });
                openSupportBtn.Name = "CollectorSkinsTeaserButton";
                string teaserTitle = userTierRank == 0
                    ? Localization.Format("plugins.collector.teaser_title", "典藏透明桌面皮肤（{0} 套可选）", collectorSkins.Count)
                    : Localization.T("plugins.collector.upgrade_title", "支持老用户补差升档解锁更高阶典藏皮肤与无限 AI 槽位");
                string teaserDesc = userTierRank == 0
                    ? Localization.Format("plugins.collector.teaser_desc", "核心皮肤全部永久免费；支持项目后可额外解锁以上 {0} 套典藏卡片皮肤并在桌面常驻启用", collectorSkins.Count)
                    : Localization.T("plugins.collector.upgrade_desc", "老支持者既有 6 套典藏零缩水；补差升档咖啡/曜金可解锁机械翻页牌、新粗野主义、香槟声学殿堂、全息棱镜与无限 AI 皮肤导入");
                var teaserRow = CreateSettingRow(teaserTitle, teaserDesc, openSupportBtn, false);
                teaserCard.Controls.Add(teaserRow);
                var teaserSpacer = CreateSpacer(10);
                // Nothing to promote when the installation carries no collector skin.
                teaserSpacer.Visible = teaserCard.Visible = collectorSkins.Count > 0;
                sections.Add(teaserSpacer);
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
