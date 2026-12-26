using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // Pure validation & step-snapping logic for Contract A inline DPI value editing.
    internal static class InlineDpiEditValidator {
        internal static bool TryValidate(string raw, int minDpi, int maxDpi, int stepDpi, out int snappedValue, out bool wasSnapped, out string error) {
            snappedValue = 0;
            wasSnapped = false;
            error = null;
            int lo = Math.Max(50, Math.Min(20000, minDpi));
            int hi = Math.Max(lo, Math.Min(65535, maxDpi));
            int step = Math.Max(1, Math.Min(1000, stepDpi));
            string trimmed = (raw ?? "").Trim();
            int parsed;
            if (trimmed.Length == 0 || !Int32.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)) {
                error = Localization.Format("dpi.inline.err_int", "请输入有效整数（{0}–{1}）", lo, hi);
                return false;
            }
            if (parsed < lo || parsed > hi) {
                error = Localization.Format("dpi.inline.err_range", "范围：{0}–{1} DPI", lo, hi);
                return false;
            }
            int snapped = parsed;
            if (step > 1) {
                int maxAligned = lo + ((hi - lo) / step) * step;
                snapped = lo + (int)Math.Round((parsed - lo) / (double)step, MidpointRounding.ToEven) * step;
                if (snapped > maxAligned) snapped = maxAligned;
                if (snapped < lo) snapped = lo;
            }
            snappedValue = snapped;
            wasSnapped = snapped != parsed;
            return true;
        }

        static bool IsUnsafeDeviceNameChar(char c) {
            if (Char.IsControl(c)) return true;
            if (c == '\u061C' || c == '\u200E' || c == '\u200F' || c == '\u2028' || c == '\u2029') return true;
            if (c >= '\u202A' && c <= '\u202E') return true;
            if (c >= '\u2066' && c <= '\u2069') return true;
            return false;
        }

        internal static string SanitizeDeviceName(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return "鼠标";
            var sb = new System.Text.StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++) {
                char c = raw[i];
                if (IsUnsafeDeviceNameChar(c)) continue;
                if (Char.IsHighSurrogate(c)) {
                    if (i + 1 < raw.Length && Char.IsLowSurrogate(raw[i + 1])) {
                        sb.Append(c);
                        sb.Append(raw[i + 1]);
                        i++;
                    }
                    continue;
                }
                if (Char.IsLowSurrogate(c)) continue;
                sb.Append(c);
            }
            string cleaned = sb.ToString().Trim();
            return cleaned.Length > 0 ? cleaned : "鼠标";
        }
    }

    // Borderless, theme-aware, high-DPI-scaled inline numeric editor aligned directly over a DPI chip.
    // - Enter commits validated/snapped value; Esc or blur (Deactivate) cancels with zero writes.
    // - Never steals main taskbar focus or crashes when closed/disposed rapidly.
    internal sealed class InlineDpiEditPopup : Form {
        readonly TextBox input;
        readonly Label hint;
        readonly Font inputFont;
        readonly Font hintFont;
        readonly int minDpi, maxDpi, stepDpi;
        readonly ThemePalette palette;
        readonly bool dark;
        readonly Action<int, bool> onCommit;
        readonly Action onCancel;
        bool finished;
        bool fontsDisposed;
        bool inputValid = true;

        static float NormalizeDpiScale(float dpiScale) {
            if (Single.IsNaN(dpiScale) || Single.IsInfinity(dpiScale)) return 1f;
            return Math.Max(1f, Math.Min(4f, dpiScale));
        }

        internal InlineDpiEditPopup(
            Rectangle screenAnchorBounds,
            int initialValue,
            int minDpi,
            int maxDpi,
            int stepDpi,
            bool dark,
            float dpiScale,
            Action<int, bool> onCommit,
            Action onCancel,
            bool topMost = true) {
            this.minDpi = Math.Max(50, Math.Min(20000, minDpi));
            this.maxDpi = Math.Max(this.minDpi, Math.Min(65535, maxDpi));
            this.stepDpi = Math.Max(1, Math.Min(1000, stepDpi));
            this.dark = dark;
            this.palette = ThemePalette.Current(dark);
            this.onCommit = onCommit;
            this.onCancel = onCancel;

            float scale = NormalizeDpiScale(dpiScale);
            int w = Math.Max((int)Math.Round(152 * scale), Math.Min((int)Math.Round(196 * scale), screenAnchorBounds.Width + (int)Math.Round(42 * scale)));
            int h = (int)Math.Round(48 * scale);

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = topMost;
            DoubleBuffered = true;
            BackColor = palette.Card;
            Size = new Size(w, h);
            Name = "InlineDpiEditPopup";
            AccessibleName = Localization.T("dpi.inline.accessible_name", "自定义 DPI 数值输入");

            // Position centered horizontally on the DPI chip and clamped safely inside current screen working area.
            int x = screenAnchorBounds.Left + (screenAnchorBounds.Width - w) / 2;
            int y = screenAnchorBounds.Top + (screenAnchorBounds.Height - h) / 2;
            Screen scr = Screen.FromPoint(new Point(screenAnchorBounds.Left, screenAnchorBounds.Top)) ?? Screen.PrimaryScreen;
            if (scr != null) {
                Rectangle wa = scr.WorkingArea;
                if (x < wa.Left + 4) x = wa.Left + 4;
                if (x + w > wa.Right - 4) x = Math.Max(wa.Left + 4, wa.Right - 4 - w);
                if (y < wa.Top + 4) y = wa.Top + 4;
                if (y + h > wa.Bottom - 4) y = Math.Max(wa.Top + 4, wa.Bottom - 4 - h);
            }
            Location = new Point(x, y);

            int pad = Math.Max(4, (int)Math.Round(6 * scale));
            try {
                inputFont = new Font("Segoe UI", 12.5f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
                hintFont = new Font("Segoe UI", 9.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
                input = new TextBox {
                    Name = "InlineDpiTextBox",
                    BorderStyle = BorderStyle.None,
                    BackColor = palette.RaisedSurface,
                    ForeColor = palette.Foreground,
                    Font = inputFont,
                    TextAlign = HorizontalAlignment.Center,
                    MaxLength = 6,
                    Text = initialValue.ToString(CultureInfo.InvariantCulture),
                    Location = new Point(pad, pad),
                    Width = Math.Max(40, w - pad * 2)
                };
                int gap = Math.Max(2, (int)Math.Round(3 * scale));
                hint = new Label {
                    Name = "InlineDpiHintLabel",
                    BackColor = palette.Card,
                    ForeColor = palette.Muted,
                    Font = hintFont,
                    TextAlign = ContentAlignment.MiddleCenter,
                    AutoEllipsis = true,
                    Text = Localization.Format("dpi.inline.range_hint", "{0}–{1} (Enter 确认)", this.minDpi, this.maxDpi),
                    Location = new Point(pad, input.Bottom + gap),
                    Size = new Size(Math.Max(40, w - pad * 2), Math.Max(12, h - input.Bottom - gap - pad))
                };
                Controls.Add(input);
                Controls.Add(hint);
            } catch {
                if (input != null && input.Parent == null) input.Dispose();
                if (hint != null && hint.Parent == null) hint.Dispose();
                if (!fontsDisposed) {
                    fontsDisposed = true;
                    if (inputFont != null) inputFont.Dispose();
                    if (hintFont != null) hintFont.Dispose();
                }
                throw;
            }

            input.TextChanged += delegate { RefreshValidation(); };
            RefreshValidation();
            input.KeyDown += HandleKeyDown;
            KeyPreview = true;
            Deactivate += delegate { CancelAndClose(); };
            Shown += delegate {
                if (IsDisposed || Disposing || input == null || input.IsDisposed) return;
                try {
                    input.Focus();
                    input.SelectAll();
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("inline_dpi_edit", "focus_err:" + ex.GetType().Name);
                }
            };
        }

        internal string InputText {
            get { return (IsDisposed || Disposing || input == null || input.IsDisposed) ? "" : input.Text; }
            set { if (!IsDisposed && !Disposing && input != null && !input.IsDisposed) input.Text = value ?? ""; }
        }

        internal bool IsInputValid { get { return inputValid; } }

        void RefreshValidation() {
            if (IsDisposed || Disposing || input == null || input.IsDisposed || hint == null || hint.IsDisposed) return;
            int snapped;
            bool wasSnapped;
            string err;
            inputValid = InlineDpiEditValidator.TryValidate(input.Text, minDpi, maxDpi, stepDpi, out snapped, out wasSnapped, out err);
            if (inputValid) {
                hint.ForeColor = palette.Muted;
                hint.Text = wasSnapped
                    ? Localization.Format("dpi.inline.snap_hint", "将对齐至 {0} (Enter)", snapped)
                    : Localization.Format("dpi.inline.range_hint", "{0}–{1} (Enter 确认)", minDpi, maxDpi);
            } else {
                hint.ForeColor = ThemePalette.LevelColor(10, dark);
                hint.Text = err ?? Localization.T("dpi.inline.err_invalid", "数值无效");
            }
            Invalidate();
        }

        void HandleKeyDown(object sender, KeyEventArgs e) {
            if (e.KeyCode == Keys.Escape) {
                e.SuppressKeyPress = true;
                CancelAndClose();
            } else if (e.KeyCode == Keys.Enter) {
                e.SuppressKeyPress = true;
                CommitAndClose();
            }
        }

        internal bool CommitAndClose() {
            if (finished || IsDisposed || Disposing || input == null || input.IsDisposed) return false;
            int snapped;
            bool wasSnapped;
            string err;
            if (!InlineDpiEditValidator.TryValidate(input.Text, minDpi, maxDpi, stepDpi, out snapped, out wasSnapped, out err)) {
                RefreshValidation();
                return false;
            }
            finished = true;
            Action<int, bool> cb = onCommit;
            SafeClose();
            if (cb != null) cb(snapped, wasSnapped);
            return true;
        }

        internal void CancelAndClose() {
            if (finished) return;
            finished = true;
            Action cb = onCancel;
            SafeClose();
            if (cb != null) cb();
        }

        void SafeClose() {
            if (!IsDisposed && !Disposing) {
                try { Close(); } catch (Exception ex) { SafeDiagnostic.Transition("inline_dpi_edit", "close_err:" + ex.GetType().Name); }
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e) {
            Action cb = finished ? null : onCancel;
            finished = true;
            try {
                base.OnFormClosed(e);
            } finally {
                if (cb != null) cb();
            }
        }

        protected override void Dispose(bool disposing) {
            finished = true;
            try {
                base.Dispose(disposing);
            } finally {
                if (disposing && !fontsDisposed) {
                    fontsDisposed = true;
                    if (inputFont != null) inputFont.Dispose();
                    if (hintFont != null) hintFont.Dispose();
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e) {
            base.OnPaint(e);
            if (Width < 2 || Height < 2) return;
            Color borderCol = VisualDesign.HighContrast
                ? SystemColors.Highlight
                : (inputValid ? palette.Accent : ThemePalette.LevelColor(10, dark));
            using (var pen = new Pen(borderCol, 1.5f)) {
                e.Graphics.DrawRectangle(pen, 0.75f, 0.75f, Width - 1.5f, Height - 1.5f);
            }
        }
    }

    // Themed dialog allowing the user to customize 1–6 quick DPI stages per wireless mouse
    // (or reset back to hardware defaults). Validates against editable range/step or onboard fixed stages.
    internal sealed class CustomDpiStagesDialog : ThemedDialog {
        internal readonly TextBox Input;
        internal readonly Label HintLabel;
        internal int[] ResultStages { get; private set; }
        internal bool ResetRequested { get; private set; }
        readonly int minDpi, maxDpi, stepDpi;
        readonly bool canEditValue;
        readonly int[] fixedAllowed;
        readonly ThemedButton saveButton;

        internal CustomDpiStagesDialog(
            string deviceName,
            int[] currentStages,
            int[] hardwareStages,
            bool canEditValue,
            int minDpi,
            int maxDpi,
            int stepDpi) {
            this.minDpi = Math.Max(50, Math.Min(20000, minDpi));
            this.maxDpi = Math.Max(this.minDpi, Math.Min(65535, maxDpi));
            this.stepDpi = Math.Max(1, Math.Min(1000, stepDpi));
            this.canEditValue = canEditValue;
            this.fixedAllowed = canEditValue ? null : hardwareStages;

            Text = "自定义快捷 DPI 档位";
            Name = "CustomDpiStagesDialog";
            ClientSize = new Size(440, 210);

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var card = new ThemedSection(Theme) { Name = "CustomDpiCard", Dock = DockStyle.Fill };
            var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            string safeName = InlineDpiEditValidator.SanitizeDeviceName(deviceName);
            string descText = canEditValue
                ? String.Format("为「{0}」设置 1–6 个快捷 DPI 档位（用逗号或空格分隔，范围 {1}–{2}），留空恢复默认。", safeName, this.minDpi, this.maxDpi)
                : String.Format("从「{0}」板载档位（{1}）中选择 1–6 个展示，留空恢复全部档位。", safeName, hardwareStages != null ? String.Join(" / ", Array.ConvertAll(hardwareStages, delegate(int v) { return v.ToString(CultureInfo.InvariantCulture); })) : "");
            int initialInnerW = Math.Max(120, ClientSize.Width - Padding.Horizontal - card.Padding.Horizontal);
            var descLabel = Caption(descText, false, false, false);
            descLabel.MaximumSize = new Size(initialInnerW, 0);
            descLabel.Margin = new Padding(0, 0, 0, 8);

            string initial = currentStages != null && currentStages.Length > 0
                ? String.Join(", ", Array.ConvertAll(currentStages, delegate(int v) { return v.ToString(CultureInfo.InvariantCulture); }))
                : "";
            Input = new TextBox { Name = "CustomDpiStagesInput", AccessibleName = "自定义 DPI 档位列表", Text = initial, MaxLength = 64 };
            var inputBox = new ThemedTextBox(Theme, Input) { Dock = DockStyle.Top, Margin = new Padding(0, 0, 0, 6) };

            HintLabel = Caption("", false, true, false);
            HintLabel.Name = "CustomDpiStagesHint";
            HintLabel.MaximumSize = new Size(initialInnerW, 0);
            HintLabel.Margin = Padding.Empty;

            content.Controls.Add(descLabel, 0, 0);
            content.Controls.Add(inputBox, 0, 1);
            content.Controls.Add(HintLabel, 0, 2);
            card.Controls.Add(content);

            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Margin = Padding.Empty };
            saveButton = new ThemedButton(Theme, ThemedButtonKind.Primary) { Name = "CustomDpiSaveButton", Text = "保存", AutoSize = true, TabIndex = 3 };
            var resetButton = new ThemedButton(Theme, ThemedButtonKind.Secondary) { Name = "CustomDpiResetButton", Text = "恢复默认", AutoSize = true, TabIndex = 2 };
            var cancelButton = new ThemedButton(Theme, ThemedButtonKind.Secondary) { Name = "CustomDpiCancelButton", Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, TabIndex = 1 };

            saveButton.Click += delegate {
                if (IsDisposed || Disposing || Input == null || Input.IsDisposed) return;
                string trimmed = (Input.Text ?? "").Trim();
                if (trimmed.Length == 0) {
                    ResetRequested = true;
                    ResultStages = null;
                    DialogResult = DialogResult.OK;
                    Close();
                    return;
                }
                if (!this.canEditValue && (this.fixedAllowed == null || this.fixedAllowed.Length == 0)) {
                    RefreshValidation();
                    return;
                }
                int[] parsed;
                bool adjusted;
                string err;
                if (!WirelessLayout.TryParseCustomDpiStages(trimmed, this.minDpi, this.maxDpi, this.stepDpi, this.fixedAllowed, out parsed, out adjusted, out err)) {
                    RefreshValidation();
                    return;
                }
                ResetRequested = false;
                ResultStages = parsed;
                DialogResult = DialogResult.OK;
                Close();
            };
            resetButton.Click += delegate {
                ResetRequested = true;
                ResultStages = null;
                DialogResult = DialogResult.OK;
                Close();
            };

            buttons.Controls.AddRange(new Control[] { saveButton, resetButton, cancelButton });
            layout.Controls.Add(card, 0, 0);
            layout.Controls.Add(buttons, 0, 1);
            Controls.Add(layout);
            AcceptButton = saveButton;
            CancelButton = cancelButton;
            ActiveControl = Input;

            Input.TextChanged += delegate { RefreshValidation(); };
            RefreshValidation();

            ConfigureLayout(layout, buttons, delegate(int width) {
                int innerW = Math.Max(120, width - card.Padding.Horizontal);
                descLabel.MaximumSize = new Size(innerW, 0);
                HintLabel.MaximumSize = new Size(innerW, 0);
                int hDesc = descLabel.GetPreferredSize(new Size(innerW, 0)).Height;
                int hHint = Math.Max(22, HintLabel.GetPreferredSize(new Size(innerW, 0)).Height);
                return card.Padding.Vertical + card.Margin.Vertical + hDesc + inputBox.Height + hHint + 22;
            });
        }

        void RefreshValidation() {
            if (IsDisposed || Disposing || Input == null || Input.IsDisposed || HintLabel == null || HintLabel.IsDisposed) return;
            string trimmed = (Input.Text ?? "").Trim();
            if (trimmed.Length == 0) {
                HintLabel.ForeColor = Theme.Muted;
                HintLabel.Text = "留空保存将恢复设备默认 DPI 档位";
                saveButton.Enabled = true;
                return;
            }
            if (!canEditValue && (fixedAllowed == null || fixedAllowed.Length == 0)) {
                HintLabel.ForeColor = ThemePalette.LevelColor(10, Theme.Dark);
                HintLabel.Text = "当前设备未提供可选板载档位，请留空恢复默认";
                saveButton.Enabled = false;
                return;
            }
            int[] parsed;
            bool adjusted;
            string err;
            if (WirelessLayout.TryParseCustomDpiStages(trimmed, minDpi, maxDpi, stepDpi, fixedAllowed, out parsed, out adjusted, out err)) {
                HintLabel.ForeColor = Theme.Muted;
                string preview = String.Join(" · ", Array.ConvertAll(parsed, delegate(int v) { return v.ToString(CultureInfo.InvariantCulture); }));
                HintLabel.Text = String.Format("将展示 {0} 个档位：{1}{2}", parsed.Length, preview, adjusted ? "（已自动对齐/去重）" : "");
                saveButton.Enabled = true;
            } else {
                HintLabel.ForeColor = ThemePalette.LevelColor(10, Theme.Dark);
                HintLabel.Text = err ?? "格式无效";
                saveButton.Enabled = false;
            }
        }
    }
}
