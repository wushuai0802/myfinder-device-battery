using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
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
                ? (!String.IsNullOrEmpty(curActiveScene) ? Localization.Format("scenes.status.active", "当前生效场景：「{0}」", curActiveScene) : Localization.T("scenes.status.listening", "监听中：满足预设进程或全屏条件时自动切换，退出 3 秒后还原"))
                : Localization.T("scenes.status.off", "默认关闭；开启后可根据全屏/指定进程或手动一键联动切换音频输出、鼠标 DPI 与免打扰");
            sceneRows.Add(CreateSettingRow(Localization.T("scenes.master.title", "启用场景联动（游戏 / 会议 / 专注）"), sceneStatusSub, sceneToggle, false));

            for (int si = 0; si < sceneCfg.Presets.Count; si++) {
                var rule = sceneCfg.Presets[si];
                if (rule == null) continue;
                string ruleId = rule.Id;
                bool isManualOn = sceneCfg.Enabled && String.Equals(sceneCfg.ActiveManualSceneId, ruleId, StringComparison.OrdinalIgnoreCase);
                bool ruleHasDpi = rule.TargetDpi.HasValue;
                bool dpiDisabledWarning = ruleHasDpi && !pref.DpiControlEnabled;
                var parts = new List<string>();
                if (rule.AutoTrigger && rule.TriggerOnFullscreen) parts.Add(Localization.T("scenes.tag.fullscreen", "全屏自动"));
                if (rule.AutoTrigger && !String.IsNullOrEmpty(rule.ProcessNames)) parts.Add(Localization.T("scenes.tag.process", "进程自动"));
                if (rule.TargetAudioOutput == "headset") parts.Add(Localization.T("scenes.tag.headset", "切耳机"));
                else if (rule.TargetAudioOutput == "speaker") parts.Add(Localization.T("scenes.tag.speaker", "切扬声器"));
                if (rule.TargetDpi.HasValue) parts.Add(rule.TargetDpi.Value + " DPI");
                if (rule.MuteBatteryPopups) parts.Add(Localization.T("scenes.tag.mute_popups", "弹窗免打扰"));
                if (rule.HideDesktopOverlays) parts.Add(Localization.T("scenes.tag.hide_overlays", "隐藏桌面组件"));
                string desc = parts.Count > 0 ? String.Join(" · ", parts.ToArray()) : Localization.T("scenes.tag.manual_empty", "手动场景（点击右侧「编辑规则」自定义）");
                if (dpiDisabledWarning) desc += Localization.T("scenes.tag.dpi_needs_control", "（DPI 需先开启硬件控制）");

                var btns = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
                var toggleSceneBtn = CreateActionButton(isManualOn ? Localization.T("scenes.btn.exit", "退出") : Localization.T("scenes.btn.enable", "一键开启"), delegate {
                    UpdatePreference(delegate(AudioBindings p) {
                        p.SceneAutomation.EnsurePresets();
                        if (isManualOn) {
                            p.SceneAutomation.ActiveManualSceneId = null;
                        } else {
                            p.SceneAutomation.Enabled = true;
                            p.SceneAutomation.ActiveManualSceneId = ruleId;
                        }
                    });
                    if (isManualOn) {
                        ShowNotice(Localization.Format("scenes.notice.exited", "已退出「{0}」", rule.Name));
                    } else if (ruleHasDpi && !DeviceSettings.Current.DpiControlEnabled) {
                        ShowNotice(Localization.Format("scenes.notice.enabled_no_dpi", "已开启「{0}」（鼠标 DPI 未切换：请先在设置页开启「悬浮卡显示并允许调节鼠标 DPI」）", rule.Name));
                    } else {
                        ShowNotice(Localization.Format("scenes.notice.enabled", "已手动开启「{0}」", rule.Name));
                    }
                }, false, isManualOn);
                toggleSceneBtn.Name = "SceneToggleBtn_" + ruleId;
                toggleSceneBtn.Margin = Sp(0, 0, 6, 0);
                var editRuleBtn = CreateActionButton(Localization.T("scenes.btn.edit", "编辑规则"), delegate {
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
                            ShowNotice(Localization.Format("scenes.notice.saved", "已保存场景规则：「{0}」", dlg.ResultRule.Name));
                        }
                    }
                });
                editRuleBtn.Name = "SceneEditBtn_" + ruleId;
                editRuleBtn.Margin = Padding.Empty;
                btns.Controls.Add(toggleSceneBtn);
                btns.Controls.Add(editRuleBtn);
                sceneRows.Add(CreateSettingRow(rule.Name, desc, btns, true));
            }
            for (int i = sceneRows.Count - 1; i >= 0; i--) sceneCard.Controls.Add(sceneRows[i]);

            // Integrated headset auto-switch audio card (reuses AutoSwitchHeadsetAudio)
            var headsetAutoCard = CreateCard(new Padding(16, 8, 16, 8));
            headsetAutoCard.Dock = DockStyle.Top;
            headsetAutoCard.Name = "ScenesHeadsetAutoCard";
            string[] autoSwKeys = { "off", "connect", "connect_and_restore" };
            string[] autoSwLabels = {
                Localization.T("scenes.headset.off", "关闭"),
                Localization.T("scenes.headset.connect", "连入切耳机"),
                Localization.T("scenes.headset.connect_restore", "连入切换 · 断开切回")
            };
            int autoSwIdx = Math.Max(0, Array.IndexOf(autoSwKeys, AudioBindings.NormalizeAutoSwitchHeadsetAudio(pref.AutoSwitchHeadsetAudio)));
            var autoSwSeg = CreateSegmentedChoices(autoSwLabels, autoSwIdx, delegate(int idx) {
                string nextMode = autoSwKeys[idx];
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.AutoSwitchHeadsetAudio = nextMode; }, delegate {
                    owner.ResetHeadsetAutoSwitchBaseline();
                    ShowNotice(Localization.T("scenes.headset.updated", "已更新无线耳机自动切换音源策略"));
                });
            });
            autoSwSeg.Name = "ScenesAutoSwitchHeadsetSegments";
            bool scenesAutoSwNeedBind = AudioBindings.NormalizeAutoSwitchHeadsetAudio(pref.AutoSwitchHeadsetAudio) != "off"
                && owner.Audio != null && (!owner.Audio.HeadsetAvailable || String.IsNullOrEmpty(owner.Audio.HeadsetId));
            headsetAutoCard.Controls.Add(CreateSettingRow(
                Localization.T("scenes.headset.title", "连接耳机自动切换音频输出"),
                Localization.T("scenes.headset.desc", "检测到无线或蓝牙耳机上线时自动切至耳机输出，可选断开后自动切回扬声器（与「设置 → 音频」实时同步）")
                    + (scenesAutoSwNeedBind ? Localization.T("audio.autoswitch.need_bind", "（当前未识别到唯一耳机输出，请在上方「耳机输出」手动绑定您的耳机，否则上线后无法自动切换）") : ""),
                autoSwSeg, false));

            // Related audio & quiet-mode shortcuts
            var linkCard = CreateCard(new Padding(16, 8, 16, 8));
            linkCard.Dock = DockStyle.Top;
            linkCard.Name = "ScenesShortcutsCard";
            var openAudioBtn = CreateActionButton(Localization.T("scenes.shortcuts.audio_btn", "前往配置"), delegate {
                SelectPage(ControlCenterPage.Settings);
            });
            openAudioBtn.Name = "ScenesOpenAudioSettingsButton";
            var linkRow1 = CreateSettingRow(
                Localization.T("scenes.shortcuts.audio_title", "音源设备与全局快捷键"),
                Localization.T("scenes.shortcuts.audio_desc", "为扬声器、耳机与麦克风绑定首选输出端与快捷键，场景联动将复用这些设备"),
                openAudioBtn, false);
            var openAlertsBtn = CreateActionButton(Localization.T("scenes.shortcuts.alerts_btn", "前往设置"), delegate {
                SelectPage(ControlCenterPage.Reminders);
            });
            openAlertsBtn.Name = "ScenesOpenAlertsButton";
            var linkRow2 = CreateSettingRow(
                Localization.T("scenes.shortcuts.alerts_title", "全屏游戏免打扰与手机推送"),
                Localization.T("scenes.shortcuts.alerts_desc", "配置低电桌面弹窗静默、以及游戏时仍可转发至手机的 HTTPS Webhook 提醒"),
                openAlertsBtn, true);
            linkCard.Controls.Add(linkRow2);
            linkCard.Controls.Add(linkRow1);

            var ecoCard = BuildLowBatteryEcoCard();
            var hEco = CreateSectionHeading(Localization.T("controls.eco.section", "低电量省电"), 16);
            var h1 = CreateSectionHeading(Localization.T("scenes.section.presets", "自动化预设与手动切换"), 2);
            var hHeadset = CreateSectionHeading(Localization.T("scenes.section.headset", "耳机上线自动切音源"), 16);
            var h2 = CreateSectionHeading(Localization.T("scenes.section.shortcuts", "关联音源与提醒入口"), 16);

            root.Controls.Add(linkCard);
            root.Controls.Add(h2);
            root.Controls.Add(headsetAutoCard);
            root.Controls.Add(hHeadset);
            root.Controls.Add(ecoCard);
            root.Controls.Add(hEco);
            root.Controls.Add(sceneCard);
            root.Controls.Add(h1);
            root.Controls.SetChildIndex(linkCard, 0);
            root.Controls.SetChildIndex(h2, 1);
            root.Controls.SetChildIndex(headsetAutoCard, 2);
            root.Controls.SetChildIndex(hHeadset, 3);
            root.Controls.SetChildIndex(ecoCard, 4);
            root.Controls.SetChildIndex(hEco, 5);
            root.Controls.SetChildIndex(sceneCard, 6);
            root.Controls.SetChildIndex(h1, 7);
            return root;
        }

        Control BuildLowBatteryEcoCard() {
            var eco = DeviceSettings.Current.LowBatteryEco ?? new LowBatteryEcoSettings();
            var card = CreateCard(new Padding(16, 8, 16, 8));
            card.Dock = DockStyle.Top;
            card.Name = "ScenesLowBatteryEcoCard";
            var rows = new List<Control> {
                CreateEcoToggleRow("LowBatteryEcoToggle", Localization.T("controls.eco.master", "低电量省电续航联动"),
                    Localization.T("controls.eco.master_hint", "默认关闭；开启后，支持的设备电量偏低时自动降低耗电，仅影响能确认当前设置的设备"),
                    eco.Enabled, delegate(LowBatteryEcoSettings e, bool on) { e.Enabled = on; }),
                CreateEcoToggleRow("LowBatteryEcoPollingToggle", Localization.T("controls.eco.polling", "降低高回报率至 1000 Hz"),
                    Localization.T("controls.eco.polling_hint", "只调整当前高于 1000 Hz 的鼠标或键盘"),
                    eco.DropHighPollingTo1000Hz, delegate(LowBatteryEcoSettings e, bool on) { e.DropHighPollingTo1000Hz = on; }),
                CreateEcoToggleRow("LowBatteryEcoBacklightToggle", Localization.T("controls.eco.backlight", "关闭键盘背光"),
                    Localization.T("controls.eco.backlight_hint", "记住原来的亮度，恢复时一并还原"),
                    eco.TurnOffKeyboardBacklight, delegate(LowBatteryEcoSettings e, bool on) { e.TurnOffKeyboardBacklight = on; }),
                CreateEcoToggleRow("LowBatteryEcoRestoreToggle", Localization.Format("controls.eco.auto_restore", "充电或 ≥ {0}% 自动恢复", eco.RestoreThresholdPercent),
                    Localization.T("controls.eco.auto_restore_hint", "关闭后需要手动点「恢复」才会还原"),
                    eco.AutoRestoreOnCharge, delegate(LowBatteryEcoSettings e, bool on) { e.AutoRestoreOnCharge = on; })
            };
            int active = eco.SavedDeviceIds().Count;
            Control right = null;
            if (active > 0) {
                var restoreBtn = CreateActionButton(Localization.T("controls.eco.restore_all", "恢复全部"), delegate {
                    int waiting = owner.RestoreAllFromEco();
                    ShowNotice(waiting > 0
                        ? Localization.Format("controls.eco.restore_waiting", "{0} 台设备未响应，下次连接后会自动恢复", waiting)
                        : Localization.T("controls.eco.restoring", "正在恢复原来的设置"));
                });
                restoreBtn.Name = "LowBatteryEcoRestoreAllButton";
                right = restoreBtn;
            }
            var status = CreateSettingRow(Localization.T("controls.eco.status", "当前状态"), active > 0
                ? (!DeviceSettings.Current.DpiControlEnabled
                    ? Localization.Format("controls.eco.status_paused_no_dpi", "{0} 台设备有省电记录待恢复（开启「悬浮卡显示并允许调节鼠标 DPI」后自动还原）", active)
                    : Localization.Format("controls.eco.status_active", "{0} 台设备正在省电运行", active))
                : Localization.T("controls.eco.status_none", "没有设备处于省电状态"), right, true);
            status.Name = "LowBatteryEcoStatusRow";
            rows.Add(status);
            for (int i = rows.Count - 1; i >= 0; i--) card.Controls.Add(rows[i]);
            return card;
        }

        Control CreateEcoToggleRow(string name, string title, string hint, bool value, Action<LowBatteryEcoSettings, bool> apply) {
            var toggle = new ControlCenterToggle(palette, dark, uiScale) { Name = name, Checked = value };
            toggle.Toggled += delegate {
                bool next = toggle.Checked;
                if (UpdatePreference(delegate(AudioBindings p) {
                    if (p.LowBatteryEco == null) p.LowBatteryEco = new LowBatteryEcoSettings();
                    apply(p.LowBatteryEco, next);
                })) {
                    if (next) owner.EvaluateLowBatteryEco(owner.WirelessDevices);
                } else if (!toggle.IsDisposed) toggle.Checked = !next;
            };
            return CreateSettingRow(title, hint, toggle, name != "LowBatteryEcoToggle");
        }

        // ==================== PAGE: STUDIO & REPORTS (桌搭与报告) ====================
        Control BuildStudioPage() {
            var root = CreatePageRoot(
                Localization.T("studio.title", "桌搭与报告"),
                Localization.T("studio.subtitle", "一键生成高清桌搭电量海报、查看续航与耗电统计，或导出备份包跨设备迁移"));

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
                ? String.Format("当前可展示 {0} 台装备/展示卡（其中 {1} 台已配自定义真机图）· 4 种版式，最多 12 件装备", displaySupported.Count, photoCount)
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
                Localization.T("studio.match_images.desc", "扫描你自行从网盘下载的透明素材包（.zip 或已解压文件夹），按设备型号批量匹配并导入（真机图素材需自行下载；装备展匣自带极简默认图）"),
                matchImagesBtn, true);

            posterCard.Controls.Add(matchRow);
            posterCard.Controls.Add(posterTopRow);

            // 2. Battery health & drain insight card
            var report7d = BatteryHealthAnalyzer.Analyze(healthInputs, owner.BatteryHistory, owner.DailySummary, DateTime.UtcNow, 7);
            var healthCard = CreateCard(new Padding(16, 8, 16, 8));
            healthCard.Dock = DockStyle.Top;
            healthCard.Name = "StudioHealthCard";
            var openHealthBtn = CreateActionButton("查看统计", delegate {
                OpenBatteryHealthReportDialog();
            });
            openHealthBtn.Name = "StudioOpenHealthReportButton";
            string champ = String.IsNullOrEmpty(report7d.LongestLastingDevice) ? "积累中" : report7d.LongestLastingDevice;
            string healthSub = report7d.Devices.Count > 0
                ? String.Format("近 7 天：统计 {0} 台无线外设 · 充电 {1} 次 · 续航冠军：{2} · 异常 {3} 项",
                    report7d.Devices.Count, report7d.TotalChargeCount, champ, report7d.AnomalyCount)
                : "连接无线外设并持续使用后，自动生成日均耗电、充电频次与异常掉电分析";
            healthCard.Controls.Add(CreateSettingRow(BatteryEstimate.ReportTitle, healthSub, openHealthBtn, false));

            // 2.5 Personal asset library card (independent from full .mfbackup; never overwrites user settings)
            var assetCard = CreateCard(new Padding(16, 8, 16, 8));
            assetCard.Dock = DockStyle.Top;
            assetCard.Name = "PersonalAssetLibraryCard";

            var assetPackBtns = new FlowLayoutPanel {
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = palette.Card,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            var exportAssetBtn = CreateActionButton(Localization.T("studio.assets.export_btn", "导出分享包 (.zip)"), delegate {
                ExportAssetPackFromHost();
            });
            exportAssetBtn.Name = "StudioExportAssetPackButton";
            exportAssetBtn.Margin = Sp(0, 0, 8, 0);
            var importAssetBtn = CreateActionButton(Localization.T("studio.assets.import_btn", "导入素材 / 皮肤包…"), delegate {
                ImportAssetPackFromHost();
            });
            importAssetBtn.Name = "StudioImportAssetPackButton";
            importAssetBtn.Margin = Padding.Empty;
            assetPackBtns.Controls.Add(exportAssetBtn);
            assetPackBtns.Controls.Add(importAssetBtn);

            var aRow1 = CreateSettingRow(
                Localization.T("studio.assets.share_title", "素材与皮肤分享包（不含个人设置）"),
                Localization.T("studio.assets.share_desc", "打包或增量导入自定义真机图、自制皮肤（含贴图）与主题，不覆盖对方软件设置，方便留存或分享"),
                assetPackBtns, false);

            var assetDirBtns = new FlowLayoutPanel {
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = palette.Card,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            var openImgDirBtn = CreateActionButton(Localization.T("studio.assets.open_images_btn", "打开图片目录"), delegate {
                string err;
                if (!UserAssetPackArchive.OpenManagedDirectory(CustomDeviceCardImageStore.ManagedCardImagesDirectory, out err)) {
                    ShowNotice(err ?? "无法打开设备图片目录");
                }
            });
            openImgDirBtn.Name = "StudioOpenCardImagesDirButton";
            openImgDirBtn.Margin = Sp(0, 0, 8, 0);
            var openSkinDirBtn = CreateActionButton(Localization.T("studio.assets.open_skins_btn", "打开皮肤目录"), delegate {
                try {
                    string exe = SkinPluginLauncher.FindExecutable();
                    string dir = SkinPluginLauncher.OpenUserSkinsFolder(exe);
                    ShowNotice(Localization.Format("plugins.folder.opened", "已打开自定义皮肤目录（升级主程序不覆盖）：{0}", dir));
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("asset_pack", "studio_open_skins_err:" + ex.GetType().Name);
                    ShowNotice(Localization.Format("plugins.folder.open_failed", "无法打开自定义皮肤目录：{0}", SafeDiagnostic.Clean(ex.Message)));
                }
            });
            openSkinDirBtn.Name = "StudioOpenUserSkinsDirButton";
            openSkinDirBtn.Margin = Padding.Empty;
            assetDirBtns.Controls.Add(openImgDirBtn);
            assetDirBtns.Controls.Add(openSkinDirBtn);

            var aRow2 = CreateSettingRow(
                Localization.T("studio.assets.dirs_title", "本地素材保存位置（升级软件不覆盖）"),
                Localization.T("studio.assets.dirs_desc", "自定义设备图存放在 AppData\\Local\\MyFinderDeviceBattery\\custom-card-images，自制皮肤在 MyFinderSkinWidget\\skins"),
                assetDirBtns, true);
            assetCard.Controls.Add(aRow2);
            assetCard.Controls.Add(aRow1);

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
            var hHealth = CreateSectionHeading("续航与耗电", 16);
            var hAssets = CreateSectionHeading(Localization.T("studio.assets.heading", "我的个人素材库"), 16);
            var hBackup = CreateSectionHeading("备份与迁移", 16);

            root.Controls.Add(backupCard);
            root.Controls.Add(hBackup);
            root.Controls.Add(assetCard);
            root.Controls.Add(hAssets);
            root.Controls.Add(healthCard);
            root.Controls.Add(hHealth);
            root.Controls.Add(posterCard);
            root.Controls.Add(hPoster);
            root.Controls.SetChildIndex(backupCard, 0);
            root.Controls.SetChildIndex(hBackup, 1);
            root.Controls.SetChildIndex(assetCard, 2);
            root.Controls.SetChildIndex(hAssets, 3);
            root.Controls.SetChildIndex(healthCard, 4);
            root.Controls.SetChildIndex(hHealth, 5);
            root.Controls.SetChildIndex(posterCard, 6);
            root.Controls.SetChildIndex(hPoster, 7);
            return root;
        }

        void ExportAssetPackFromHost() {
            if (closing || IsDisposed) return;
            using (var dlg = new SaveFileDialog {
                Title = Localization.T("studio.assets.export_title", "导出个人素材与皮肤分享包"),
                Filter = "素材分享包 (*.zip)|*.zip",
                FileName = "MyFinder-Assets-" + DateTime.Now.ToString("yyyyMMdd") + ".zip"
            }) {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                var items = BuildDeviceItems();
                var nameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < items.Count; i++) {
                    if (items[i] != null && !String.IsNullOrEmpty(items[i].Key) && !nameMap.ContainsKey(items[i].Key)) {
                        nameMap[items[i].Key] = items[i].Name;
                    }
                }
                UserAssetPackSummary sum;
                string err;
                if (UserAssetPackArchive.ExportAssetPack(
                    dlg.FileName,
                    DeviceSettings.Current,
                    delegate(string k) { string n; return nameMap.TryGetValue(k, out n) ? n : k; },
                    out sum,
                    out err)) {
                    ShowNotice(Localization.Format("studio.assets.export_ok", "已导出素材包：真机图 {0} 张、皮肤 {1} 套（贴图 {2} 张）、主题 {3} 项", sum.CardImageCount, sum.SkinCount, sum.SkinAssetCount, sum.ThemeCount));
                } else {
                    ShowNotice(err ?? "导出素材包失败");
                }
            }
        }

        void ImportAssetPackFromHost() {
            if (closing || IsDisposed) return;
            using (var dlg = new OpenFileDialog {
                Title = Localization.T("studio.assets.import_title", "选择素材分享包 (.zip) 或皮肤文件 (.json)"),
                Filter = "素材或皮肤包 (*.zip;*.json)|*.zip;*.json",
                CheckFileExists = true,
                Multiselect = false
            }) {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                var prefCopy = DeviceSettings.Current.Clone();
                var devRefs = new List<AssetPackDeviceRef>();
                var items = BuildDeviceItems();
                for (int i = 0; i < items.Count; i++) {
                    if (items[i] != null && !String.IsNullOrEmpty(items[i].Key)) {
                        devRefs.Add(new AssetPackDeviceRef(items[i].Key, items[i].Name));
                    }
                }
                UserAssetPackSummary sum;
                string err;
                if (!UserAssetPackArchive.ImportAssetPack(dlg.FileName, prefCopy, devRefs, out sum, out err)) {
                    ShowNotice(err ?? "导入素材包失败");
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
                RebuildCurrentPage();
                ShowNotice(Localization.Format("studio.assets.import_ok", "导入成功：真机图 {0} 张、皮肤 {1} 套、主题 {2} 项（原有设置未变动）", sum.CardImageCount, sum.SkinCount, sum.ThemeCount));
            }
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

        CancellationTokenSource cardImageScan;

        void CancelCardImageScan() {
            if (cardImageScan != null) cardImageScan.Cancel();
        }

        async void RunCardImageBatchMatch(string sourcePath, bool fromZip, IList<ControlCenterDeviceItem> targets) {
            if (closing || Disposing || IsDisposed || !IsHandleCreated || String.IsNullOrWhiteSpace(sourcePath)) return;
            CancelCardImageScan();
            // Only immutable strings cross the UI thread boundary. Await resumes on the WinForms context.
            var snapshot = new List<ControlCenterDeviceItem>();
            foreach (var item in targets) {
                if (item != null) snapshot.Add(new ControlCenterDeviceItem { Key = item.Key, Name = item.Name, Kind = item.Kind });
            }
            List<CardImageMatchCandidate> candidates;
            using (var scan = new CancellationTokenSource()) {
                cardImageScan = scan;
                var token = scan.Token;
                try {
                    candidates = await Task.Run(delegate {
                        return fromZip ? CardImagePackMatcher.MatchZip(sourcePath, snapshot, token)
                            : CardImagePackMatcher.MatchFolder(sourcePath, snapshot, token);
                    }, token);
                    if (scan != cardImageScan || token.IsCancellationRequested || closing || Disposing || IsDisposed || !IsHandleCreated) return;
                } catch (OperationCanceledException) {
                    return;
                } catch (Exception ex) {
                    if (!token.IsCancellationRequested && !closing && !Disposing && !IsDisposed) {
                        SafeDiagnostic.Transition("card_match", "scan:" + ex.GetType().Name);
                        ShowNotice(Localization.T("card_img.scan_failed", "无法扫描所选素材，请检查文件和访问权限。"));
                    }
                    return;
                } finally {
                    if (cardImageScan == scan) cardImageScan = null;
                }
            }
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
