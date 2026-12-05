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
                error = "请输入有效整数（" + lo + "–" + hi + "）";
                return false;
            }
            if (parsed < lo || parsed > hi) {
                error = "范围：" + lo + "–" + hi + " DPI";
                return false;
            }
            int snapped = parsed;
            if (step > 1) {
                snapped = lo + (int)Math.Round((parsed - lo) / (double)step) * step;
                snapped = Math.Max(lo, Math.Min(hi, snapped));
            }
            snappedValue = snapped;
            wasSnapped = snapped != parsed;
            return true;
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
        bool inputValid = true;

        internal InlineDpiEditPopup(
            Rectangle screenAnchorBounds,
            int initialValue,
            int minDpi,
            int maxDpi,
            int stepDpi,
            bool dark,
            float dpiScale,
            Action<int, bool> onCommit,
            Action onCancel) {
            this.minDpi = Math.Max(50, Math.Min(20000, minDpi));
            this.maxDpi = Math.Max(this.minDpi, Math.Min(65535, maxDpi));
            this.stepDpi = Math.Max(1, Math.Min(1000, stepDpi));
            this.dark = dark;
            this.palette = ThemePalette.Current(dark);
            this.onCommit = onCommit;
            this.onCancel = onCancel;

            float scale = Math.Max(1f, dpiScale);
            int w = Math.Max((int)Math.Round(124 * scale), Math.Min((int)Math.Round(180 * scale), screenAnchorBounds.Width + (int)Math.Round(42 * scale)));
            int h = (int)Math.Round(48 * scale);

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = palette.Card;
            Size = new Size(w, h);
            Name = "InlineDpiEditPopup";
            AccessibleName = "自定义 DPI 数值输入";

            // Position centered horizontally on the DPI chip and clamped safely inside current screen working area.
            int x = screenAnchorBounds.Left + (screenAnchorBounds.Width - w) / 2;
            int y = screenAnchorBounds.Top + (screenAnchorBounds.Height - h) / 2;
            Screen scr = Screen.FromPoint(new Point(screenAnchorBounds.Left, screenAnchorBounds.Top));
            if (scr != null) {
                Rectangle wa = scr.WorkingArea;
                if (x < wa.Left + 4) x = wa.Left + 4;
                if (x + w > wa.Right - 4) x = Math.Max(wa.Left + 4, wa.Right - 4 - w);
                if (y < wa.Top + 4) y = wa.Top + 4;
                if (y + h > wa.Bottom - 4) y = Math.Max(wa.Top + 4, wa.Bottom - 4 - h);
            }
            Location = new Point(x, y);

            int pad = Math.Max(4, (int)Math.Round(6 * scale));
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
            hint = new Label {
                Name = "InlineDpiHintLabel",
                BackColor = palette.Card,
                ForeColor = palette.Muted,
                Font = hintFont,
                TextAlign = ContentAlignment.MiddleCenter,
                AutoEllipsis = true,
                Text = this.minDpi + "–" + this.maxDpi + " (Enter 确认)",
                Location = new Point(pad, input.Bottom + Math.Max(2, (int)Math.Round(3 * scale))),
                Size = new Size(Math.Max(40, w - pad * 2), Math.Max(14, h - input.Bottom - pad))
            };
            Controls.Add(input);
            Controls.Add(hint);

            input.TextChanged += delegate { RefreshValidation(); };
            input.KeyDown += HandleKeyDown;
            KeyPreview = true;
            Deactivate += delegate { CancelAndClose(); };
            Shown += delegate {
                try {
                    input.Focus();
                    input.SelectAll();
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("inline_dpi_edit", "focus_err:" + ex.GetType().Name);
                }
            };
        }

        internal string InputText {
            get { return input.Text; }
            set { input.Text = value ?? ""; }
        }

        internal bool IsInputValid { get { return inputValid; } }

        void RefreshValidation() {
            int snapped;
            bool wasSnapped;
            string err;
            inputValid = InlineDpiEditValidator.TryValidate(input.Text, minDpi, maxDpi, stepDpi, out snapped, out wasSnapped, out err);
            if (inputValid) {
                hint.ForeColor = palette.Muted;
                hint.Text = wasSnapped ? ("将对齐至 " + snapped + " (Enter)") : (minDpi + "–" + maxDpi + " (Enter 确认)");
            } else {
                hint.ForeColor = ThemePalette.LevelColor(10, dark);
                hint.Text = err ?? "数值无效";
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
            if (finished) return false;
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

        protected override void Dispose(bool disposing) {
            if (disposing) {
                inputFont.Dispose();
                hintFont.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e) {
            base.OnPaint(e);
            Color borderCol = VisualDesign.HighContrast
                ? SystemColors.Highlight
                : (inputValid ? palette.Accent : ThemePalette.LevelColor(10, dark));
            using (var pen = new Pen(borderCol, 1.5f)) {
                e.Graphics.DrawRectangle(pen, 0.75f, 0.75f, Width - 1.5f, Height - 1.5f);
            }
        }
    }
}
