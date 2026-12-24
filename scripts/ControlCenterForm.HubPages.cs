using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed partial class ControlCenterForm : Form {
        // ==================== PAGE: SCENES (场景联动) ====================
        Control BuildScenesPage() {
            var root = CreatePageRoot(
                Localization.T("scenes.title", "场景联动"),
                Localization.T("scenes.subtitle", "根据全屏应用、指定进程或一键开关，自动联动切换音频输出、鼠标 DPI 与免打扰"));
            var pref = DeviceSettings.Current;
            var sceneCfg = (pref.SceneAutomation ?? new SceneAutomationSettings()).Clone();
            sceneCfg.EnsurePresets();

            var sceneCard = CreateCard(new Padding(16, 8, 16, 8));
            sceneCard.Dock = DockStyle.Top;
            sceneCard.Name = "SceneAutomationCard";
            var sceneRows = new List<Control>();

            var sceneToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "SceneAutomationToggle", Checked = sceneCfg.Enabled };
            sceneToggle.Toggled += delegate {
                bool next = sceneToggle.Checked;
                if (!UpdatePreference(delegate(AudioBindings p) {
                    p.SceneAutomation.EnsurePresets();
                    p.SceneAutomation.Enabled = next;
                    if (!next) p.SceneAutomation.ActiveManualSceneId = null;
                })) {
                    sceneToggle.Checked = !next;
                } else {
                    ShowNotice(next ? "已启用场景自动联动" : "已关闭场景自动联动");
                }
            };
            string curActiveScene = owner.ActiveSceneName;
            string sceneStatusSub = sceneCfg.Enabled
                ? (!String.IsNullOrEmpty(curActiveScene) ? ("当前生效场景：「" + curActiveScene + "」") : "监听中：满足预设进程或全屏条件时自动切换，退出 3 秒后还原")
                : "默认关闭；开启后可根据全屏/指定进程或手动一键联动切换音频输出、鼠标 DPI 与免打扰";
            sceneRows.Add(CreateSettingRow("启用场景联动（游戏 / 会议 / 专注）", sceneStatusSub, sceneToggle, false));

            for (int si = 0; si < sceneCfg.Presets.Count; si++) {
                var rule = sceneCfg.Presets[si];
                if (rule == null) continue;
                string ruleId = rule.Id;
                bool isManualOn = sceneCfg.Enabled && String.Equals(sceneCfg.ActiveManualSceneId, ruleId, StringComparison.OrdinalIgnoreCase);
                var parts = new List<string>();
                if (rule.AutoTrigger && rule.TriggerOnFullscreen) parts.Add("全屏自动");
                if (rule.AutoTrigger && !String.IsNullOrEmpty(rule.ProcessNames)) parts.Add("进程自动");
                if (rule.TargetAudioOutput == "headset") parts.Add("切耳机");
                else if (rule.TargetAudioOutput == "speaker") parts.Add("切扬声器");
                if (rule.TargetDpi.HasValue) parts.Add(rule.TargetDpi.Value + " DPI");
                if (rule.MuteBatteryPopups) parts.Add("弹窗免打扰");
                if (rule.HideDesktopOverlays) parts.Add("隐藏桌面组件");
                string desc = parts.Count > 0 ? String.Join(" · ", parts.ToArray()) : "手动场景（点击右侧「编辑规则」自定义）";

                var btns = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
                var toggleSceneBtn = CreateActionButton(isManualOn ? "退出" : "一键开启", delegate {
                    UpdatePreference(delegate(AudioBindings p) {
                        p.SceneAutomation.EnsurePresets();
                        if (isManualOn) {
                            p.SceneAutomation.ActiveManualSceneId = null;
                        } else {
                            p.SceneAutomation.Enabled = true;
                            p.SceneAutomation.ActiveManualSceneId = ruleId;
                        }
                    });
                    ShowNotice(isManualOn ? ("已退出「" + rule.Name + "」") : ("已手动开启「" + rule.Name + "」"));
                }, false, isManualOn);
                toggleSceneBtn.Name = "SceneToggleBtn_" + ruleId;
                toggleSceneBtn.Margin = Sp(0, 0, 6, 0);
                var editRuleBtn = CreateActionButton("编辑规则", delegate {
                    var snapshotRule = rule.Clone();
                    using (var dlg = new ScenePresetDialog(palette, dark, snapshotRule)) {
                        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.ResultRule != null) {
                            UpdatePreference(delegate(AudioBindings p) {
                                p.SceneAutomation.EnsurePresets();
                                for (int ri = 0; ri < p.SceneAutomation.Presets.Count; ri++) {
                                    if (String.Equals(p.SceneAutomation.Presets[ri].Id, ruleId, StringComparison.OrdinalIgnoreCase)) {
                                        p.SceneAutomation.Presets[ri] = dlg.ResultRule.Clone();
                                        break;
                                    }
                                }
                            });
                            ShowNotice("已保存场景规则：「" + dlg.ResultRule.Name + "」");
                        }
                    }
                });
                editRuleBtn.Name = "SceneEditBtn_" + ruleId;
                editRuleBtn.Margin = Padding.Empty;
                btns.Controls.Add(toggleSceneBtn);
                btns.Controls.Add(editRuleBtn);
                sceneRows.Add(CreateSettingRow("  " + rule.Name, desc, btns, true));
            }
            for (int i = sceneRows.Count - 1; i >= 0; i--) sceneCard.Controls.Add(sceneRows[i]);

            // Integrated headset auto-switch audio card (reuses AutoSwitchHeadsetAudio)
            var headsetAutoCard = CreateCard(new Padding(16, 8, 16, 8));
            headsetAutoCard.Dock = DockStyle.Top;
            headsetAutoCard.Name = "ScenesHeadsetAutoCard";
            string[] autoSwKeys = { "off", "connect", "connect_and_restore" };
            string[] autoSwLabels = { "关闭", "连入切耳机", "连入切换 · 断开切回" };
            int autoSwIdx = Math.Max(0, Array.IndexOf(autoSwKeys, AudioBindings.NormalizeAutoSwitchHeadsetAudio(pref.AutoSwitchHeadsetAudio)));
            var autoSwSeg = CreateSegmentedChoices(autoSwLabels, autoSwIdx, delegate(int idx) {
                string nextMode = autoSwKeys[idx];
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.AutoSwitchHeadsetAudio = nextMode; }, delegate {
                    owner.ResetHeadsetAutoSwitchBaseline();
                    ShowNotice("已更新无线耳机自动切换音源策略");
                });
            });
            autoSwSeg.Name = "ScenesAutoSwitchHeadsetSegments";
            headsetAutoCard.Controls.Add(CreateSettingRow(
                "连接耳机自动切换音频输出",
                "检测到无线或蓝牙耳机上线时自动切至耳机输出，可选断开后自动切回扬声器（与「设置 → 音频」实时同步）",
                autoSwSeg, false));

            // Related audio & quiet-mode shortcuts
            var linkCard = CreateCard(new Padding(16, 8, 16, 8));
            linkCard.Dock = DockStyle.Top;
            linkCard.Name = "ScenesShortcutsCard";
            var openAudioBtn = CreateActionButton("前往配置", delegate {
                SelectPage(ControlCenterPage.Settings);
            });
            openAudioBtn.Name = "ScenesOpenAudioSettingsButton";
            var linkRow1 = CreateSettingRow(
                "音源设备与全局快捷键",
                "为扬声器、耳机与麦克风绑定首选输出端与快捷键，场景联动将复用这些设备",
                openAudioBtn, false);
            var openAlertsBtn = CreateActionButton("前往设置", delegate {
                SelectPage(ControlCenterPage.Reminders);
            });
            openAlertsBtn.Name = "ScenesOpenAlertsButton";
            var linkRow2 = CreateSettingRow(
                "全屏游戏免打扰与手机推送",
                "配置低电桌面弹窗静默、以及游戏时仍可转发至手机的 HTTPS Webhook 提醒",
                openAlertsBtn, true);
            linkCard.Controls.Add(linkRow2);
            linkCard.Controls.Add(linkRow1);

            var h1 = CreateSectionHeading("自动化预设与手动切换", 2);
            var hHeadset = CreateSectionHeading("耳机上线自动切音源", 16);
            var h2 = CreateSectionHeading("关联音源与提醒入口", 16);

            root.Controls.Add(linkCard);
            root.Controls.Add(h2);
            root.Controls.Add(headsetAutoCard);
            root.Controls.Add(hHeadset);
            root.Controls.Add(sceneCard);
            root.Controls.Add(h1);
            root.Controls.SetChildIndex(linkCard, 0);
            root.Controls.SetChildIndex(h2, 1);
            root.Controls.SetChildIndex(headsetAutoCard, 2);
            root.Controls.SetChildIndex(hHeadset, 3);
            root.Controls.SetChildIndex(sceneCard, 4);
            root.Controls.SetChildIndex(h1, 5);
            return root;
        }

        // ==================== PAGE: STUDIO & REPORTS (桌搭与报告) ====================
        Control BuildStudioPage() {
            var root = CreatePageRoot(
                Localization.T("studio.title", "桌搭与报告"),
                Localization.T("studio.subtitle", "一键生成高清桌搭电量海报、查看电池健康周期报告，或导出备份包跨设备迁移"));

            var allItems = BuildDeviceItems();
            var displaySupported = new List<ControlCenterDeviceItem>();
            var healthInputs = new List<DeviceHealthInput>();
            int photoCount = 0;
            for (int i = 0; i < allItems.Count; i++) {
                var it = allItems[i];
                if (it == null) continue;
                if (it.IsShowcase || it.Capability == DeviceBatteryCapability.Supported) {
                    if (!it.Hidden) {
                        displaySupported.Add(it);
                        if (CustomDeviceCardImageStore.HasCustomCardImage(it.Key)) photoCount++;
                    }
                }
                if (!it.IsShowcase && !it.IsAudioOnly && it.Capability == DeviceBatteryCapability.Supported) {
                    healthInputs.Add(new DeviceHealthInput {
                        DeviceId = it.Key,
                        Name = it.Name,
                        Kind = it.Kind,
                        CurrentPercent = it.Battery != null ? it.Battery.Percent : (int?)null,
                        Charging = it.Battery != null && it.Battery.Fresh && it.Battery.Charging,
                        Online = it.Battery != null && it.Battery.Fresh
                    });
                }
            }

            // 1. Desk setup share poster card (with live 168x96 mini poster thumbnail & batch material pack matcher)
            var posterCard = CreateCard(new Padding(16, 12, 16, 10));
            posterCard.Dock = DockStyle.Top;
            posterCard.Name = "StudioPosterCard";
            var posterTopRow = new TableLayoutPanel {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = palette.Card,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            posterTopRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            posterTopRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            posterTopRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var thumbItems = new List<DeskSetupPosterItem>();
            var thumbPref = DeviceSettings.Current;
            for (int ti = 0; ti < displaySupported.Count && thumbItems.Count < 8; ti++) {
                var di = displaySupported[ti];
                bool online = di.Battery != null && di.Battery.Fresh;
                var scThumb = di.IsShowcase ? DeviceSettings.FindShowcaseDevice(thumbPref, di.Key) : null;
                thumbItems.Add(new DeskSetupPosterItem {
                    Key = di.Key,
                    Name = di.Name,
                    Kind = di.Kind,
                    Percent = di.Battery != null ? di.Battery.Percent : (int?)null,
                    Charging = online && di.Battery.Charging,
                    Online = online,
                    IsShowcase = di.IsShowcase,
                    StatusLine = di.StateText,
                    BadgeTag = scThumb != null ? scThumb.BadgeTag : null,
                    SpecsText = scThumb != null ? scThumb.SpecsText : null,
                    CompanionText = scThumb != null ? scThumb.FormatCompanionDays(DateTime.Now) : null,
                    AmbientStyle = scThumb != null ? scThumb.AmbientStyle : null,
                    CustomImagePath = CustomDeviceCardImageStore.ResolveCardImagePath(thumbPref, di.Key),
                    CustomImageFit = CustomDeviceCardImageStore.ResolveCardImageFit(thumbPref, di.Key)
                });
            }
            var thumbOpts = new DeskSetupPosterOptions {
                AspectMode = "landscape",
                ThemeId = dark ? "obsidian" : "mist",
                ShowBatteryDetails = true,
                ShowWatermark = true,
                SupporterBadge = SupporterBadgeVerifier.ResolveActive(thumbPref)
            };
            Bitmap posterThumbBmp = null;
            try {
                posterThumbBmp = DeskSetupPosterRenderer.Render(thumbItems, thumbOpts, S(336), S(192));
            } catch (Exception ex) {
                SafeDiagnostic.Transition("studio_poster_thumb", ex.GetType().Name);
            }
            var thumbBox = new PictureBox {
                Name = "StudioPosterThumbnail",
                Size = Sz(168, 96),
                SizeMode = PictureBoxSizeMode.Zoom,
                Image = posterThumbBmp,
                BackColor = dark ? Color.FromArgb(20, 24, 34) : Color.FromArgb(236, 240, 247),
                Cursor = NativeCursors.Hand,
                Margin = Sp(0, 2, 14, 4)
            };
            thumbBox.Disposed += delegate {
                if (posterThumbBmp != null) { posterThumbBmp.Dispose(); posterThumbBmp = null; }
            };
            thumbBox.Click += delegate { OpenDeskSetupPosterDialog(displaySupported); };
            posterTopRow.Controls.Add(thumbBox, 0, 0);

            var genPosterBtn = CreateActionButton("生成桌搭海报", delegate {
                OpenDeskSetupPosterDialog(displaySupported);
            }, false, true, "sparkles");
            genPosterBtn.Name = "StudioOpenPosterButton";
            string posterSub = displaySupported.Count > 0
                ? String.Format("当前可展示 {0} 台装备/展示卡（其中 {1} 台已配自定义真机图）· 支持 Bento 展墙 / 铭牌陈列 / 经典网格三大版式与最多 12 台装备", displaySupported.Count, photoCount)
                : "连接外设或添加展示卡后，即可一键生成高清桌搭分享海报";
            var posterInfo = CreateSettingRow("桌搭电量分享海报", posterSub, genPosterBtn, false);
            posterInfo.Dock = DockStyle.Fill;
            posterTopRow.Controls.Add(posterInfo, 1, 0);

            var matchImagesBtn = CreateActionButton("从素材包匹配", delegate {
                OpenCardImageBatchMatchFlow();
            });
            matchImagesBtn.Name = "StudioMatchImagesButton";
            var matchRow = CreateSettingRow(
                "从本地素材包一键匹配真机图",
                "扫描你自行从网盘下载的透明素材包（.zip 或已解压文件夹），按设备型号批量匹配并导入（不内置素材，不占安装包体积）",
                matchImagesBtn, true);

            posterCard.Controls.Add(matchRow);
            posterCard.Controls.Add(posterTopRow);

            // 2. Battery health & drain insight card
            var report7d = BatteryHealthAnalyzer.Analyze(healthInputs, owner.BatteryHistory, owner.DailySummary, DateTime.UtcNow, 7);
            var healthCard = CreateCard(new Padding(16, 8, 16, 8));
            healthCard.Dock = DockStyle.Top;
            healthCard.Name = "StudioHealthCard";
            var openHealthBtn = CreateActionButton("打开健康报告", delegate {
                OpenBatteryHealthReportDialog();
            });
            openHealthBtn.Name = "StudioOpenHealthReportButton";
            string champ = String.IsNullOrEmpty(report7d.LongestLastingDevice) ? "积累中" : report7d.LongestLastingDevice;
            string healthSub = report7d.Devices.Count > 0
                ? String.Format("近 7 天：统计 {0} 台无线外设 · 充电 {1} 次 · 续航冠军：{2} · 异常 {3} 项",
                    report7d.Devices.Count, report7d.TotalChargeCount, champ, report7d.AnomalyCount)
                : "连接无线外设并持续使用后，自动生成日均耗电、充电频次与异常掉电分析";
            healthCard.Controls.Add(CreateSettingRow("外设续航与电池健康报告", healthSub, openHealthBtn, false));

            // 3. Portable backup & migration card (moved here from Settings)
            var backupCard = CreateCard(new Padding(16, 8, 16, 8));
            backupCard.Dock = DockStyle.Top;
            backupCard.Name = "BackupMigrationCard";
            var exportBackupBtn = CreateActionButton("导出备份包", delegate {
                ExportConfigBackupFromHost();
            });
            exportBackupBtn.Name = "ExportConfigBackupButton";
            var bRow1 = CreateSettingRow(
                "导出配置与设备墙备份 (.mfbackup)",
                "打包偏好设置、设备别名/排序、展示卡、自定义真机图与自制皮肤（自动相对化路径；不含感谢码、Webhook 地址与本机凭据，换机后需重新激活）",
                exportBackupBtn, false);

            var importBackupBtn = CreateActionButton("导入并恢复", delegate {
                using (var dlg = new OpenFileDialog {
                    Title = "选择要恢复的 MyFinder 备份包",
                    Filter = "MyFinder 备份包 (*.mfbackup;*.zip)|*.mfbackup;*.zip",
                    CheckFileExists = true,
                    Multiselect = false
                }) {
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    if (MessageBox.Show(this, "恢复备份将覆盖当前的偏好设置与设备墙配置（恢复前会自动留存一份旧配置备份）。确定继续吗？", "确认恢复备份", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                    AudioBindings restored;
                    ConfigBackupSummary sum;
                    string err;
                    if (ConfigBackupArchive.ImportBackup(dlg.FileName, out restored, out sum, out err)) {
                        owner.ConfigurationChanged(true);
                        RefreshTheme();
                        SyncSupporterRail();
                        RebuildCurrentPage();
                        ShowNotice(String.Format("恢复成功：已还原 {0} 张设备图、{1} 张展示卡、{2} 套皮肤", sum.CardImageCount, sum.ShowcaseCount, sum.SkinCount));
                    } else {
                        ShowNotice(err ?? "恢复备份失败");
                    }
                }
            });
            importBackupBtn.Name = "ImportConfigBackupButton";
            var bRow2 = CreateSettingRow(
                "从备份包一键恢复",
                "安全校验路径与体积上限，自动保留当前电脑已激活凭据与 Webhook 设置，换机或重装系统 1 分钟完整还原",
                importBackupBtn, true);
            backupCard.Controls.Add(bRow2);
            backupCard.Controls.Add(bRow1);

            var hPoster = CreateSectionHeading("桌搭分享", 2);
            var hHealth = CreateSectionHeading("续航与健康分析", 16);
            var hBackup = CreateSectionHeading("备份与迁移", 16);

            root.Controls.Add(backupCard);
            root.Controls.Add(hBackup);
            root.Controls.Add(healthCard);
            root.Controls.Add(hHealth);
            root.Controls.Add(posterCard);
            root.Controls.Add(hPoster);
            root.Controls.SetChildIndex(backupCard, 0);
            root.Controls.SetChildIndex(hBackup, 1);
            root.Controls.SetChildIndex(healthCard, 2);
            root.Controls.SetChildIndex(hHealth, 3);
            root.Controls.SetChildIndex(posterCard, 4);
            root.Controls.SetChildIndex(hPoster, 5);
            return root;
        }

        void ExportConfigBackupFromHost() {
            if (closing || IsDisposed) return;
            using (var dlg = new SaveFileDialog {
                Title = "导出 MyFinder 配置与设备墙备份",
                Filter = "MyFinder 备份包 (*.mfbackup)|*.mfbackup|ZIP 压缩包 (*.zip)|*.zip",
                FileName = "MyFinder-Backup-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".mfbackup"
            }) {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                ConfigBackupSummary sum;
                string err;
                if (ConfigBackupArchive.ExportBackup(dlg.FileName, out sum, out err)) {
                    ShowNotice(String.Format("已导出备份：含 {0} 张设备图、{1} 张展示卡、{2} 套自制皮肤", sum.CardImageCount, sum.ShowcaseCount, sum.SkinCount));
                } else {
                    ShowNotice(err ?? "导出备份失败");
                }
            }
        }

        void OpenCardImageBatchMatchFlow() {
            if (closing || IsDisposed) return;
            var allDevices = BuildDeviceItems();
            var matchTargets = new List<ControlCenterDeviceItem>();
            for (int i = 0; i < allDevices.Count; i++) {
                var it = allDevices[i];
                if (it != null && (it.IsShowcase || it.Capability == DeviceBatteryCapability.Supported)) {
                    matchTargets.Add(it);
                }
            }
            if (matchTargets.Count == 0) {
                ShowNotice("当前没有可匹配图片的设备或展示卡");
                return;
            }
            string sourcePath = null;
            bool fromZip = false;
            var menu = new ContextMenuStrip();
            var zipItem = new ToolStripMenuItem("选择素材包压缩文件 (.zip)…");
            zipItem.Click += delegate {
                using (var dlg = new OpenFileDialog {
                    Title = "选择从网盘下载的透明外设素材包 (.zip)",
                    Filter = "ZIP 素材包 (*.zip)|*.zip",
                    CheckFileExists = true,
                    Multiselect = false
                }) {
                    if (dlg.ShowDialog(this) == DialogResult.OK) {
                        sourcePath = dlg.FileName;
                        fromZip = true;
                        RunCardImageBatchMatch(sourcePath, fromZip, matchTargets);
                    }
                }
            };
            var dirItem = new ToolStripMenuItem("选择已解压的素材文件夹…");
            dirItem.Click += delegate {
                using (var dlg = new FolderBrowserDialog {
                    Description = "选择已解压的外设透明 PNG 素材文件夹",
                    ShowNewFolderButton = false
                }) {
                    if (dlg.ShowDialog(this) == DialogResult.OK && !String.IsNullOrWhiteSpace(dlg.SelectedPath)) {
                        sourcePath = dlg.SelectedPath;
                        fromZip = false;
                        RunCardImageBatchMatch(sourcePath, fromZip, matchTargets);
                    }
                }
            };
            menu.Items.Add(zipItem);
            menu.Items.Add(dirItem);
            menu.Items.Add(new ToolStripSeparator());
            var officialPackItem = new ToolStripMenuItem(Localization.Format("menu.custom_card_image.official_pack", "获取官方 {0} 外设素材包", CustomDeviceCardImageStore.OfficialCardImagePackCount)) {
                Name = "BatchMatchOfficialCardImagePackItem"
            };
            UpdateCloudMirrorMenu.Populate(
                officialPackItem.DropDownItems,
                OpenDiagnosticLinkSafely,
                CustomDeviceCardImageStore.OfficialCardImagePackMirrors,
                delegate(string code) {
                    CopySettingsTextSafely(
                        code,
                        Localization.Format("card_img.pack.extract_copied", "已复制素材库提取码（{0}），正在打开网盘…", code));
                });
            menu.Items.Add(officialPackItem);
            ThemedContextMenu.Apply(menu);
            menu.Closed += delegate {
                if (!IsDisposed && IsHandleCreated) {
                    try { BeginInvoke((MethodInvoker)delegate { menu.Dispose(); }); return; }
                    catch (Exception ex) { SafeDiagnostic.Transition("card_match_menu", "close:" + ex.GetType().Name); }
                }
                try { menu.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("card_match_menu", "dispose:" + ex.GetType().Name); }
            };
            try { menu.Show(Cursor.Position); }
            catch (Exception ex) {
                SafeDiagnostic.Transition("card_match_menu", "show:" + ex.GetType().Name);
                try { menu.Dispose(); } catch (Exception dEx) { SafeDiagnostic.Transition("card_match_menu", "show_dispose:" + dEx.GetType().Name); }
            }
        }

        void RunCardImageBatchMatch(string sourcePath, bool fromZip, IList<ControlCenterDeviceItem> targets) {
            if (closing || IsDisposed || String.IsNullOrWhiteSpace(sourcePath)) return;
            var candidates = fromZip
                ? CardImagePackMatcher.MatchZip(sourcePath, targets)
                : CardImagePackMatcher.MatchFolder(sourcePath, targets);
            using (var dlg = new CardImageBatchMatchDialog(palette, dark, Path.GetFileName(sourcePath), candidates)) {
                if (dlg.ShowDialog(this) != DialogResult.OK || dlg.SelectedCandidates.Count == 0) return;
                if (closing || IsDisposed) return;
                int applied = 0;
                string err = null;
                bool ok = UpdatePreference(delegate(AudioBindings p) {
                    int n;
                    string e;
                    if (CardImagePackMatcher.ApplySelectedMatches(sourcePath, fromZip, dlg.SelectedCandidates, p, out n, out e)) {
                        applied = n;
                    } else {
                        err = e;
                    }
                });
                if (ok && err == null) {
                    ShowNotice(applied > 0 ? String.Format("已批量导入 {0} 台设备的透明真机图", applied) : "未导入任何图片（文件可能无效或跳过）");
                } else {
                    ShowNotice(err ?? "批量导入设备图片失败");
                }
            }
        }
    }
}
