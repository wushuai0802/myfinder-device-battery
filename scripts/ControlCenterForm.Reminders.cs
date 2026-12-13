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
                Localization.T("alerts.sound.desc", "电量低于 20% / 10% 阈值时播放提示音（+5% 回差防刷屏，充电中不触发）"),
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
            var sTrigSeg = CreateSegmentedChoices(new[] { "20% 与 10%", "仅 10% 严重", "仅 20% 常规" }, trigIdx, delegate(int idx) {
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
            var vRow3 = CreateSettingRow("震动强度", "马达输出百分比（10%–100%）", vIntSeg, true);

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

    }
}
