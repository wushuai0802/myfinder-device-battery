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
        static string SafeEllipsis(string text, int maxChars) {
            if (String.IsNullOrEmpty(text) || maxChars <= 1 || text.Length <= maxChars) return text ?? "";
            int cut = maxChars - 1;
            if (cut > 0 && Char.IsHighSurrogate(text[cut - 1])) cut--;
            return text.Substring(0, cut) + "…";
        }

        void CopySettingsTextSafely(string text, string successNotice) {
            try {
                if (copyText != null) copyText(text);
                else ControlCenterTokens.SafeCopyToClipboard(text);
                if (!String.IsNullOrEmpty(successNotice)) ShowNotice(successNotice);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "settings_copy_err:" + ex.GetType().Name);
                ShowNotice("复制失败，请稍后再试。");
            }
        }

        // ==================== PAGE 6: SETTINGS ====================
        Control BuildSettingsPage() {
            var headerCheckUpdateBtn = CreateActionButton(
                owner.UpdateAvailable
                    ? Localization.T("settings.update.view_new_btn", "查看新版本")
                    : Localization.T("settings.update.check_btn", "检查更新"),
                delegate {
                    if (owner.UpdateAvailable) {
                        owner.OpenUpdate();
                    } else {
                        owner.CheckUpdates();
                        ShowNotice(Localization.T("settings.update.checking_notice", "正在检查软件更新…"));
                    }
                }, false, owner.UpdateAvailable);
            headerCheckUpdateBtn.Name = "SettingsHeaderCheckUpdateButton";
            var root = CreatePageRoot(
                Localization.T("settings.title", "设置"),
                Localization.T("settings.subtitle", "管理后台同步节奏、自动识别与更新策略，以及本机只读接口"),
                headerCheckUpdateBtn);
            var pref = DeviceSettings.Current;

            // Group 1: General & Devices
            var generalCard = CreateCard(new Padding(16, 8, 16, 8));
            generalCard.Dock = DockStyle.Top;
            var genRows = new List<Control>();

            string startupState = StartupDiagnostics.Describe();
            string startupWarn = StartupDiagnostics.DescribeWarning();
            bool startupEnabled = startupState == "已启用";
            string startupSub = startupState == "已启用"
                ? (!String.IsNullOrEmpty(startupWarn) ? startupWarn : "当前：已启用 · 开机后自动在托盘静默运行")
                : startupState == "Windows 已禁用"
                    ? "当前：Windows 已禁用 · 请在任务管理器「启动应用」中重新启用"
                    : startupState == "目标失效"
                        ? "当前：自启路径已变 · 重新开启即可指向当前程序"
                        : startupState == "未设置"
                            ? "当前：未设置 · 开启后将在 Windows 启动目录创建快捷方式"
                            : "当前：无法确认 · 点击切换可尝试重新写入启动快捷方式";
            var autoStartToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = startupEnabled };
            autoStartToggle.Name = "AutoStartToggle";
            autoStartToggle.Toggled += delegate {
                string nextState, msg;
                StartupDiagnostics.TrySetEnabled(autoStartToggle.Checked, out nextState, out msg);
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.AutoStartInitialized = true; }, delegate {
                    ShowNotice(msg);
                    RebuildCurrentPage();
                });
            };
            var autoStartRow = CreateSettingRow(Localization.T("settings.autostart.title", "开机自启"), startupSub, autoStartToggle, false);
            autoStartRow.Name = "AutoStartSettingRow";
            genRows.Add(autoStartRow);

            var probeToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.AutoDetectMoreDevices, Enabled = !owner.IsProbeToggleBusy };
            probeToggle.Toggled += delegate {
                if (owner.IsProbeToggleBusy) return;
                bool next = probeToggle.Checked;
                var p = DeviceSettings.Current;
                p.AutoDetectMoreDevices = next;
                try { owner.SavePreferences(p); }
                catch (Exception) { probeToggle.Checked = !next; ShowNotice("设置未保存"); return; }
                owner.ConfigurationChanged(false);
                ShowNotice("正在重启读取组件…");
                owner.RestartGenericForProbeFamilies(next, delegate(bool ok, string notice) {
                    if (IsDisposed) return;
                    ShowNotice(ok ? (next ? "已开启，正在重新识别设备" : "已关闭，正在重新识别设备") : (notice ?? "已保存，读取组件暂未就绪"));
                    RebuildCurrentPage();
                });
            };
            genRows.Add(CreateSettingRow(
                Localization.T("settings.probe.title", "自动识别更多设备"),
                Localization.T("settings.probe.desc", "实验功能 · 只发送读取电量的查询；更改后将重启读取组件"),
                probeToggle, true));

            var dpiControlToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.DpiControlEnabled };
            dpiControlToggle.Name = "DpiControlToggle";
            dpiControlToggle.Toggled += delegate {
                bool next = dpiControlToggle.Checked;
                if (UpdatePreference(delegate(AudioBindings p) { p.DpiControlEnabled = next; })) {
                    ShowNotice(next ? "已开启鼠标 DPI 切换" : "已关闭鼠标 DPI 切换，不再发送 DPI 修改指令");
                } else {
                    RebuildCurrentPage();
                }
            };
            var dpiControlRow = CreateSettingRow(
                Localization.T("settings.dpi.title", "悬浮卡显示并允许调节鼠标 DPI"),
                Localization.T("settings.dpi.desc", "关闭后隐藏 DPI 档位并暂停回报率、背光与板载等主动硬件控制（已有省电记录会在重新开启后自动还原）"),
                dpiControlToggle, true);
            dpiControlRow.Name = "DpiControlSettingRow";
            genRows.Add(dpiControlRow);

            var pinCardToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.PinHoverCardOnClick };
            pinCardToggle.Name = "PinHoverCardOnClickToggle";
            pinCardToggle.Toggled += delegate {
                bool next = pinCardToggle.Checked;
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.PinHoverCardOnClick = next; }, delegate {
                    ShowNotice(next
                        ? Localization.T("settings.pin_card.notice_on", "已开启「点击固定悬浮卡」，点击托盘或任务栏打开后将固定显示")
                        : Localization.T("settings.pin_card.notice_off", "已关闭「点击固定悬浮卡」，恢复点击外部自动收起"));
                });
            };
            var pinCardRow = CreateSettingRow(
                Localization.T("settings.pin_card.title", "点击固定悬浮卡 (Card on click)"),
                Localization.T("settings.pin_card.desc", "开启后，左键点击托盘或任务栏电量打开悬浮卡时将保持固定，不受鼠标移出或点击窗口外影响；再次点击或按 Esc 收起"),
                pinCardToggle, true);
            pinCardRow.Name = "PinHoverCardOnClickRow";
            genRows.Add(pinCardRow);

            var discoveredLangs = Localization.DiscoverLanguages();
            string activeLang = Localization.NormalizeLanguageCode(pref.Language);
            if (!discoveredLangs.Exists(delegate(string c) { return String.Equals(c, activeLang, StringComparison.OrdinalIgnoreCase); })) {
                discoveredLangs.Add(activeLang);
            }
            // Cap visible segmented pills to 4 (keeping zh-CN, en-US, active language, and first extra pack) so Settings row never overflows.
            var shownLangs = new List<string>();
            for (int li = 0; li < discoveredLangs.Count && shownLangs.Count < 4; li++) {
                shownLangs.Add(discoveredLangs[li]);
            }
            if (!shownLangs.Exists(delegate(string c) { return String.Equals(c, activeLang, StringComparison.OrdinalIgnoreCase); })) {
                if (shownLangs.Count >= 4) shownLangs[3] = activeLang;
                else shownLangs.Add(activeLang);
            }
            string[] langCodes = shownLangs.ToArray();
            string[] langLabels = new string[langCodes.Length];
            int langIdx = 0;
            for (int li = 0; li < langCodes.Length; li++) {
                langLabels[li] = Localization.DisplayNameForLanguage(langCodes[li]);
                if (String.Equals(langCodes[li], activeLang, StringComparison.OrdinalIgnoreCase)) langIdx = li;
            }
            var langSeg = CreateSegmentedChoices(langLabels, langIdx, delegate(int idx) {
                string chosen = langCodes[idx];
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.Language = chosen; }, delegate {
                    Localization.SetLanguage(chosen);
                    Text = Localization.T("app.title", "MyFinder 控制中心");
                    if (rail != null && !rail.IsDisposed) rail.RefreshLocalizedLabels();
                    ShowNotice(Localization.Format("settings.language.switched", "界面语言已切换为：{0}", Localization.DisplayNameForLanguage(chosen)));
                    RebuildCurrentPage();
                });
            });
            langSeg.Name = "LanguageSelectorSegments";
            var langRow = CreateSettingRow(
                Localization.T("settings.language.title", "界面语言（外部语言包）"),
                Localization.T("settings.language.desc", "支持内置简体中文 / English，也可在用户数据目录 lang\\ 下放入自定义 .lang 文件即时生效"),
                langSeg, true);
            langRow.Name = "LanguageSettingRow";
            genRows.Add(langRow);

            var exportLangBtn = CreateActionButton(Localization.T("settings.language.export_btn", "生成自定义语言模板"), delegate {
                try {
                    string outPath = Localization.ExportCustomTemplate();
                    ShowNotice(Localization.Format("settings.language.exported", "已导出语言模板：{0}", outPath));
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("localization", "export_ui_err:" + ex.GetType().Name);
                    ShowNotice("导出失败：" + ex.Message);
                }
            });
            exportLangBtn.Name = "ExportLanguageTemplateButton";
            var exportLangRow = CreateSettingRow(
                Localization.T("settings.language.export_btn", "生成自定义语言模板"),
                Localization.T("settings.language.export_desc", "在用户配置目录导出 key = value 模板文件（custom-template.lang），修改并重命名即可扩展新语言"),
                exportLangBtn, true);
            exportLangRow.Name = "ExportLanguageTemplateRow";
            genRows.Add(exportLangRow);

            var stopped = owner.StoppedFamilyDevices;
            if (stopped.Count > 0) {
                foreach (var item in stopped) {
                    var target = item;
                    bool busy = owner.IsEnablingFamilyKey(target.MemoryKey);
                    var btn = CreateActionButton(busy ? "恢复中…" : "恢复读取", delegate {
                        owner.EnableFamilyDevice(target.MemoryKey, delegate(bool ok, string msg, bool empty) {
                            if (!IsDisposed) { ShowNotice(msg); RebuildCurrentPage(); }
                        });
                    });
                    btn.Enabled = !owner.IsFamilyOpBusy;
                    genRows.Add(CreateSettingRow("已停止读取：" + target.DisplayName, "点击右侧按钮恢复对此设备的电量查询", btn, true));
                }
            }

            var pauseFullscreenToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.PausePollingInFullscreen };
            pauseFullscreenToggle.Name = "PauseFullscreenPollingToggle";
            pauseFullscreenToggle.Toggled += delegate {
                bool next = pauseFullscreenToggle.Checked;
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.PausePollingInFullscreen = next; }, delegate {
                    ShowNotice(next ? "已开启全屏游戏暂停主动轮询（退回桌面自动刷新）" : "已关闭全屏暂停轮询");
                });
            };
            var pauseFullscreenRow = CreateSettingRow(
                Localization.T("settings.fullscreen_pause.title", "全屏游戏时暂停主动轮询"),
                Localization.T("settings.fullscreen_pause.desc", "全屏独占或无边框游戏期间暂停主动 HID 发包查询，避免高回报率鼠标微顿卡，退回桌面自动刷新"),
                pauseFullscreenToggle, true);
            pauseFullscreenRow.Name = "PauseFullscreenPollingRow";
            genRows.Add(pauseFullscreenRow);

            int bgIdx = pref.BackgroundSeconds == 60 ? 0 : pref.BackgroundSeconds == 120 ? 1 : 2;
            genRows.Add(CreateSettingRow(
                Localization.T("settings.bg_interval.title", "后台同步间隔"),
                Localization.T("settings.bg_interval.desc", "托盘面板收起时的后台轮询频率"),
                CreateSegmentedChoices(new[] {
                    Localization.T("settings.bg_interval.1m", "1 分钟"),
                    Localization.T("settings.bg_interval.2m", "2 分钟"),
                    Localization.T("settings.bg_interval.5m", "5 分钟")
                }, bgIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.BackgroundSeconds = idx == 0 ? 60 : idx == 1 ? 120 : 300; });
                }), true));

            int estModeIdx = String.Equals(AudioBindings.NormalizeBatteryEstimateMode(pref.BatteryEstimateMode), BatteryEstimate.ModeActive, StringComparison.Ordinal) ? 1 : 0;
            var estModeSeg = CreateSegmentedChoices(new[] {
                Localization.T("settings.estimate.daily", "按日均习惯"),
                Localization.T("settings.estimate.active", "按连续使用")
            }, estModeIdx, delegate(int idx) {
                string nextMode = idx == 1 ? BatteryEstimate.ModeActive : BatteryEstimate.ModeDaily;
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.BatteryEstimateMode = nextMode; }, delegate {
                    ShowNotice(nextMode == BatteryEstimate.ModeDaily
                        ? "已切换为按日均耗电与使用习惯预估续航（样本不足 1 天时自动按连续使用估算）"
                        : "已切换为按活跃耗电速率预估连续使用时长");
                });
            });
            estModeSeg.Name = "BatteryEstimateModeSegments";
            var estModeRow = CreateSettingRow(
                Localization.T("settings.estimate.title", "续航预估方式"),
                Localization.T("settings.estimate.desc", "按近 7 天日均耗电与使用时长估算还能用几天，或切换为按连续使用时长估算"),
                estModeSeg, true);
            estModeRow.Name = "BatteryEstimateModeRow";
            genRows.Add(estModeRow);

            var rememberToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.RememberReadings };
            rememberToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) {
                    p.RememberReadings = rememberToggle.Checked;
                    if (!rememberToggle.Checked) p.KeepOfflineDevicesVisible = false;
                });
            };
            genRows.Add(CreateSettingRow(
                Localization.T("settings.remember.title", "跨重启保留读数"),
                Localization.T("settings.remember.desc", "关闭保留不删除已有历史，需通过下方按钮单独清除"),
                rememberToggle, true));

            var keepOfflineToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "KeepOfflineDevicesToggle", Checked = pref.RememberReadings && pref.KeepOfflineDevicesVisible };
            keepOfflineToggle.Toggled += delegate {
                bool next = keepOfflineToggle.Checked;
                if (!UpdatePreference(delegate(AudioBindings p) {
                    p.KeepOfflineDevicesVisible = next;
                    if (next) p.RememberReadings = true;
                })) {
                    keepOfflineToggle.Checked = !next;
                } else {
                    ShowNotice(next ? "已开启：休眠或断开的外设将继续保留在主面板显示" : "已关闭：长期离线的外设将从主面板自动收起");
                }
            };
            var keepOfflineRow = CreateSettingRow(
                Localization.T("settings.keep_offline.title", "断连/休眠设备继续留在主面板"),
                Localization.T("settings.keep_offline.desc", "配合「跨重启保留读数」使用，无线外设关机或休眠后仍以柔和暗色常驻显示上次电量"),
                keepOfflineToggle, true);
            keepOfflineRow.Name = "KeepOfflineDevicesRow";
            genRows.Add(keepOfflineRow);

            genRows.Add(CreateSettingRow(
                Localization.T("settings.clear_history.title", "清除历史读数"),
                Localization.T("settings.clear_history.desc", "清空本地缓存的上次电量记录"),
                CreateActionButton(Localization.T("settings.clear_history.btn", "清除"), delegate {
                    owner.ClearReadingHistory();
                    ShowNotice("正在清除历史读数…");
                }), true));
            for (int i = genRows.Count - 1; i >= 0; i--) generalCard.Controls.Add(genRows[i]);

            // Group 1.5: Visual & Tactile Mode + In-Memory PCM Micro Sounds + Magnetic Snap Threshold
            var tactileCard = CreateCard(new Padding(16, 8, 16, 8));
            tactileCard.Dock = DockStyle.Top;
            tactileCard.Name = "VisualTactileCard";
            var tactileRows = new List<Control>();
            var activeSupporter = SupporterBadgeVerifier.ResolveActive(pref);
            string curVisualMode = AudioBindings.NormalizeVisualTactileMode(pref.VisualTactileMode);
            string effVisualMode = (pref.ReducedMotion || curVisualMode == VisualTactilePolicy.ModeMinimal)
                ? VisualTactilePolicy.ModeMinimal
                : (VisualTactilePolicy.TrialVividRequested ? VisualTactilePolicy.ModeVivid : VisualTactilePolicy.ResolveEffectiveMode(pref, activeSupporter, true));
            int visualModeIdx = effVisualMode == VisualTactilePolicy.ModeMinimal ? 0 : (effVisualMode == VisualTactilePolicy.ModeVivid ? 2 : 1);
            ControlCenterSegments visualModeSeg = null;
            visualModeSeg = new ControlCenterSegments(
                new[] { Localization.T("settings.tactile.mode_minimal", "极简省电"), Localization.T("settings.tactile.mode_standard", "标准灵动"), Localization.T("settings.tactile.mode_vivid", "炫彩满血") },
                visualModeIdx,
                delegate(int idx) {
                    string chosen = idx == 0 ? VisualTactilePolicy.ModeMinimal : (idx == 2 ? VisualTactilePolicy.ModeVivid : VisualTactilePolicy.ModeStandard);
                    var curBadge = SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current);
                    if (chosen == VisualTactilePolicy.ModeVivid && !VisualTactilePolicy.CanPersistMode(chosen, curBadge)) {
                        if (SupporterTrialManager.IsTrialActive) {
                            VisualTactilePolicy.SetTrialVivid(true);
                            UpdatePreferenceInPlace(delegate(AudioBindings p) {
                                p.ReducedMotion = false;
                                if (AudioBindings.NormalizeVisualTactileMode(p.VisualTactileMode) == VisualTactilePolicy.ModeMinimal) {
                                    p.VisualTactileMode = VisualTactilePolicy.ModeStandard;
                                }
                            }, delegate {
                                TactileMicroSoundEngine.TryPlayWithFallback(TactileSoundId.CeramicDetent, TactileSoundId.Click);
                                ShowNotice(Localization.T("settings.tactile.trial_notice", "试用中：可即时感受炫彩粒子与大师音效，试用结束自动恢复标准灵动。"));
                            });
                            return;
                        }
                        ShowNotice(VisualTactilePolicy.BuildUnlockNotice(SupporterEntitlements.RankSupporter, Localization.T("settings.tactile.vivid_feature", "炫彩满血视效")));
                        var latest = DeviceSettings.Current;
                        string fbNorm = AudioBindings.NormalizeVisualTactileMode(latest.VisualTactileMode);
                        string fbEff = (latest.ReducedMotion || fbNorm == VisualTactilePolicy.ModeMinimal) ? VisualTactilePolicy.ModeMinimal : VisualTactilePolicy.ModeStandard;
                        int fallbackIdx = fbEff == VisualTactilePolicy.ModeMinimal ? 0 : 1;
                        if (visualModeSeg != null && !visualModeSeg.IsDisposed) visualModeSeg.SetSelectedIndex(fallbackIdx);
                        OpenSupportSection(true);
                        return;
                    }
                    VisualTactilePolicy.SetTrialVivid(false);
                    UpdatePreferenceInPlace(delegate(AudioBindings p) {
                        p.VisualTactileMode = chosen;
                        p.ReducedMotion = (chosen == VisualTactilePolicy.ModeMinimal);
                    }, delegate {
                        if (chosen == VisualTactilePolicy.ModeVivid) {
                            TactileMicroSoundEngine.TryPlayWithFallback(TactileSoundId.CeramicDetent, TactileSoundId.Click);
                            ShowNotice(Localization.T("settings.tactile.vivid_notice", "已切换至「炫彩满血」：按当前支持者档位启用充能粒子与操作音效"));
                        } else if (chosen == VisualTactilePolicy.ModeMinimal) {
                            ShowNotice(Localization.T("settings.tactile.minimal_notice", "已切换至「极简省电」：关闭动画、粒子与操作音效"));
                        } else {
                            TactileMicroSoundEngine.TryPlay(TactileSoundId.Click);
                            ShowNotice(Localization.T("settings.tactile.standard_notice", "已切换至「标准灵动」：平滑过渡、低开销"));
                        }
                    });
                },
                palette, subFont, subBoldFont, uiScale);
            visualModeSeg.Name = "VisualTactileModeSegments";
            string visualModeSub = Localization.T("settings.tactile.mode_desc", "极简（无动画无音效）· 标准（平滑过渡）· 炫彩（支持者脉冲 / 咖啡粒子流 / 曜金满电礼花）");
            var visualModeRow = CreateSettingRow(Localization.T("settings.tactile.mode_title", "视觉动效模式"), visualModeSub, visualModeSeg, false);
            visualModeRow.Name = "VisualTactileModeRow";
            tactileRows.Add(visualModeRow);

            var microSoundToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "EnableMicroSoundsToggle", Checked = pref.EnableMicroSounds };
            microSoundToggle.Toggled += delegate {
                bool next = microSoundToggle.Checked;
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.EnableMicroSounds = next; }, delegate {
                    if (next) {
                        TactileMicroSoundEngine.TryPlay(TactileSoundId.Click);
                        ShowNotice(Localization.T("settings.tactile.sound_on", "已开启操作音效（全屏游戏、极简省电或高对比度时自动静音）"));
                    } else {
                        ShowNotice(Localization.T("settings.tactile.sound_off", "已关闭操作音效"));
                    }
                });
            };
            string soundSub = Localization.T("settings.tactile.sound_desc", "默认关闭（免费：轻触 · 咖啡：陶瓷、阻尼 · 曜金：水滴、落锁）");
            var microSoundRow = CreateSettingRow(Localization.T("settings.tactile.sound_title", "操作音效"), soundSub, microSoundToggle, true);
            microSoundRow.Name = "EnableMicroSoundsRow";
            tactileRows.Add(microSoundRow);

            var previewBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
            var soundPackSpec = new[] {
                new KeyValuePair<TactileSoundId, string>(TactileSoundId.Click, Localization.T("settings.tactile.sound_click", "轻触")),
                new KeyValuePair<TactileSoundId, string>(TactileSoundId.CeramicDetent, Localization.T("settings.tactile.sound_ceramic", "陶瓷")),
                new KeyValuePair<TactileSoundId, string>(TactileSoundId.MuteThud, Localization.T("settings.tactile.sound_thud", "阻尼")),
                new KeyValuePair<TactileSoundId, string>(TactileSoundId.GlassDrop, Localization.T("settings.tactile.sound_drop", "水滴")),
                new KeyValuePair<TactileSoundId, string>(TactileSoundId.MechLock, Localization.T("settings.tactile.sound_lock", "落锁"))
            };
            for (int si = 0; si < soundPackSpec.Length; si++) {
                TactileSoundId sid = soundPackSpec[si].Key;
                string slabel = soundPackSpec[si].Value;
                int reqRank = TactileMicroSoundEngine.RequiredRank(sid);
                bool unlocked = VisualTactilePolicy.EffectiveRank(activeSupporter, true) >= reqRank;
                string lockedLabel = reqRank >= SupporterEntitlements.RankFounder
                    ? Localization.Format("settings.tactile.tier_founder", "{0} · 曜金", slabel)
                    : Localization.Format("settings.tactile.tier_coffee", "{0} · 咖啡", slabel);
                var sbtn = CreateActionButton(unlocked ? slabel : lockedLabel, delegate {
                    var latestPref = DeviceSettings.Current;
                    var latestBadge = SupporterBadgeVerifier.ResolveActive(latestPref);
                    if (VisualTactilePolicy.EffectiveRank(latestBadge, true) < reqRank) {
                        ShowNotice(VisualTactilePolicy.BuildUnlockNotice(reqRank, TactileMicroSoundEngine.DisplayName(sid)));
                        OpenSupportSection(true);
                        return;
                    }
                    if (!latestPref.EnableMicroSounds || AudioBindings.NormalizeVisualTactileMode(latestPref.VisualTactileMode) == VisualTactilePolicy.ModeMinimal) {
                        ShowNotice(Localization.T("settings.tactile.preview_need_on", "请先开启「操作音效」并退出极简省电模式后再试听"));
                        return;
                    }
                    if (!TactileMicroSoundEngine.TryPlay(sid, latestPref, latestBadge, true)) {
                        ShowNotice(Localization.T("settings.tactile.preview_muted", "当前已自动静音（全屏应用、减少动态效果或高对比度）"));
                    }
                });
                sbtn.Name = "MicroSoundPreview_" + sid.ToString();
                sbtn.Margin = new Padding(si == 0 ? 0 : S(4), 0, 0, 0);
                previewBtns.Controls.Add(sbtn);
            }
            var soundPreviewRow = CreateSettingRow(Localization.T("settings.tactile.preview_title", "音效试听"), Localization.T("settings.tactile.preview_desc", "点击试听；标有「咖啡」「曜金」的音效需对应档位，试用期间可直接试听"), previewBtns, true);
            soundPreviewRow.Name = "MicroSoundPreviewRow";
            tactileRows.Add(soundPreviewRow);

            var thresholdSnapSlider = new MagneticSnapSlider(
                MagneticSnapPurpose.LowBatteryThreshold,
                new[] { 10, 15, 20, 30, 40 },
                pref.WarningThreshold,
                "%",
                palette,
                dark,
                uiScale);
            thresholdSnapSlider.Name = "LowBatteryThresholdSnapSlider";
            thresholdSnapSlider.Committed += delegate(object sender, int nextThreshold) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.WarningThreshold = nextThreshold; }, delegate {
                    ShowNotice(Localization.Format("settings.tactile.threshold_saved", "低电量提醒阈值已设为 {0}%", nextThreshold));
                });
            };
            var thresholdSnapRow = CreateSettingRow(Localization.T("settings.tactile.threshold_title", "低电量提醒阈值"), Localization.T("settings.tactile.threshold_desc", "可选 10 / 15 / 20 / 30 / 40%，拖动选择，松手保存"), thresholdSnapSlider, true);
            thresholdSnapRow.Name = "LowBatteryThresholdSnapRow";
            tactileRows.Add(thresholdSnapRow);

            for (int i = tactileRows.Count - 1; i >= 0; i--) tactileCard.Controls.Add(tactileRows[i]);

            // Group 2: Audio & Volume Mixer
            var audioCard = CreateCard(new Padding(16, 8, 16, 8));
            audioCard.Dock = DockStyle.Top;
            audioCard.Name = "AudioBindingsCard";
            var audioRows = new List<Control>();
            var openMixerBtn = CreateActionButton(Localization.T("settings.audio.mixer_btn", "打开混音器"), delegate {
                owner.ShowVolumeMixerFromWidget();
            });
            openMixerBtn.Name = "AudioOpenVolumeMixerButton";
            var openMixerRow = CreateSettingRow(
                Localization.T("settings.audio.mixer_title", "应用音量混音器"),
                Localization.T("settings.audio.mixer_desc", "单独调节或静音当前输出设备上正在发声的应用"),
                openMixerBtn, false);
            openMixerRow.Name = "AudioVolumeMixerRow";
            audioRows.Add(openMixerRow);

            var captureDevs = AudioControl.ActiveCaptureDevices(owner.Audio);
            string curInputName = AudioControl.CurrentInputName(owner.Audio);
            string curInputId = AudioControl.CurrentInputId(owner.Audio);
            string inputBtnText = SafeEllipsis(curInputName, 18);
            Control inputPickBtn = null;
            inputPickBtn = CreateActionButton((captureDevs.Length > 0 ? inputBtnText : "未检测到") + " ▾", delegate {
                var freshCaps = AudioControl.ActiveCaptureDevices(owner.Audio);
                if (freshCaps.Length == 0) {
                    ShowNotice("未检测到可用的音频输入（麦克风）设备");
                    return;
                }
                string activeIn = AudioControl.CurrentInputId(owner.Audio);
                var menu = new ContextMenuStrip();
                for (int cIdx = 0; cIdx < freshCaps.Length; cIdx++) {
                    var cap = freshCaps[cIdx];
                    string capId = cap.Id;
                    string capName = String.IsNullOrWhiteSpace(cap.Name) ? "麦克风" : cap.Name;
                    var mi = new ToolStripMenuItem(capName) { Checked = AudioControl.SameId(activeIn, capId) };
                    mi.Click += delegate {
                        owner.SelectAudioInput(capId);
                        if (inputPickBtn != null && !inputPickBtn.IsDisposed) {
                            inputPickBtn.Text = SafeEllipsis(capName, 18) + " ▾";
                        }
                        ShowNotice("已请求切换默认麦克风至「" + capName + "」");
                    };
                    menu.Items.Add(mi);
                }
                ThemedContextMenu.Apply(menu);
                ThemedDropdownHelper.ShowToggleMenu(this, inputPickBtn, menu, "cc_input_menu");
            });
            inputPickBtn.Name = "AudioDefaultInputButton";
            var defaultInputRow = CreateSettingRow(
                "默认音频输入（麦克风）",
                "一键切换 Windows 系统与通讯默认麦克风（如在耳机麦与桌面/有线麦之间切换）；托盘「音源与麦克风」页亦支持直切",
                inputPickBtn,
                true);
            defaultInputRow.Name = "AudioDefaultInputRow";
            audioRows.Add(defaultInputRow);

            bool micAvailable = owner.Audio != null && owner.Audio.MicrophoneAvailable && owner.Audio.MicrophoneMuted.HasValue && owner.AudioControlsAvailable;
            bool curMicMuted = micAvailable && owner.Audio.MicrophoneMuted == true;
            string micLabel = !micAvailable ? "无麦克风" : (curMicMuted ? "已静音" : "麦克风开"); // hygiene:allow-cjk
            var braunMuteBtn = new BraunTactileMuteButton(micLabel, curMicMuted, palette, dark, uiScale);
            braunMuteBtn.Name = "BraunMicMuteButton";
            braunMuteBtn.Enabled = micAvailable;
            braunMuteBtn.MutedToggled += delegate {
                // Never optimistically flip Muted display: wait for real audio readback to refresh the button.
                owner.ToggleMicrophoneMute();
            };
            var braunMuteRow = CreateSettingRow(Localization.T("settings.tactile.mic_title", "麦克风一键静音"), Localization.T("settings.tactile.mic_desc", "点击即可静音或恢复；开启「操作音效」后会播放提示音"), braunMuteBtn, true);
            braunMuteRow.Name = "AudioBraunMicMuteRow";
            audioRows.Add(braunMuteRow);

            string[] autoSwKeys = { "off", "connect", "connect_and_restore" };
            string[] autoSwLabels = { "关闭", "连入切耳机", "连入切换 · 断开切回" };
            var inlineMixerToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "AudioInlineMixerToggle", Checked = pref.InlineAppVolume };
            inlineMixerToggle.Toggled += delegate {
                bool next = inlineMixerToggle.Checked;
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.InlineAppVolume = next; }, delegate {
                    if (next) owner.RefreshAudioSessions();
                });
            };
            var inlineMixerRow = CreateSettingRow("在主面板常驻应用音量", "默认关闭；开启后在环形主面板底部直接显示最活跃的 2 个发声应用滑块，更多应用仍可进入完整混音器", inlineMixerToggle, true);
            inlineMixerRow.Name = "AudioInlineMixerRow";
            audioRows.Add(inlineMixerRow);

            var alwaysAudioToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "AlwaysShowAudioSwitchCardToggle", Checked = pref.AlwaysShowAudioSwitchCard };
            alwaysAudioToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.AlwaysShowAudioSwitchCard = alwaysAudioToggle.Checked; });
            };
            var alwaysAudioRow = CreateSettingRow("主面板常驻扬声器/耳机切换", "开启后即使无线耳机离线或休眠，托盘主面板仍保留一键输出切换按钮", alwaysAudioToggle, true);
            alwaysAudioRow.Name = "AlwaysShowAudioSwitchCardRow";
            audioRows.Add(alwaysAudioRow);

            var hideVolumeToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "HideMainPanelVolumeToggle", Checked = pref.HideMainPanelVolume };
            hideVolumeToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.HideMainPanelVolume = hideVolumeToggle.Checked; });
            };
            var hideVolumeRow = CreateSettingRow("主面板仅显示电量（隐藏音量模块）", "默认关闭；开启后托盘主面板仅显示外设电量，隐藏底部系统音量条与应用音量滑块，控制中心音频页与全局快捷键不受影响", hideVolumeToggle, true);
            hideVolumeRow.Name = "HideMainPanelVolumeRow";
            audioRows.Add(hideVolumeRow);

            int autoSwIdx = Math.Max(0, Array.IndexOf(autoSwKeys, AudioBindings.NormalizeAutoSwitchHeadsetAudio(pref.AutoSwitchHeadsetAudio)));
            var autoSwSeg = CreateSegmentedChoices(autoSwLabels, autoSwIdx, delegate(int idx) {
                string nextMode = autoSwKeys[idx];
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.AutoSwitchHeadsetAudio = nextMode; }, delegate {
                    owner.ResetHeadsetAutoSwitchBaseline();
                });
            });
            autoSwSeg.Name = "AudioAutoSwitchHeadsetSegments";
            bool autoSwNeedBind = AudioBindings.NormalizeAutoSwitchHeadsetAudio(pref.AutoSwitchHeadsetAudio) != "off"
                && owner.Audio != null && (!owner.Audio.HeadsetAvailable || String.IsNullOrEmpty(owner.Audio.HeadsetId));
            string autoSwDesc = Localization.T("audio.autoswitch.desc", "默认关闭；开启后检测到无线/蓝牙耳机上线时自动切换默认输出，也可在断开后自动切回扬声器")
                + (autoSwNeedBind ? Localization.T("audio.autoswitch.need_bind", "（当前未识别到唯一耳机输出，请在上方「耳机输出」手动绑定您的耳机，否则上线后无法自动切换）") : "");
            var autoSwRow = CreateSettingRow(Localization.T("audio.autoswitch.title", "连接耳机自动切换音源"), autoSwDesc, autoSwSeg, true);
            autoSwRow.Name = "AudioAutoSwitchHeadsetRow";
            audioRows.Add(autoSwRow);

            var routeHeaderBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
            var refreshAppsBtn = CreateActionButton("刷新发声应用", delegate {
                owner.RefreshAudioSessions();
                ShowNotice("正在扫描当前发声的应用…");
            }, false, false, "refresh");
            refreshAppsBtn.Name = "AudioAppRoutesRefreshButton";
            routeHeaderBtns.Controls.Add(refreshAppsBtn);
            if (pref.AppAudioRoutes != null && pref.AppAudioRoutes.Count > 0) {
                var clearRoutesBtn = CreateActionButton("清除已保存规则", delegate {
                    if (UpdatePreference(delegate(AudioBindings p) { p.ClearAppAudioRoutes(); })) {
                        ShowNotice("已清空程序内保存的应用路由记录（正在运行的应用请在混音器切回默认）");
                    }
                });
                clearRoutesBtn.Name = "AudioAppRoutesClearButton";
                clearRoutesBtn.Margin = Sp(8, 0, 0, 0);
                routeHeaderBtns.Controls.Add(clearRoutesBtn);
            }
            var routeHeaderRow = CreateSettingRow(
                "应用独立输出路由",
                "可为游戏、音乐等程序分别指定耳机或扬声器输出（无需区分设备类型，任意声卡均可选）；托盘混音器亦支持一键切换",
                routeHeaderBtns,
                true);
            routeHeaderRow.Name = "AudioAppRoutesRow";
            audioRows.Add(routeHeaderRow);

            var activeRenderDevs = AppAudioPolicy.ActiveRenderDevices(owner.Audio);
            var activeSessionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (owner.Audio != null && owner.Audio.AppSessions != null && owner.Audio.AppSessions.Length > 0) {
                int shown = Math.Min(owner.Audio.AppSessions.Length, 12);
                for (int sIdx = 0; sIdx < shown; sIdx++) {
                    var sess = owner.Audio.AppSessions[sIdx];
                    if (sess == null || String.IsNullOrEmpty(sess.Key)) continue;
                    activeSessionKeys.Add(sess.Key);
                    string routedId = String.IsNullOrWhiteSpace(sess.RoutedEndpointId) ? null : sess.RoutedEndpointId.Trim();
                    string currentLabel = routedId == null
                        ? "跟随系统默认"
                        : AppAudioPolicy.ShortEndpointLabel(sess.EndpointName, routedId, owner.Audio);
                    string subText = routedId == null
                        ? ("当前播放：" + (String.IsNullOrWhiteSpace(sess.EndpointName) ? "系统默认输出" : sess.EndpointName))
                        : ("已独立指定输出：" + (String.IsNullOrWhiteSpace(sess.EndpointName) ? currentLabel : sess.EndpointName));
                    string capturedSrc = sess.EndpointId;
                    string capturedKey = sess.Key;
                    string capturedName = String.IsNullOrWhiteSpace(sess.DisplayName) ? "未知应用" : sess.DisplayName;
                    string capturedRouted = routedId;
                    Control pickBtn = null;
                    pickBtn = CreateActionButton(currentLabel + " ▾", delegate {
                        if (activeRenderDevs.Length == 0) {
                            ShowNotice("未检测到可用的音频输出设备");
                            return;
                        }
                        var menu = new ContextMenuStrip();
                        var defMi = new ToolStripMenuItem("跟随系统默认") { Checked = capturedRouted == null };
                        defMi.Click += delegate {
                            owner.SelectAppSessionOutput(capturedSrc, capturedKey, null);
                            ShowNotice("已请求恢复「" + capturedName + "」跟随系统默认输出");
                        };
                        menu.Items.Add(defMi);
                        menu.Items.Add(new ToolStripSeparator());
                        for (int dIdx = 0; dIdx < activeRenderDevs.Length; dIdx++) {
                            var rd = activeRenderDevs[dIdx];
                            string rdId = rd.Id;
                            string rdLabel = String.IsNullOrWhiteSpace(rd.Name) ? rdId : rd.Name;
                            if (owner.Audio != null && !String.IsNullOrEmpty(owner.Audio.HeadsetId) && AudioControl.SameId(owner.Audio.HeadsetId, rdId)) rdLabel += "（耳机）";
                            else if (owner.Audio != null && !String.IsNullOrEmpty(owner.Audio.SpeakerId) && AudioControl.SameId(owner.Audio.SpeakerId, rdId)) rdLabel += "（扬声器）";
                            bool sel = capturedRouted != null && AudioControl.SameId(capturedRouted, rdId);
                            var mi = new ToolStripMenuItem(rdLabel) { Checked = sel };
                            mi.Click += delegate {
                                owner.SelectAppSessionOutput(capturedSrc, capturedKey, rdId);
                                ShowNotice("已请求将「" + capturedName + "」输出切换至 " + rdLabel);
                            };
                            menu.Items.Add(mi);
                        }
                        ThemedContextMenu.Apply(menu);
                        ThemedDropdownHelper.ShowToggleMenu(this, pickBtn, menu, "cc_route_menu");
                    });
                    pickBtn.Name = "AudioAppRoutePickButton_" + sIdx;
                    var appRouteRow = CreateSettingRow("  " + capturedName, subText, pickBtn, true);
                    appRouteRow.Name = "AudioAppRouteItemRow_" + sIdx;
                    audioRows.Add(appRouteRow);
                }
            }
            if (pref.AppAudioRoutes != null && pref.AppAudioRoutes.Count > 0) {
                int savedShown = 0;
                foreach (var kv in pref.AppAudioRoutes) {
                    if (savedShown >= 8) break;
                    if (String.IsNullOrWhiteSpace(kv.Key) || activeSessionKeys.Contains(kv.Key)) continue;
                    string savedKey = kv.Key;
                    string epLabel = AppAudioPolicy.ShortEndpointLabel(null, kv.Value, owner.Audio);
                    string friendlyApp = savedKey;
                    if (friendlyApp.StartsWith("exe:", StringComparison.OrdinalIgnoreCase)) {
                        try { friendlyApp = Path.GetFileName(friendlyApp.Substring(4)); }
                        catch (ArgumentException ex) { SafeDiagnostic.Transition("app_audio_route", "fmt_exe:" + ex.GetType().Name); }
                    }
                    var rmBtn = CreateActionButton("移除记录", delegate {
                        if (UpdatePreference(delegate(AudioBindings p) { p.SetAppAudioRoute(savedKey, null); })) {
                            ShowNotice("已移除「" + friendlyApp + "」的路由记录");
                        }
                    });
                    rmBtn.Name = "AudioAppRouteRemoveButton_" + savedShown;
                    var savedRow = CreateSettingRow("  " + friendlyApp, "当前未发声 · 上次指定：" + epLabel, rmBtn, true);
                    savedRow.Name = "AudioAppRouteSavedRow_" + savedShown;
                    audioRows.Add(savedRow);
                    savedShown++;
                }
            }

            var scopeKeys = new List<string> { null };
            var scopeLabels = new List<string> { "全局默认" };
            if (owner.WirelessDevices != null) {
                for (int i = 0; i < owner.WirelessDevices.Length; i++) {
                    var wd = owner.WirelessDevices[i];
                    if (wd != null && wd.Kind == "headset" && !String.IsNullOrEmpty(wd.Id) && !scopeKeys.Contains(wd.Id)) {
                        scopeKeys.Add(wd.Id);
                        string alias;
                        string dn = pref.DeviceAliases != null && pref.DeviceAliases.TryGetValue(wd.Id, out alias) && !String.IsNullOrWhiteSpace(alias) ? alias : wd.Name;
                        scopeLabels.Add(String.IsNullOrWhiteSpace(dn) ? wd.Id : dn);
                    }
                }
            }
            if (pref.AudioDeviceBindings != null) {
                foreach (var kv in pref.AudioDeviceBindings) {
                    if (!String.IsNullOrEmpty(kv.Key) && !scopeKeys.Contains(kv.Key)) {
                        scopeKeys.Add(kv.Key);
                        string alias;
                        string dn = pref.DeviceAliases != null && pref.DeviceAliases.TryGetValue(kv.Key, out alias) && !String.IsNullOrWhiteSpace(alias) ? alias : kv.Key;
                        scopeLabels.Add(dn);
                    }
                }
            }
            int activeScopeIdx = scopeKeys.IndexOf(audioBindingScopeKey);
            if (activeScopeIdx < 0) { audioBindingScopeKey = null; activeScopeIdx = 0; }
            if (scopeKeys.Count > 1) {
                var scopeSeg = CreateSegmentedChoices(scopeLabels.ToArray(), activeScopeIdx, delegate(int idx) {
                    audioBindingScopeKey = idx >= 0 && idx < scopeKeys.Count ? scopeKeys[idx] : null;
                    RebuildCurrentPage(true);
                });
                var scopeRow = CreateSettingRow("端点绑定作用域", "可为特定无线耳机配置独立的扬声器 / 耳机 / 麦克风按钮绑定", scopeSeg, true);
                scopeRow.Name = "AudioBindScopeRow";
                audioRows.Add(scopeRow);
            }
            var scopedAudioPref = audioBindingScopeKey == null ? pref : DeviceSettings.ForAudioDevice(audioBindingScopeKey);
            audioRows.Add(CreateAudioBindingRow("扬声器按钮", "speaker", scopedAudioPref.SpeakerEndpointId, "AudioBindSpeakerRow", "AudioBindSpeakerButton", true, audioBindingScopeKey));
            audioRows.Add(CreateAudioBindingRow("耳机按钮", "headset", scopedAudioPref.HeadsetEndpointId, "AudioBindHeadsetRow", "AudioBindHeadsetButton", true, audioBindingScopeKey));
            audioRows.Add(CreateAudioBindingRow("麦克风按钮", "microphone", scopedAudioPref.MicrophoneEndpointId, "AudioBindMicrophoneRow", "AudioBindMicrophoneButton", true, audioBindingScopeKey));
            var hotkeys = pref.AudioHotkeys ?? new AudioHotkeySettings();
            audioRows.Add(CreateAudioHotkeyRow("切换扬声器 / 耳机快捷键", "在扬声器与耳机之间来回切换默认音频输出", "toggle", hotkeys.ToggleOutput, "AudioHotkeyToggleRow", "AudioHotkeyToggleButton", true));
            audioRows.Add(CreateAudioHotkeyRow("切换至扬声器快捷键", "单独一键将默认音频输出切换至扬声器", "speaker", hotkeys.SwitchSpeaker, "AudioHotkeySpeakerRow", "AudioHotkeySpeakerButton", true));
            audioRows.Add(CreateAudioHotkeyRow("切换至耳机快捷键", "单独一键将默认音频输出切换至耳机", "headset", hotkeys.SwitchHeadset, "AudioHotkeyHeadsetRow", "AudioHotkeyHeadsetButton", true));
            audioRows.Add(CreateAudioHotkeyRow("麦克风一键静音快捷键", "随时一键静音或取消静音默认麦克风（游戏 / 全屏无需切出）", "mic_mute", hotkeys.ToggleMicMute, "AudioHotkeyMicMuteRow", "AudioHotkeyMicMuteButton", true));

            var audioActBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
            var refreshAudioBtn = CreateActionButton("刷新列表", delegate {
                owner.RefreshAudioDevices();
                ShowNotice("正在刷新系统音频设备列表…");
            }, false, false, "refresh");
            refreshAudioBtn.Name = "AudioRefreshButton";
            refreshAudioBtn.Margin = Sp(0, 0, 8, 0);
            var resetAudioBtn = CreateActionButton(audioBindingScopeKey == null ? "恢复自动识别" : "清除此耳机绑定", delegate {
                string scope = audioBindingScopeKey;
                if (UpdatePreference(delegate(AudioBindings p) {
                    if (String.IsNullOrEmpty(scope)) {
                        p.SpeakerEndpointId = null;
                        p.HeadsetEndpointId = null;
                        p.MicrophoneEndpointId = null;
                    } else if (p.AudioDeviceBindings != null) {
                        p.AudioDeviceBindings.Remove(scope);
                    }
                }, true)) {
                    ShowNotice(String.IsNullOrEmpty(scope) ? "已恢复默认音源自动识别" : "已清除该耳机的独立端点绑定");
                }
            });
            resetAudioBtn.Name = "AudioResetBindingsButton";
            resetAudioBtn.Margin = Padding.Empty;
            audioActBtns.Controls.Add(refreshAudioBtn);
            audioActBtns.Controls.Add(resetAudioBtn);
            audioActBtns.PerformLayout();
            var abSize = audioActBtns.GetPreferredSize(Size.Empty);
            audioActBtns.Size = new Size(Math.Max(S(160), abSize.Width + S(4)), Math.Max(S(ControlCenterTokens.ButtonHeight), abSize.Height));
            var audioActRow = CreateSettingRow("音频设备列表与默认绑定", "插拔声卡或耳机后可刷新列表，或一键清除手动绑定", audioActBtns, true);
            audioActRow.Name = "AudioBindActionsRow";
            audioRows.Add(audioActRow);
            for (int i = audioRows.Count - 1; i >= 0; i--) audioCard.Controls.Add(audioRows[i]);

            // Group 3: Updates & Local API
            var extCard = CreateCard(new Padding(16, 8, 16, 8));
            extCard.Dock = DockStyle.Top;
            var extRows = new List<Control>();

            bool offerCloudMirrors = owner.ShouldOfferUpdateCloudMirrors;
            string updateSub = "当前版本 " + AppRuntime.Version + " · " + owner.UpdateStatus +
                (!String.IsNullOrEmpty(owner.UpdateFailure) ? "（上次失败：" + owner.UpdateFailure + "）" : "") +
                (offerCloudMirrors ? " · 可直接点击「网盘下载」获取" : "");
            var checkUpdateBtn = CreateActionButton(
                owner.UpdateAvailable
                    ? Localization.T("settings.update.view_new_btn", "查看新版本")
                    : Localization.T("settings.update.check_btn", "检查更新"),
                delegate {
                    if (owner.UpdateAvailable) {
                        owner.OpenUpdate();
                    } else {
                        owner.CheckUpdates();
                        ShowNotice(Localization.T("settings.update.checking_notice", "正在检查软件更新…"));
                    }
                }, false, owner.UpdateAvailable);
            checkUpdateBtn.Name = "CheckUpdatesButton";
            Control updateRightCtrl = checkUpdateBtn;
            if (offerCloudMirrors) {
                var updateActions = new FlowLayoutPanel {
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    WrapContents = false,
                    FlowDirection = FlowDirection.LeftToRight,
                    BackColor = Color.Transparent,
                    Margin = Padding.Empty,
                    Padding = Padding.Empty
                };
                Control cloudMirrorBtn = null;
                cloudMirrorBtn = CreateActionButton("网盘下载", delegate {
                    UpdateCloudMirrorMenu.Show(cloudMirrorBtn, delegate(string url) {
                        try {
                            if (openLink != null) openLink(url);
                            else ControlCenterTokens.SafeOpenWebUrl(url);
                        } catch (Exception ex) {
                            SafeDiagnostic.Transition("updates", "cc_cloud_mirror_open_failed:" + ex.GetType().Name);
                            ShowNotice("无法打开网盘链接，请稍后再试。");
                        }
                    }, owner.UpdateCloudMirrorsList, delegate(string code) {
                        UpdateCloudMirrorMenu.CopyExtractCodeSafely(code);
                        ShowNotice("已复制网盘提取码（" + code + "），正在打开网盘…");
                    });
                }, false, false);
                cloudMirrorBtn.Name = "CloudMirrorDownloadButton";
                cloudMirrorBtn.Margin = new Padding(0, 0, S(8), 0);
                checkUpdateBtn.Margin = Padding.Empty;
                updateActions.Controls.Add(cloudMirrorBtn);
                updateActions.Controls.Add(checkUpdateBtn);
                updateRightCtrl = updateActions;
            }
            var updateStatusRow = CreateSettingRow(Localization.T("settings.update.status_title", "软件版本与更新"), updateSub, updateRightCtrl, false);
            updateStatusRow.Name = "SoftwareUpdateStatusRow";
            extRows.Add(updateStatusRow);

            var autoUpdate = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.AutoCheckUpdates };
            autoUpdate.Toggled += delegate { UpdatePreferenceInPlace(delegate(AudioBindings p) { p.AutoCheckUpdates = autoUpdate.Checked; }); };
            extRows.Add(CreateSettingRow(
                Localization.T("settings.update.auto_title", "自动检查更新"),
                Localization.T("settings.update.auto_desc", "定期检查签名版本清单（通过夸克 / 百度 / UC / 迅雷网盘直连下载）"),
                autoUpdate, true));

            var badgeToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.ShowUpdateBadge };
            badgeToggle.Toggled += delegate { UpdatePreferenceInPlace(delegate(AudioBindings p) { p.ShowUpdateBadge = badgeToggle.Checked; }); };
            extRows.Add(CreateSettingRow(Localization.T("settings.update.badge_title", "托盘图标显示更新角标"), null, badgeToggle, true));

            var betaToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.IncludeBetaUpdates };
            betaToggle.Name = "IncludeBetaUpdatesToggle";
            betaToggle.Toggled += delegate { UpdatePreferenceInPlace(delegate(AudioBindings p) { p.IncludeBetaUpdates = betaToggle.Checked; }); };
            var betaRow = CreateSettingRow(
                Localization.T("settings.update.beta_title", "包含测试版更新"),
                Localization.T("settings.update.beta_desc", "接收测试版更新，提前体验新设备支持与新功能"),
                betaToggle, true);
            betaRow.Name = "IncludeBetaUpdatesRow";
            extRows.Add(betaRow);

            string currentInstallDir = owner.CurrentInstallDirectory ?? "";
            bool stableInstall = owner.IsStableInstalled;
            string pendingInstallDir = pref.UpdateInstallDirectory;
            bool hasPendingMigration = stableInstall && !String.IsNullOrWhiteSpace(pendingInstallDir) && !UpdateInstallPaths.IsSameDirectory(pendingInstallDir, currentInstallDir);
            string installSubtitle = hasPendingMigration
                ? ((owner.UseCloudMirrorUpdates ? "下次运行「一键安装自启.bat」将迁移至：" : "下次自动更新迁移至：") + pendingInstallDir + "（当前：" + currentInstallDir + "）")
                : stableInstall
                    ? (owner.UseCloudMirrorUpdates
                        ? "当前：" + currentInstallDir + "（更新请下载网盘完整文件夹并运行「一键安装自启.bat」覆盖）"
                        : "当前：" + currentInstallDir + "（自动更新默认沿用此目录）")
                    : (owner.UseCloudMirrorUpdates
                        ? "当前：" + currentInstallDir + "（绿色模式 · 更新请从网盘下载新版文件夹使用或安装）"
                        : "当前：" + currentInstallDir + "（绿色模式 · 自动更新将打开发布页）");
            var installBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
            var openDirBtn = CreateActionButton(Localization.T("settings.install.open_btn", "打开目录"), delegate {
                try {
                    if (!String.IsNullOrWhiteSpace(currentInstallDir) && Directory.Exists(currentInstallDir)) {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(currentInstallDir) { UseShellExecute = true });
                    } else {
                        ShowNotice("当前安装目录不存在");
                    }
                } catch (Exception) {
                    ShowNotice("无法打开安装目录");
                }
            });
            openDirBtn.Name = "OpenInstallDirectoryButton";
            openDirBtn.Margin = Sp(0, 0, 8, 0);
            installBtns.Controls.Add(openDirBtn);
            if (stableInstall) {
                var changeDirBtn = CreateActionButton(Localization.T("settings.install.change_btn", "更改目录"), delegate {
                    string initial = hasPendingMigration ? pendingInstallDir : currentInstallDir;
                    string chosen = null;
                    if (BrowseInstallDirectory != null) {
                        chosen = BrowseInstallDirectory(initial);
                    } else {
                        using (var browser = new FolderBrowserDialog { Description = "选择下次自动更新的安装目录（请选择空目录或新建独立文件夹）", ShowNewFolderButton = true }) {
                            if (!String.IsNullOrWhiteSpace(initial) && Directory.Exists(initial)) browser.SelectedPath = initial;
                            else if (!String.IsNullOrWhiteSpace(currentInstallDir) && Directory.Exists(currentInstallDir)) browser.SelectedPath = currentInstallDir;
                            if (browser.ShowDialog(this) == DialogResult.OK) chosen = browser.SelectedPath;
                        }
                    }
                    if (String.IsNullOrWhiteSpace(chosen)) return;
                    string normalized, err;
                    if (!owner.TryValidateInstallDirectory(chosen, out normalized, out err)) {
                        ShowNotice(err);
                        return;
                    }
                    bool sameAsCurrent = UpdateInstallPaths.IsSameDirectory(normalized, currentInstallDir);
                    if (UpdatePreference(delegate(AudioBindings p) { p.UpdateInstallDirectory = sameAsCurrent ? null : normalized; })) {
                        ShowNotice(sameAsCurrent
                            ? "已恢复沿用当前安装目录"
                            : ((owner.UseCloudMirrorUpdates ? "已保存，下次运行「一键安装自启.bat」将迁移至：" : "已保存，下次自动更新将迁移至：") + normalized));
                    }
                });
                changeDirBtn.Name = "ChangeInstallDirectoryButton";
                changeDirBtn.Margin = Sp(0, 0, hasPendingMigration ? 8 : 0, 0);
                installBtns.Controls.Add(changeDirBtn);
                if (hasPendingMigration) {
                    var resetDirBtn = CreateActionButton(Localization.T("settings.install.reset_btn", "恢复当前"), delegate {
                        if (UpdatePreference(delegate(AudioBindings p) { p.UpdateInstallDirectory = null; })) {
                            ShowNotice("已取消迁移，将继续沿用当前安装目录");
                        }
                    });
                    resetDirBtn.Name = "ResetInstallDirectoryButton";
                    resetDirBtn.Margin = Padding.Empty;
                    installBtns.Controls.Add(resetDirBtn);
                }
            }
            installBtns.PerformLayout();
            var prefSize = installBtns.GetPreferredSize(Size.Empty);
            installBtns.Size = new Size(Math.Max(S(100), prefSize.Width + S(4)), Math.Max(S(ControlCenterTokens.ButtonHeight), prefSize.Height));
            var installRow = CreateSettingRow(Localization.T("settings.install.title", "安装位置"), installSubtitle, installBtns, true, true);
            installRow.Name = "InstallLocationSettingRow";
            string tipText = hasPendingMigration
                ? "当前安装目录：" + currentInstallDir + "\r\n下次自动更新迁移目标：" + pendingInstallDir
                : "当前安装目录：" + currentInstallDir;
            installTip.SetToolTip(installRow, tipText);
            foreach (Control child in installRow.Controls) {
                if (child is Label) installTip.SetToolTip(child, tipText);
            }
            extRows.Add(installRow);

            var replyToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.CheckFeedbackReplies };
            replyToggle.Toggled += delegate { UpdatePreferenceInPlace(delegate(AudioBindings p) { p.CheckFeedbackReplies = replyToggle.Checked; }); };
            extRows.Add(CreateSettingRow(Localization.T("settings.feedback_replies.title", "自动检查反馈回复"), null, replyToggle, true));

            var apiToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "LocalApiToggle", Checked = pref.LocalApi != null && pref.LocalApi.Enabled };
            apiToggle.Toggled += delegate {
                bool next = apiToggle.Checked;
                if (!UpdatePreference(delegate(AudioBindings p) { p.LocalApi.Enabled = next; })) {
                    RebuildCurrentPage();
                }
            };
            string apiSub = owner.LocalApiRunning
                ? Localization.Format("settings.local_api.running", "运行中 · 127.0.0.1:{0}（仅可查看电量，不可修改设置）", owner.LocalApiPort)
                : !String.IsNullOrEmpty(owner.LocalApiError) ? "启动失败：" + owner.LocalApiError : Localization.T("settings.local_api.desc_off", "默认关闭 · 开启后供 MyDockFinder / Rainmeter / OBS 等读取电量");
            extRows.Add(CreateSettingRow(Localization.T("settings.local_api.title", "本机只读接口"), apiSub, apiToggle, true));

            var companionAudioToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "AllowCompanionAudioControlToggle", Checked = pref.AllowCompanionAudioControl };
            companionAudioToggle.Toggled += delegate {
                bool next = companionAudioToggle.Checked;
                if (UpdatePreference(delegate(AudioBindings p) { p.AllowCompanionAudioControl = next; })) {
                    ShowNotice(next
                        ? Localization.T("settings.companion_audio.on", "已允许伴生摆件调节音量与静音")
                        : Localization.T("settings.companion_audio.off", "已关闭伴生摆件的音量与静音调节"));
                } else {
                    RebuildCurrentPage();
                }
            };
            var companionAudioRow = CreateSettingRow(
                Localization.T("settings.companion_audio.title", "允许伴生摆件调节音量与静音"),
                Localization.T("settings.companion_audio.desc", "默认关闭 · 开启后「声学微控台」可调节音量与静音；其他接口仍仅可查看电量，不可修改设置"),
                companionAudioToggle, true);
            companionAudioRow.Name = "AllowCompanionAudioControlRow";
            extRows.Add(companionAudioRow);

            if (owner.LocalApiRunning) {
                var copyApiPathBtn = CreateActionButton(Localization.T("settings.local_api.copy_path_btn", "复制文件路径"), delegate {
                    CopySettingsTextSafely(owner.LocalApiSessionPath, Localization.T("settings.local_api.path_copied", "已复制接口连接文件的路径（连接凭据保存在该文件中）"));
                });
                copyApiPathBtn.Name = "LocalApiCopySessionPathButton";
                extRows.Add(CreateSettingRow(
                    Localization.T("settings.local_api.info_title", "接口连接信息"),
                    Localization.T("settings.local_api.info_desc", "技术参数：JSON-RPC 2.0 / SSE · 连接文件仅当前 Windows 用户可读；仅可查看电量，不可修改设置"),
                    copyApiPathBtn, true));
            }

            bool skinRunningLink = SkinPluginLauncher.IsRunning();
            var openPluginsBtn = CreateActionButton(Localization.T("settings.plugins_link.open_btn", "前往管理"), delegate {
                SelectPage(ControlCenterPage.DesktopPlugins);
            });
            openPluginsBtn.Name = "SettingsOpenDesktopPluginsButton";
            string pluginsLinkSub = skinRunningLink
                ? Localization.T("settings.plugins_link.desc_running", "运行中 · 24 套昼夜自适应桌面皮肤（14 套免费、10 套典藏）与 4 款桌面摆件，在左侧「桌面插件」中切换")
                : Localization.T("settings.plugins_link.desc", "24 套昼夜自适应桌面皮肤（14 套免费、10 套典藏）与 4 款桌面摆件，在左侧「桌面插件」中管理");
            var pluginsLinkRow = CreateSettingRow(Localization.T("settings.plugins_link.title", "常驻桌面插件（透明皮肤与摆件）"), pluginsLinkSub, openPluginsBtn, true);
            pluginsLinkRow.Name = "SettingsDesktopPluginsLinkRow";
            extRows.Add(pluginsLinkRow);

            var openScenesBtn = CreateActionButton("前往配置", delegate {
                SelectPage(ControlCenterPage.Scenes);
            });
            openScenesBtn.Name = "SettingsOpenScenesButton";
            string scenesLinkSub = (pref.SceneAutomation != null && pref.SceneAutomation.Enabled)
                ? "已启用 · 可在左侧「场景联动」专页管理游戏 / 会议 / 专注自动切换规则"
                : "已独立为左侧「场景联动」专页，支持全屏/进程自动切换音频与 DPI";
            var scenesLinkRow = CreateSettingRow("场景自动联动（游戏 / 会议 / 专注）", scenesLinkSub, openScenesBtn, true);
            scenesLinkRow.Name = "SettingsScenesLinkRow";
            extRows.Add(scenesLinkRow);

            var openStudioBtn = CreateActionButton("前往查看", delegate {
                SelectPage(ControlCenterPage.Studio);
            });
            openStudioBtn.Name = "SettingsOpenStudioButton";
            var studioLinkRow = CreateSettingRow("桌搭海报、续航统计与备份迁移", "在左侧「桌搭与报告」中一键出图、查看续航与耗电统计，或导出备份换机恢复", openStudioBtn, true);
            studioLinkRow.Name = "SettingsStudioLinkRow";
            extRows.Add(studioLinkRow);

            for (int i = extRows.Count - 1; i >= 0; i--) extCard.Controls.Add(extRows[i]);

            var h1 = CreateSectionHeading(Localization.T("settings.section.general", "设备与后台同步"), 2);
            var hTactile = CreateSectionHeading(Localization.T("settings.section.tactile", "视觉动效与操作音效"), 16);
            var hAudio = CreateSectionHeading(Localization.T("settings.section.audio", "音源与麦克风绑定"), 16);
            var h2 = CreateSectionHeading(Localization.T("settings.section.updates_api", "更新与开放接口"), 16);

            // DockStyle.Top stacks bottom-to-top in child order
            root.Controls.Add(extCard);
            root.Controls.Add(h2);
            root.Controls.Add(audioCard);
            root.Controls.Add(hAudio);
            root.Controls.Add(tactileCard);
            root.Controls.Add(hTactile);
            root.Controls.Add(generalCard);
            root.Controls.Add(h1);
            root.Controls.SetChildIndex(extCard, 0);
            root.Controls.SetChildIndex(h2, 1);
            root.Controls.SetChildIndex(audioCard, 2);
            root.Controls.SetChildIndex(hAudio, 3);
            root.Controls.SetChildIndex(tactileCard, 4);
            root.Controls.SetChildIndex(hTactile, 5);
            root.Controls.SetChildIndex(generalCard, 6);
            root.Controls.SetChildIndex(h1, 7);
            return root;
        }

        Control CreateAudioBindingRow(string title, string role, string selectedId, string rowName, string btnName, bool topBorder, string scopeDeviceKey = null) {
            string defaultLabel = String.IsNullOrEmpty(scopeDeviceKey) ? "自动识别（默认）" : "未绑定";
            string currentText = String.IsNullOrEmpty(selectedId)
                ? "当前：" + defaultLabel
                : "当前绑定：" + UiState.EndpointName(owner.Audio, selectedId);
            ControlCenterButton pickBtn = null;
            pickBtn = CreateActionButton("选择设备", delegate {
                ClearPickerMenu();
                var latestPref = String.IsNullOrEmpty(scopeDeviceKey) ? DeviceSettings.Current : DeviceSettings.ForAudioDevice(scopeDeviceKey);
                string latestSelected = latestPref.EndpointFor(role);
                var autoItem = new ToolStripMenuItem(defaultLabel) { Checked = String.IsNullOrEmpty(latestSelected) };
                autoItem.Click += delegate {
                    if (UpdatePreference(delegate(AudioBindings p) {
                        if (String.IsNullOrEmpty(scopeDeviceKey)) p.SetEndpoint(role, null);
                        else p.SetAudioDeviceEndpoint(scopeDeviceKey, role, null);
                    }, true)) {
                        ShowNotice("已将" + title + (String.IsNullOrEmpty(scopeDeviceKey) ? "恢复为自动识别" : "清除独立绑定"));
                    }
                };
                pickerMenu.Items.Add(autoItem);
                pickerMenu.Items.Add(new ToolStripSeparator());
                int flow = role == "microphone" ? 1 : 0;
                int count = 0;
                bool selectedFound = false;
                if (owner.Audio != null && owner.Audio.Devices != null) {
                    foreach (var dev in owner.Audio.Devices) {
                        if (dev == null || dev.Flow != flow) continue;
                        string devId = dev.Id;
                        string label = String.IsNullOrWhiteSpace(dev.Name) ? "未命名设备" : dev.Name;
                        bool isSel = AudioControl.SameId(devId, latestSelected);
                        var item = new ToolStripMenuItem(label.Replace("&", "&&")) { Checked = isSel };
                        item.Click += delegate {
                            if (UpdatePreference(delegate(AudioBindings p) {
                                if (String.IsNullOrEmpty(scopeDeviceKey)) p.SetEndpoint(role, devId);
                                else p.SetAudioDeviceEndpoint(scopeDeviceKey, role, devId);
                            }, true)) {
                                ShowNotice(title + "已绑定至「" + label + "」");
                            }
                        };
                        pickerMenu.Items.Add(item);
                        count++;
                        selectedFound |= isSel;
                    }
                }
                if (count == 0) {
                    pickerMenu.Items.Add(new ToolStripMenuItem("未发现设备，请先点击刷新列表") { Enabled = false });
                }
                if (!String.IsNullOrEmpty(latestSelected) && !selectedFound) {
                    pickerMenu.Items.Add(new ToolStripMenuItem("当前绑定设备未连接") { Enabled = false, Checked = true });
                }
                ThemedDropdownHelper.ShowSharedToggleMenu(pickBtn, pickerMenu, null, "settings_audio_bind_menu");
            });
            pickBtn.Name = btnName;
            var row = CreateSettingRow(title, currentText, pickBtn, topBorder);
            row.Name = rowName;
            return row;
        }

        void BeginHotkeyCapture(string slot, ControlCenterButton btn) {
            if (capturingHotkeySlot == slot) {
                StopHotkeyCapture(true);
                return;
            }
            StopHotkeyCapture(false);
            capturingHotkeySlot = slot;
            capturingHotkeyButton = btn;
            owner.SetAudioHotkeysSuspended(true);
            if (btn != null && !btn.IsDisposed) {
                btn.Text = "按下快捷键…";
                btn.AccessibleName = "按下快捷键，按 Esc 取消";
                btn.Focus();
                btn.Invalidate();
            }
            ShowNotice("请按下全局快捷键组合（如 Ctrl+Alt+S 或 F9；Esc 取消，Backspace 清除）");
        }

        void StopHotkeyCapture(bool restoreUi) {
            string prevSlot = capturingHotkeySlot;
            var prevBtn = capturingHotkeyButton;
            capturingHotkeySlot = null;
            capturingHotkeyButton = null;
            if (prevSlot != null) {
                owner.SetAudioHotkeysSuspended(false);
                if (restoreUi && prevBtn != null && !prevBtn.IsDisposed) {
                    var hk = DeviceSettings.Current.AudioHotkeys ?? new AudioHotkeySettings();
                    string current = hk.ForSlot(prevSlot);
                    prevBtn.Text = String.IsNullOrEmpty(current) ? "未设置" : current;
                    prevBtn.AccessibleName = prevBtn.Text;
                    prevBtn.Invalidate();
                }
                if (deferredDataRefresh && !closing && !IsDisposed) RefreshData();
            }
        }

        internal bool HandleHotkeyCaptureKey(Keys keyData, bool winDown) {
            string slot = capturingHotkeySlot;
            if (slot == null) return false;
            Keys keyCode = keyData & Keys.KeyCode;
            if (keyCode == Keys.Escape) {
                StopHotkeyCapture(true);
                ShowNotice("已取消快捷键录制");
                return true;
            }
            bool noMods = (keyData & (Keys.Control | Keys.Alt | Keys.Shift)) == Keys.None && !winDown;
            if (noMods && (keyCode == Keys.Back || keyCode == Keys.Delete)) {
                StopHotkeyCapture(false);
                SaveAudioHotkey(slot, null);
                return true;
            }
            if (GlobalHotkeySpec.IsModifierOnly(keyCode)) {
                return true;
            }
            ParsedHotkey parsed;
            string err;
            if (!GlobalHotkeySpec.TryFromKeyEvent(keyData, winDown, out parsed, out err)) {
                ShowNotice(err);
                return true;
            }
            var cur = DeviceSettings.Current.AudioHotkeys ?? new AudioHotkeySettings();
            foreach (string other in new[] { "toggle", "speaker", "headset", "mic_mute" }) {
                if (other == slot) continue;
                string existing = cur.ForSlot(other);
                if (!String.IsNullOrEmpty(existing) && String.Equals(existing, parsed.Canonical, StringComparison.OrdinalIgnoreCase)) {
                    ShowNotice("快捷键 " + parsed.Canonical + " 已用于另一项音源切换，请更换组合");
                    return true;
                }
            }
            StopHotkeyCapture(false);
            SaveAudioHotkey(slot, parsed.Canonical);
            return true;
        }

        void SaveAudioHotkey(string slot, string canonical) {
            if (!UpdatePreference(delegate(AudioBindings p) {
                if (p.AudioHotkeys == null) p.AudioHotkeys = new AudioHotkeySettings();
                p.AudioHotkeys.SetSlot(slot, canonical);
            })) {
                RebuildCurrentPage();
                return;
            }
            if (String.IsNullOrEmpty(canonical)) {
                ShowNotice("已清除该项音源切换快捷键");
            } else {
                string regErr = owner.AudioHotkeyError(slot);
                string bindWarn = String.IsNullOrEmpty(regErr) ? owner.AudioHotkeyReadinessWarning(slot) : null;
                ShowNotice(!String.IsNullOrEmpty(regErr)
                    ? "已保存 " + canonical + "，但" + regErr
                    : !String.IsNullOrEmpty(bindWarn)
                        ? "已设置全局快捷键：" + canonical + "（" + bindWarn + "）"
                        : "已设置全局快捷键：" + canonical);
            }
        }

        Control CreateAudioHotkeyRow(string title, string defaultDesc, string slot, string currentKey, string rowName, string btnName, bool topBorder) {
            string regErr = owner.AudioHotkeyError(slot);
            string bindWarn = !String.IsNullOrEmpty(currentKey) && String.IsNullOrEmpty(regErr) ? owner.AudioHotkeyReadinessWarning(slot) : null;
            string subtitle = !String.IsNullOrEmpty(regErr)
                ? "注册失败：" + regErr + " · 点击右侧重新录入"
                : !String.IsNullOrEmpty(bindWarn)
                    ? "当前：" + currentKey + " · 注意：" + bindWarn
                    : !String.IsNullOrEmpty(currentKey)
                        ? defaultDesc + "（当前：" + currentKey + "）"
                        : defaultDesc + " · 点击右侧录入";

            var box = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
            ControlCenterButton captureBtn = null;
            string btnLabel = String.IsNullOrEmpty(currentKey) ? "未设置" : currentKey;
            captureBtn = new ControlCenterButton(btnLabel, palette, dark, subFont, String.IsNullOrEmpty(currentKey) ? ControlCenterButtonVariant.Secondary : ControlCenterButtonVariant.Primary, null, uiScale);
            captureBtn.Name = btnName;
            captureBtn.Width = Math.Max(S(118), captureBtn.Width);
            captureBtn.Margin = new Padding(0, 0, String.IsNullOrEmpty(currentKey) ? 0 : S(6), 0);
            captureBtn.Click += delegate { BeginHotkeyCapture(slot, captureBtn); };
            captureBtn.LostFocus += delegate {
                if (capturingHotkeySlot == slot) StopHotkeyCapture(true);
            };
            box.Controls.Add(captureBtn);

            if (!String.IsNullOrEmpty(currentKey)) {
                var clearBtn = CreateActionButton("清除", delegate {
                    StopHotkeyCapture(false);
                    SaveAudioHotkey(slot, null);
                });
                clearBtn.Name = btnName + "Clear";
                clearBtn.Margin = Padding.Empty;
                box.Controls.Add(clearBtn);
            }
            box.PerformLayout();
            var sz = box.GetPreferredSize(Size.Empty);
            box.Size = new Size(Math.Max(S(120), sz.Width + S(4)), Math.Max(S(ControlCenterTokens.ButtonHeight), sz.Height));

            var row = CreateSettingRow(title, subtitle, box, topBorder);
            row.Name = rowName;
            return row;
        }
    }
}
