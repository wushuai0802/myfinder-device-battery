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
        internal static string SafeWavDisplayName(string rawPath) {
            if (String.IsNullOrWhiteSpace(rawPath)) return null;
            string trimmed = rawPath.Trim();
            if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
            try {
                string fileName = Path.GetFileName(trimmed);
                if (String.IsNullOrWhiteSpace(fileName)) return null;
                var sb = new StringBuilder(fileName.Length);
                for (int i = 0; i < fileName.Length; i++) {
                    char c = fileName[i];
                    if (Char.IsControl(c) || DeviceSettings.IsBidiChar(c)) continue;
                    sb.Append(c);
                }
                string cleaned = sb.ToString().Trim();
                return cleaned.Length == 0 ? null : cleaned;
            } catch (ArgumentException) {
                return null;
            }
        }

        // ==================== PAGE 4: REMINDERS ====================
        Control BuildRemindersPage() {
            var root = CreatePageRoot(
                Localization.T("alerts.title", "提醒"),
                Localization.T("alerts.subtitle", "配置低电量、严重低电量、开始充电与充满电系统通知，以及全局默认阈值（单设备可在设备页单独覆盖或静音）"));
            var pref = DeviceSettings.Current;
            var card = CreateCard(new Padding(16, 8, 16, 8));
            card.Dock = DockStyle.Top;

            int threshIdx = pref.WarningThreshold == 10 ? 0 : pref.WarningThreshold == 15 ? 1 : pref.WarningThreshold == 30 ? 3 : pref.WarningThreshold == 40 ? 4 : 2;
            var threshSeg = CreateSegmentedChoices(new[] { "10%", "15%", "20%", "30%", "40%" }, threshIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.WarningThreshold = idx == 0 ? 10 : idx == 1 ? 15 : idx == 3 ? 30 : idx == 4 ? 40 : 20; });
            });
            threshSeg.Name = "WarningThresholdSegments";
            var row2 = CreateSettingRow(
                Localization.T("alerts.low_threshold.title", "低电量阈值"),
                Localization.T("alerts.low_threshold.desc", "所有无线外设共用此低电量提醒与警示色门槛"),
                threshSeg, true);

            int critIdx = pref.CriticalThreshold == 5 ? 0 : pref.CriticalThreshold == 15 ? 2 : 1;
            var critThreshSeg = CreateSegmentedChoices(new[] { "5%", "10%", "15%" }, critIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.CriticalThreshold = idx == 0 ? 5 : idx == 1 ? 10 : 15; });
            });
            critThreshSeg.Name = "CriticalThresholdSegments";
            var rowCritThresh = CreateSettingRow(
                Localization.T("alerts.critical_threshold.title", "严重低电量阈值"),
                Localization.T("alerts.critical_threshold.desc", "低于常规低电量阈值，用于触发二次高优先级红色告警"),
                critThreshSeg, true);

            var critToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "CriticalBatteryNotifyToggle", Checked = pref.CriticalBatteryNotifications };
            var rowCritToggle = CreateSettingRow(
                Localization.T("alerts.critical.title", "严重低电量告警"),
                Localization.T("alerts.critical.desc", "电量跌至严重阈值时额外弹出红色紧急通知"),
                critToggle, true);

            Action<Control, bool> setRowDim = delegate(Control row, bool enabled) {
                Color dimCol = enabled ? palette.Foreground : ThemePalette.Blend(palette.Card, secondary, dark ? 140 : 125);
                Color dimSub = enabled ? secondary : ThemePalette.Blend(palette.Card, secondary, dark ? 105 : 95);
                int idxLbl = 0;
                foreach (Control child in row.Controls) {
                    var l = child as Label;
                    if (l != null) { l.ForeColor = idxLbl == 0 ? dimCol : dimSub; idxLbl++; }
                }
            };
            Action<bool, bool> applyThresholdDependency = delegate(bool lowEnabled, bool critEnabled) {
                threshSeg.Enabled = lowEnabled;
                setRowDim(row2, lowEnabled);
                critToggle.Enabled = lowEnabled;
                setRowDim(rowCritToggle, lowEnabled);
                bool critActive = lowEnabled && critEnabled;
                critThreshSeg.Enabled = critActive;
                setRowDim(rowCritThresh, critActive);
            };

            critToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.CriticalBatteryNotifications = critToggle.Checked; }, delegate {
                    applyThresholdDependency(DeviceSettings.Current.LowBatteryNotifications, critToggle.Checked);
                });
            };

            var lowToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "LowBatteryNotifyToggle", Checked = pref.LowBatteryNotifications };
            lowToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.LowBatteryNotifications = lowToggle.Checked; }, delegate {
                    applyThresholdDependency(lowToggle.Checked, critToggle.Checked);
                });
            };
            var row1 = CreateSettingRow(
                Localization.T("alerts.low.title", "低电量提醒"),
                Localization.T("alerts.low.desc", "任意外设电量低于阈值时弹出一次系统通知"),
                lowToggle, false);
            applyThresholdDependency(pref.LowBatteryNotifications, pref.CriticalBatteryNotifications);

            var fullToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "FullChargeNotifyToggle", Checked = pref.FullChargeNotifications };
            fullToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.FullChargeNotifications = fullToggle.Checked; });
            };
            var row3 = CreateSettingRow(
                Localization.T("alerts.full.title", "充满电提醒"),
                Localization.T("alerts.full.desc", "外设充电达到 100% 时弹出一次系统通知，方便及时拔线"),
                fullToggle, true);

            var chargeToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "ChargingNotifyToggle", Checked = pref.ChargingNotifications };
            chargeToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.ChargingNotifications = chargeToggle.Checked; });
            };
            var row4 = CreateSettingRow(
                Localization.T("alerts.charging.title", "开始充电提醒"),
                Localization.T("alerts.charging.desc", "外设接入充电时弹出一次轻提示通知"),
                chargeToggle, true);

            int curGuard = AudioBindings.NormalizeChargeGuardTargetPercent(pref.ChargeGuardTargetPercent);
            int guardIdx = curGuard == 80 ? 1 : (curGuard == 85 ? 2 : (curGuard == 90 ? 3 : 0));
            var guardSeg = CreateSegmentedChoices(new[] { "关闭", "80%", "85%", "90%" }, guardIdx, delegate(int idx) {
                int target = idx == 1 ? 80 : (idx == 2 ? 85 : (idx == 3 ? 90 : 0));
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.ChargeGuardTargetPercent = target; }, delegate {
                    ShowNotice(target > 0 ? ("已开启护电池提醒：充至 " + target + "% 时提醒拔线") : "已关闭护电池目标电量提醒");
                });
            });
            guardSeg.Name = "ChargeGuardSegments";
            var rowGuard = CreateSettingRow(
                "护电池充电目标提醒",
                "充电至 80% / 85% / 90% 时提醒及时拔线，减缓锂电池长期满充老化（支持 Webhook 推送）",
                guardSeg, true);
            rowGuard.Name = "ChargeGuardSettingRow";

            card.Controls.Add(rowGuard);
            card.Controls.Add(row4);
            card.Controls.Add(row3);
            card.Controls.Add(rowCritThresh);
            card.Controls.Add(rowCritToggle);
            card.Controls.Add(row2);
            card.Controls.Add(row1);

            // Low-battery sound alert card (Wave A3)
            var soundCfg = pref.LowBatterySoundAlert ?? new LowBatterySoundAlertSettings();
            var soundCard = CreateCard(new Padding(16, 8, 16, 8));
            soundCard.Name = "LowBatterySoundCard";
            soundCard.Dock = DockStyle.Top;
            var soundToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "LowBatterySoundToggle", Checked = soundCfg.Enabled };
            soundToggle.Toggled += delegate {
                bool next = soundToggle.Checked;
                if (!UpdatePreference(delegate(AudioBindings p) { p.LowBatterySoundAlert.Enabled = next; })) {
                    soundToggle.Checked = !next;
                }
            };
            var sRow1 = CreateSettingRow(
                Localization.T("alerts.sound.title", "低电量提示音"),
                Localization.T("alerts.sound.desc", "电量低于「低电量」或「严重低电」阈值时播放提示音（阈值可在本页调整，充电中不触发）"),
                soundToggle, false);
            int sModeIdx = LowBatterySoundAlertSettings.NormalizeMode(soundCfg.Mode) == "custom_wav" ? 1 : 0;
            int committedSoundModeIdx = sModeIdx;
            ControlCenterSegments sModeSeg = null;
            sModeSeg = (ControlCenterSegments)CreateSegmentedChoices(new[] { "系统默认音", "自选 .wav" }, sModeIdx, delegate(int idx) {
                if (UpdatePreference(delegate(AudioBindings p) { p.LowBatterySoundAlert.Mode = idx == 1 ? "custom_wav" : "system"; })) {
                    committedSoundModeIdx = idx;
                } else if (sModeSeg != null && !sModeSeg.IsDisposed) {
                    sModeSeg.SetSelectedIndex(committedSoundModeIdx);
                }
            });
            sModeSeg.Name = "LowBatterySoundModeSegments";
            var sRow2 = CreateSettingRow("提示音来源", "使用 Windows 默认提示音或选择自定义 .wav 音频文件", sModeSeg, true);

            var wavWrap = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty };
            var pickWavBtn = CreateActionButton("选择 .wav", delegate {
                using (var dlg = new OpenFileDialog { Title = "选择低电量提示音 (.wav)", Filter = "WAV 音频 (*.wav)|*.wav", CheckFileExists = true, Multiselect = false }) {
                    if (dlg.ShowDialog(this) == DialogResult.OK) {
                        if (!LowBatterySoundEngine.IsValidWavFile(dlg.FileName)) {
                            ShowNotice("所选文件不是有效的 WAV 音频（需标准 RIFF/WAVE 且不超过 4 MB）");
                            return;
                        }
                        if (UpdatePreference(delegate(AudioBindings p) {
                            p.LowBatterySoundAlert.Mode = "custom_wav";
                            p.LowBatterySoundAlert.CustomWavPath = dlg.FileName;
                        })) {
                            string chosenName = SafeWavDisplayName(dlg.FileName) ?? "custom.wav";
                            ShowNotice("已选择自定义低电提示音：" + chosenName);
                        }
                    }
                }
            });
            var testSoundBtn = CreateActionButton("试听", delegate {
                if (owner.TestLowBatterySound(DeviceSettings.Current.LowBatterySoundAlert)) ShowNotice("已试听低电量提示音");
                else ShowNotice("播放提示音失败，请检查音频文件或系统音量");
            });
            testSoundBtn.Name = "TestLowBatterySoundButton";
            wavWrap.Controls.Add(pickWavBtn);
            wavWrap.Controls.Add(testSoundBtn);
            string wavName = SafeWavDisplayName(soundCfg.CustomWavPath);
            string wavDesc = wavName != null ? ("当前文件：" + wavName) : "未选择自定义文件（自动使用系统默认提示音）";
            var sRow3 = CreateSettingRow("音频文件与试听", wavDesc, wavWrap, true);

            int trigIdx = soundCfg.TriggerAtWarning && soundCfg.TriggerAtCritical ? 0 : (soundCfg.TriggerAtCritical ? 1 : 2);
            var sTrigSeg = CreateSegmentedChoices(new[] { "两者", "严重低电", "低电量" }, trigIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) {
                    p.LowBatterySoundAlert.TriggerAtWarning = idx == 0 || idx == 2;
                    p.LowBatterySoundAlert.TriggerAtCritical = idx == 0 || idx == 1;
                });
            });
            var sRow4 = CreateSettingRow("触发级别", "选择在常规低电量或严重低电量告警时发声", sTrigSeg, true);
            soundCard.Controls.Add(sRow4);
            soundCard.Controls.Add(sRow3);
            soundCard.Controls.Add(sRow2);
            soundCard.Controls.Add(sRow1);

            // XInput gamepad low-battery vibration card (Wave A3)
            var vibeCfg = pref.GamepadVibrationAlert ?? new GamepadVibrationAlertSettings();
            var vibeCard = CreateCard(new Padding(16, 8, 16, 8));
            vibeCard.Name = "GamepadVibrationCard";
            vibeCard.Dock = DockStyle.Top;
            var vibeToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "GamepadVibrateToggle", Checked = vibeCfg.Enabled };
            vibeToggle.Toggled += delegate {
                bool next = vibeToggle.Checked;
                if (!UpdatePreference(delegate(AudioBindings p) { p.GamepadVibrationAlert.Enabled = next; })) {
                    vibeToggle.Checked = !next;
                }
            };
            var vRow1 = CreateSettingRow("手柄低电量震动提醒（XInput）", "默认关闭；手柄触发低电告警时通过 XInputSetState 脉冲震动提示（充电中不触发）", vibeToggle, false);

            int[] pulseOpts = { 1, 2, 3, 4, 5 };
            int pulseIdx = Math.Max(0, Array.IndexOf(pulseOpts, vibeCfg.PulseCount));
            var vPulseSeg = CreateSegmentedChoices(new[] { "1 次", "2 次", "3 次", "4 次", "5 次" }, pulseIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.GamepadVibrationAlert.PulseCount = pulseOpts[idx]; });
            });
            var vRow2 = CreateSettingRow("震动次数", "单次低电提醒连续脉冲震动的次数", vPulseSeg, true);

            int[] intOpts = { 30, 60, 85, 100 };
            int intIdx = 1;
            int bestIntDiff = 999;
            for (int ii = 0; ii < intOpts.Length; ii++) {
                int d = Math.Abs(intOpts[ii] - vibeCfg.IntensityPercent);
                if (d < bestIntDiff) { bestIntDiff = d; intIdx = ii; }
            }
            var vIntSeg = CreateSegmentedChoices(new[] { "30%", "60%", "85%", "100%" }, intIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.GamepadVibrationAlert.IntensityPercent = intOpts[idx]; });
            });
            var vRow3 = CreateSettingRow("震动强度", "数值越大震动越强", vIntSeg, true);

            int[] durOpts = { 150, 250, 400, 600 };
            int durIdx = 1;
            int bestDurDiff = 999;
            for (int di = 0; di < durOpts.Length; di++) {
                int d = Math.Abs(durOpts[di] - vibeCfg.DurationMs);
                if (d < bestDurDiff) { bestDurDiff = d; durIdx = di; }
            }
            var vDurSeg = CreateSegmentedChoices(new[] { "150ms", "250ms", "400ms", "600ms" }, durIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.GamepadVibrationAlert.DurationMs = durOpts[idx]; });
            });
            var vRow4 = CreateSettingRow("单次脉冲时长", "每次震动持续毫秒数", vDurSeg, true);

            var testVibeBtn = CreateActionButton("测试震动", delegate {
                owner.TestGamepadVibration(DeviceSettings.Current.GamepadVibrationAlert);
                ShowNotice("已向已连接的 XInput 手柄发送测试震动");
            });
            testVibeBtn.Name = "TestGamepadVibrateButton";
            var vRow5 = CreateSettingRow("实机测试", "立即按当前次数、强度与时长脉冲震动已连接手柄", testVibeBtn, true);

            vibeCard.Controls.Add(vRow5);
            vibeCard.Controls.Add(vRow4);
            vibeCard.Controls.Add(vRow3);
            vibeCard.Controls.Add(vRow2);
            vibeCard.Controls.Add(vRow1);

            // Generic HTTPS Webhook push alert card (Bark / ServerChan / PushPlus / Feishu / DingTalk / WeCom / Telegram / Custom)
            var whCfg = pref.WebhookAlert ?? new WebhookAlertSettings();
            var whCard = CreateCard(new Padding(16, 8, 16, 8));
            whCard.Name = "WebhookNotifyCard";
            whCard.Dock = DockStyle.Top;
            var whToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "WebhookAlertToggle", Checked = whCfg.Enabled };
            whToggle.Toggled += delegate {
                bool next = whToggle.Checked;
                if (next && String.IsNullOrWhiteSpace((DeviceSettings.Current.WebhookAlert ?? new WebhookAlertSettings()).Url)) {
                    whToggle.Checked = false;
                    ShowNotice("请先点击「配置地址」填入公网 HTTPS Webhook URL");
                    return;
                }
                if (!UpdatePreference(delegate(AudioBindings p) { p.WebhookAlert.Enabled = next; })) {
                    whToggle.Checked = !next;
                } else {
                    ShowNotice(next ? "已开启 Webhook 手机推送提醒" : "已关闭 Webhook 推送提醒");
                }
            };
            var whRow1 = CreateSettingRow(
                "手机推送提醒（Webhook）",
                "全本地直连 HTTPS 推送（不经任何第三方中转），支持 Bark / Server酱 / 飞书 / 钉钉 / 企业微信 / Telegram 等",
                whToggle, false);

            ControlCenterButton whTplBtn = null;
            whTplBtn = CreateActionButton(WebhookAlertSettings.LabelForTemplate(whCfg.Template) + " ▾", delegate {
                var menu = new ContextMenuStrip();
                string curTpl = WebhookAlertSettings.NormalizeTemplate((DeviceSettings.Current.WebhookAlert ?? new WebhookAlertSettings()).Template);
                for (int ti = 0; ti < WebhookAlertSettings.AllTemplates.Length; ti++) {
                    string tplId = WebhookAlertSettings.AllTemplates[ti];
                    string tplLabel = WebhookAlertSettings.LabelForTemplate(tplId);
                    var mi = new ToolStripMenuItem(tplLabel) { Checked = String.Equals(curTpl, tplId, StringComparison.OrdinalIgnoreCase) };
                    mi.Click += delegate {
                        if (UpdatePreference(delegate(AudioBindings p) { p.WebhookAlert.Template = tplId; })) {
                            ShowNotice("已切换 Webhook 模板为：" + tplLabel);
                        }
                    };
                    menu.Items.Add(mi);
                }
                ThemedContextMenu.Apply(menu);
                ThemedDropdownHelper.ShowToggleMenu(this, whTplBtn, menu, "wh_menu");
            });
            whTplBtn.Name = "WebhookTemplateButton";
            var whRow2 = CreateSettingRow("推送平台模板", "自动匹配对应平台的 JSON 请求体格式", whTplBtn, true);

            var whUrlActions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty };
            var configUrlBtn = CreateActionButton("配置地址", delegate {
                OpenWebhookUrlDialog();
            });
            configUrlBtn.Name = "WebhookConfigureUrlButton";
            configUrlBtn.Margin = Sp(0, 0, 6, 0);
            var testWhBtn = CreateActionButton("发送测试推送", delegate {
                var latest = (DeviceSettings.Current.WebhookAlert ?? new WebhookAlertSettings()).Clone();
                Uri parsed;
                string vErr;
                if (!WebhookNotifier.TryValidateWebhookUrl(latest.Url, out parsed, out vErr)) {
                    ShowNotice(vErr);
                    return;
                }
                ShowNotice("正在发送 Webhook 测试推送…");
                owner.TestWebhookAlert(latest, delegate(bool ok, string detail) {
                    if (IsDisposed || Disposing || !IsHandleCreated) return;
                    try {
                        BeginInvoke((MethodInvoker)delegate {
                            if (!IsDisposed && !closing) ShowNotice(ok ? ("Webhook 测试成功：" + detail) : ("Webhook 测试失败：" + detail));
                        });
                    } catch (Exception ex) {
                        SafeDiagnostic.Transition("webhook_ui", "invoke:" + ex.GetType().Name);
                    }
                });
            });
            testWhBtn.Name = "WebhookTestButton";
            testWhBtn.Margin = Padding.Empty;
            whUrlActions.Controls.Add(configUrlBtn);
            whUrlActions.Controls.Add(testWhBtn);
            var whRow3 = CreateSettingRow("接口地址与测试", "当前地址（已脱敏）：" + WebhookNotifier.MaskUrlForDisplay(whCfg.Url), whUrlActions, true);

            int evIdx = (whCfg.NotifyLow && whCfg.NotifyFullCharge) ? 0 : (whCfg.NotifyFullCharge ? 1 : 2);
            var whEvSeg = CreateSegmentedChoices(new[] { "低电 + 充满", "仅充满 100%", "仅低电/严重" }, evIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) {
                    p.WebhookAlert.NotifyCritical = true;
                    p.WebhookAlert.NotifyLow = idx == 0 || idx == 2;
                    p.WebhookAlert.NotifyFullCharge = idx == 0 || idx == 1;
                });
            });
            var whRow4 = CreateSettingRow("触发事件", "选择需要推送至手机的外设电量事件", whEvSeg, true);

            whCard.Controls.Add(whRow4);
            whCard.Controls.Add(whRow3);
            whCard.Controls.Add(whRow2);
            whCard.Controls.Add(whRow1);

            root.Controls.Add(whCard);
            root.Controls.SetChildIndex(whCard, 0);
            var spWh = CreateSpacer(12);
            root.Controls.Add(spWh);
            root.Controls.SetChildIndex(spWh, 0);
            root.Controls.Add(vibeCard);
            root.Controls.SetChildIndex(vibeCard, 0);
            var spVibe = CreateSpacer(12);
            root.Controls.Add(spVibe);
            root.Controls.SetChildIndex(spVibe, 0);
            root.Controls.Add(soundCard);
            root.Controls.SetChildIndex(soundCard, 0);
            var spSound = CreateSpacer(12);
            root.Controls.Add(spSound);
            root.Controls.SetChildIndex(spSound, 0);
            root.Controls.Add(card);
            root.Controls.SetChildIndex(card, 0);
            return root;
        }

        void OpenWebhookUrlDialog() {
            var cur = DeviceSettings.Current.WebhookAlert ?? new WebhookAlertSettings();
            using (var dlg = new ThemedDialog(dark)) {
                dlg.Text = "配置 HTTPS Webhook 地址";
                dlg.ClientSize = new Size(490, 176);
                dlg.BackColor = palette.WindowBackground;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.Padding = new Padding(18, 14, 18, 14);
                dlg.HandleCreated += delegate { ThemedTitleBar.Apply(dlg.Handle, dlg.Theme, palette.WindowBackground); };

                var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = Padding.Empty, Margin = Padding.Empty, BackColor = palette.WindowBackground };
                layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

                var descLbl = dlg.Caption(Localization.T("reminders.webhook.url_prompt", "请输入公网 https:// Webhook 地址（仅保存在本机配置中，绝不上传）"), false, true);
                descLbl.ForeColor = palette.Foreground;
                descLbl.BackColor = palette.WindowBackground;
                descLbl.Margin = new Padding(0, 0, 0, 8);
                layout.Controls.Add(descLbl, 0, 0);

                var box = new TextBox {
                    Text = cur.Url ?? "",
                    Font = dlg.Font,
                    MaxLength = 512,
                    Dock = DockStyle.Top,
                    BackColor = dark ? palette.Card : SystemColors.Window,
                    ForeColor = palette.Foreground,
                    BorderStyle = BorderStyle.FixedSingle
                };
                layout.Controls.Add(box, 0, 1);

                var foot = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, WrapContents = false, BackColor = palette.WindowBackground, Margin = new Padding(0, 12, 0, 0) };
                var saveBtn = new ThemedButton(dlg.Theme, ThemedButtonKind.Primary) { Text = Localization.T("dialog.save", "保存"), DialogResult = DialogResult.OK, AutoSize = true };
                var clearBtn = new ThemedButton(dlg.Theme) { Text = Localization.T("reminders.webhook.clear_btn", "清空地址"), AutoSize = true };
                var cancelBtn = new ThemedButton(dlg.Theme) { Text = Localization.T("dialog.cancel", "取消"), DialogResult = DialogResult.Cancel, AutoSize = true };
                clearBtn.Click += delegate { box.Text = ""; };
                saveBtn.Click += delegate {
                    string raw = (box.Text ?? "").Trim();
                    if (raw.Length > 0) {
                        Uri u;
                        string err;
                        if (!WebhookNotifier.TryValidateWebhookUrl(raw, out u, out err)) {
                            ThemedMessage.Show(dlg, Localization.T("reminders.webhook.invalid_title", "地址校验未通过"), err, MessageBoxButtons.OK);
                            dlg.DialogResult = DialogResult.None;
                        }
                    }
                };
                foot.Controls.Add(cancelBtn);
                foot.Controls.Add(saveBtn);
                foot.Controls.Add(clearBtn);
                layout.Controls.Add(foot, 0, 2);
                dlg.AcceptButton = saveBtn;
                dlg.CancelButton = cancelBtn;
                dlg.ActiveControl = box;
                dlg.Controls.Add(layout);
                Func<int, int> measureH = delegate(int width) {
                    int safeW = Math.Max(200, width);
                    descLbl.MaximumSize = new Size(safeW, 0);
                    return descLbl.GetPreferredSize(new Size(safeW, 0)).Height + descLbl.Margin.Vertical + box.PreferredHeight + box.Margin.Vertical + 8;
                };
                dlg.ConfigureLayout(layout, foot, measureH, measureH);

                if (dlg.ShowDialog(this) == DialogResult.OK) {
                    string raw = (box.Text ?? "").Trim();
                    if (UpdatePreference(delegate(AudioBindings p) {
                        p.WebhookAlert.Url = raw.Length == 0 ? null : raw;
                        if (raw.Length == 0) p.WebhookAlert.Enabled = false;
                    })) {
                        ShowNotice(raw.Length == 0 ? "已清空 Webhook 地址并关闭推送" : "Webhook 地址已安全保存");
                    }
                }
            }
        }

    }
}
