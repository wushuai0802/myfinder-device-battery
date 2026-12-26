using System;
using System.Drawing;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // Compact editor dialog for a single Game / Meeting / Focus scene preset rule.
    internal sealed class ScenePresetDialog : ThemedDialog {
        readonly TextBox nameBox;
        readonly CheckBox enabledCheck;
        readonly CheckBox autoTriggerCheck;
        readonly CheckBox fullscreenCheck;
        readonly TextBox processBox;
        readonly ComboBox audioCombo;
        readonly ComboBox dpiCombo;
        readonly CheckBox mutePopupsCheck;
        readonly CheckBox hideOverlaysCheck;
        readonly CheckBox restoreCheck;

        internal ScenePresetRule ResultRule { get; private set; }

        internal ScenePresetDialog(ThemePalette palette, bool dark, ScenePresetRule rule) : base(dark) {
            var src = rule != null ? rule.Clone() : new ScenePresetRule { Id = "scene-custom", Name = Localization.T("scenes.dialog.default_name", "新场景"), Enabled = true };
            Text = Localization.Format("scenes.dialog.title", "编辑场景联动规则 · {0}", src.Name ?? Localization.T("scenes.dialog.fallback_name", "场景"));
            Name = "ScenePresetDialog";
            ClientSize = new Size(512, 424);
            var pal = palette ?? ThemePalette.Current(dark);
            BackColor = pal.WindowBackground;
            Padding = new Padding(20, 16, 20, 16);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;

            HandleCreated += delegate { ThemedTitleBar.Apply(Handle, Theme, BackColor); };

            var root = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 9,
                Padding = Padding.Empty,
                Margin = Padding.Empty,
                BackColor = BackColor
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

            Action<string, Control, int> addRow = delegate(string labelText, Control editor, int row) {
                var lbl = Caption(labelText, false, false);
                lbl.BackColor = BackColor;
                lbl.ForeColor = pal.Foreground;
                lbl.TextAlign = ContentAlignment.MiddleLeft;
                lbl.AutoSize = true;
                lbl.Anchor = AnchorStyles.Left | AnchorStyles.Top;
                lbl.Margin = new Padding(0, 6, 14, 6);
                editor.Dock = DockStyle.Fill;
                editor.Margin = new Padding(0, 4, 0, 6);
                root.Controls.Add(lbl, 0, row);
                root.Controls.Add(editor, 1, row);
                root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            };

            Color inputBg = dark ? pal.Card : SystemColors.Window;
            Color inputFg = pal.Foreground;
            nameBox = new TextBox { Text = src.Name ?? "", MaxLength = 32, BackColor = inputBg, ForeColor = inputFg, BorderStyle = BorderStyle.FixedSingle };
            addRow(Localization.T("scenes.dialog.row_name", "场景名称"), nameBox, 0);

            enabledCheck = new CheckBox { Text = Localization.T("scenes.dialog.enable", "启用此场景预设"), Checked = src.Enabled, AutoSize = true, ForeColor = pal.Foreground, BackColor = BackColor };
            addRow(Localization.T("scenes.dialog.row_state", "状态"), enabledCheck, 1);

            autoTriggerCheck = new CheckBox { Text = Localization.T("scenes.dialog.auto_trigger", "满足条件时自动进入（无需手动点击）"), Checked = src.AutoTrigger, AutoSize = true, ForeColor = pal.Foreground, BackColor = BackColor };
            addRow(Localization.T("scenes.dialog.row_auto", "自动触发"), autoTriggerCheck, 2);

            fullscreenCheck = new CheckBox { Text = Localization.T("scenes.dialog.fullscreen_trigger", "前台进入全屏应用/游戏时触发"), Checked = src.TriggerOnFullscreen, AutoSize = true, ForeColor = pal.Foreground, BackColor = BackColor };
            addRow(Localization.T("scenes.dialog.row_fullscreen", "全屏触发"), fullscreenCheck, 3);

            processBox = new TextBox { Text = src.ProcessNames ?? "", MaxLength = 240, BackColor = inputBg, ForeColor = inputFg, BorderStyle = BorderStyle.FixedSingle };
            addRow(Localization.T("scenes.dialog.row_process", "进程名（逗号分隔）"), processBox, 4);

            audioCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, BackColor = inputBg, ForeColor = inputFg, FlatStyle = dark && !VisualDesign.HighContrast ? FlatStyle.Flat : FlatStyle.Standard };
            audioCombo.Items.AddRange(new object[] {
                Localization.T("scenes.dialog.audio_keep", "不切换音频输出"),
                Localization.T("scenes.dialog.audio_headset", "切换至耳机"),
                Localization.T("scenes.dialog.audio_speaker", "切换至扬声器")
            });
            audioCombo.SelectedIndex = src.TargetAudioOutput == "headset" ? 1 : (src.TargetAudioOutput == "speaker" ? 2 : 0);
            addRow(Localization.T("scenes.dialog.row_audio", "音频输出联动"), audioCombo, 5);

            dpiCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, BackColor = inputBg, ForeColor = inputFg, FlatStyle = dark && !VisualDesign.HighContrast ? FlatStyle.Flat : FlatStyle.Standard };
            dpiCombo.Items.AddRange(new object[] {
                Localization.T("scenes.dialog.dpi_keep", "不切换鼠标 DPI"),
                "400 DPI", "800 DPI", "1200 DPI", "1600 DPI", "3200 DPI"
            });
            int[] dpis = { 0, 400, 800, 1200, 1600, 3200 };
            int dIdx = src.TargetDpi.HasValue ? Array.IndexOf(dpis, src.TargetDpi.Value) : 0;
            dpiCombo.SelectedIndex = dIdx >= 0 ? dIdx : 0;
            addRow(Localization.T("scenes.dialog.row_dpi", "鼠标 DPI 联动"), dpiCombo, 6);

            var flagsWrap = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, BackColor = BackColor, Margin = Padding.Empty };
            mutePopupsCheck = new CheckBox { Text = Localization.T("scenes.dialog.mute_popups", "场景期间低电桌面弹窗免打扰（仍可手机推送）"), Checked = src.MuteBatteryPopups, AutoSize = true, ForeColor = pal.Foreground, BackColor = BackColor };
            hideOverlaysCheck = new CheckBox { Text = Localization.T("scenes.dialog.hide_overlays", "场景期间自动隐藏内置桌面小组件（退出恢复）"), Checked = src.HideDesktopOverlays, AutoSize = true, ForeColor = pal.Foreground, BackColor = BackColor };
            restoreCheck = new CheckBox { Text = Localization.T("scenes.dialog.restore_exit", "退出场景 3 秒后自动还原音频与 DPI"), Checked = src.RestoreOnExit, AutoSize = true, ForeColor = pal.Foreground, BackColor = BackColor };
            flagsWrap.Controls.Add(mutePopupsCheck);
            flagsWrap.Controls.Add(hideOverlaysCheck);
            flagsWrap.Controls.Add(restoreCheck);
            addRow(Localization.T("scenes.dialog.row_options", "行为选项"), flagsWrap, 7);

            var foot = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = BackColor,
                Margin = new Padding(0, 10, 0, 0)
            };
            var okBtn = new ThemedButton(Theme, ThemedButtonKind.Primary) { Text = Localization.T("dialog.save", "保存"), DialogResult = DialogResult.OK, AutoSize = true };
            var cancelBtn = new ThemedButton(Theme) { Text = Localization.T("dialog.cancel", "取消"), DialogResult = DialogResult.Cancel, AutoSize = true };
            okBtn.Click += delegate {
                int selDpi = dpis[Math.Max(0, dpiCombo.SelectedIndex)];
                var next = new ScenePresetRule {
                    Id = src.Id,
                    Name = String.IsNullOrWhiteSpace(nameBox.Text) ? src.Name : nameBox.Text.Trim(),
                    Enabled = enabledCheck.Checked,
                    AutoTrigger = autoTriggerCheck.Checked,
                    TriggerOnFullscreen = fullscreenCheck.Checked,
                    ProcessNames = String.IsNullOrWhiteSpace(processBox.Text) ? null : processBox.Text.Trim(),
                    TargetAudioOutput = audioCombo.SelectedIndex == 1 ? "headset" : (audioCombo.SelectedIndex == 2 ? "speaker" : null),
                    TargetDpi = selDpi > 0 ? (int?)selDpi : null,
                    MuteBatteryPopups = mutePopupsCheck.Checked,
                    HideDesktopOverlays = hideOverlaysCheck.Checked,
                    RestoreOnExit = restoreCheck.Checked
                };
                next.Normalize();
                ResultRule = next;
            };
            foot.Controls.Add(cancelBtn);
            foot.Controls.Add(okBtn);
            root.Controls.Add(foot, 0, 8);
            root.SetColumnSpan(foot, 2);
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            AcceptButton = okBtn;
            CancelButton = cancelBtn;
            ActiveControl = nameBox;
            Controls.Add(root);
            Func<int, int> measureContent = delegate(int width) {
                return root.GetPreferredSize(new Size(Math.Max(220, width), 0)).Height + 6;
            };
            ConfigureLayout(root, foot, measureContent, measureContent);
        }
    }
}
