using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    internal struct ParsedHotkey {
        internal uint Modifiers;
        internal uint VirtualKey;
        internal string Canonical;
    }

    internal static class GlobalHotkeySpec {
        internal const uint ModAlt = 0x0001;
        internal const uint ModControl = 0x0002;
        internal const uint ModShift = 0x0004;
        internal const uint ModWin = 0x0008;
        internal const uint ValidModifiers = ModAlt | ModControl | ModShift | ModWin;
        internal const uint ModNoRepeat = 0x4000;

        static readonly Dictionary<string, Keys> NamedKeys = new Dictionary<string, Keys>(StringComparer.OrdinalIgnoreCase) {
            { "Space", Keys.Space }, { "Tab", Keys.Tab }, { "Insert", Keys.Insert },
            { "Home", Keys.Home }, { "End", Keys.End }, { "PageUp", Keys.PageUp }, { "PageDown", Keys.PageDown },
            { "Pause", Keys.Pause }, { "Up", Keys.Up }, { "Down", Keys.Down }, { "Left", Keys.Left }, { "Right", Keys.Right },
            { "Num0", Keys.NumPad0 }, { "Num1", Keys.NumPad1 }, { "Num2", Keys.NumPad2 }, { "Num3", Keys.NumPad3 }, { "Num4", Keys.NumPad4 },
            { "Num5", Keys.NumPad5 }, { "Num6", Keys.NumPad6 }, { "Num7", Keys.NumPad7 }, { "Num8", Keys.NumPad8 }, { "Num9", Keys.NumPad9 },
            { "Num*", Keys.Multiply }, { "Num+", Keys.Add }, { "Num-", Keys.Subtract }, { "Num.", Keys.Decimal }, { "Num/", Keys.Divide },
            { "-", Keys.OemMinus }, { "=", Keys.Oemplus }, { "[", Keys.OemOpenBrackets }, { "]", Keys.OemCloseBrackets },
            { "\\", Keys.OemPipe }, { ";", Keys.OemSemicolon }, { "'", Keys.OemQuotes },
            { ",", Keys.Oemcomma }, { ".", Keys.OemPeriod }, { "/", Keys.OemQuestion }, { "`", Keys.Oemtilde }
        };

        internal static bool IsModifierOnly(Keys keyCode) {
            return keyCode == Keys.ControlKey || keyCode == Keys.LControlKey || keyCode == Keys.RControlKey
                || keyCode == Keys.Menu || keyCode == Keys.LMenu || keyCode == Keys.RMenu
                || keyCode == Keys.ShiftKey || keyCode == Keys.LShiftKey || keyCode == Keys.RShiftKey
                || keyCode == Keys.LWin || keyCode == Keys.RWin || keyCode == Keys.None;
        }

        internal static bool IsFunctionKey(Keys keyCode) {
            return keyCode >= Keys.F1 && keyCode <= Keys.F24;
        }

        internal static string KeyName(Keys keyCode) {
            if (keyCode >= Keys.A && keyCode <= Keys.Z) return keyCode.ToString();
            if (keyCode >= Keys.D0 && keyCode <= Keys.D9) return ((char)('0' + (keyCode - Keys.D0))).ToString();
            if (IsFunctionKey(keyCode)) return keyCode.ToString();
            foreach (var pair in NamedKeys) {
                if (pair.Value == keyCode) return pair.Key;
            }
            return null;
        }

        static bool TryParseKeyToken(string token, out Keys keyCode) {
            keyCode = Keys.None;
            if (String.IsNullOrWhiteSpace(token)) return false;
            string t = token.Trim();
            if (t.Length == 1) {
                char ch = Char.ToUpperInvariant(t[0]);
                if (ch >= 'A' && ch <= 'Z') { keyCode = (Keys)ch; return true; }
                if (ch >= '0' && ch <= '9') { keyCode = Keys.D0 + (ch - '0'); return true; }
            }
            if ((t[0] == 'F' || t[0] == 'f') && t.Length >= 2 && t.Length <= 3) {
                int fn;
                if (Int32.TryParse(t.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out fn) && fn >= 1 && fn <= 24) {
                    keyCode = Keys.F1 + (fn - 1);
                    return true;
                }
            }
            return NamedKeys.TryGetValue(t, out keyCode);
        }

        static bool IsReservedSystemCombo(uint mods, Keys keyCode) {
            mods &= ValidModifiers;
            if (keyCode == Keys.Escape || keyCode == Keys.Return || keyCode == Keys.Back || keyCode == Keys.Delete) return true;
            // Win32 RegisterHotKey reserves F12 for the debugger at all times.
            if (keyCode == Keys.F12) return true;
            if (mods == ModAlt && (keyCode == Keys.F4 || keyCode == Keys.Tab || keyCode == Keys.Space)) return true;
            if (mods == (ModControl | ModAlt) && keyCode == Keys.Delete) return true;
            if (mods == ModWin && (keyCode == Keys.L || keyCode == Keys.D || keyCode == Keys.E || keyCode == Keys.R || keyCode == Keys.Tab
                || keyCode == Keys.V || keyCode == Keys.X || keyCode == Keys.I || keyCode == Keys.A || keyCode == Keys.N)) return true;
            if (mods == (ModWin | ModShift) && keyCode == Keys.S) return true;
            return false;
        }

        internal static string Format(uint mods, Keys keyCode) {
            string keyText = KeyName(keyCode);
            if (String.IsNullOrEmpty(keyText)) return null;
            var parts = new List<string>(5);
            if ((mods & ModControl) != 0) parts.Add("Ctrl");
            if ((mods & ModAlt) != 0) parts.Add("Alt");
            if ((mods & ModShift) != 0) parts.Add("Shift");
            if ((mods & ModWin) != 0) parts.Add("Win");
            parts.Add(keyText);
            return String.Join("+", parts.ToArray());
        }

        internal static bool TryFromKeyEvent(Keys keyData, bool winDown, out ParsedHotkey parsed, out string error) {
            parsed = default(ParsedHotkey);
            error = null;
            Keys keyCode = keyData & Keys.KeyCode;
            if (IsModifierOnly(keyCode)) {
                error = "请继续按下主键（如 A–Z、0–9 或 F1–F24）";
                return false;
            }
            uint mods = 0;
            if ((keyData & Keys.Control) != 0) mods |= ModControl;
            if ((keyData & Keys.Alt) != 0) mods |= ModAlt;
            if ((keyData & Keys.Shift) != 0) mods |= ModShift;
            if (winDown) mods |= ModWin;
            return TryBuild(mods, keyCode, out parsed, out error);
        }

        internal static bool TryBuild(uint mods, Keys keyCode, out ParsedHotkey parsed, out string error) {
            parsed = default(ParsedHotkey);
            error = null;
            if ((mods & ~ValidModifiers) != 0) {
                error = "包含不支持的修饰键标志";
                return false;
            }
            if (IsModifierOnly(keyCode)) {
                error = "不支持仅使用修饰键";
                return false;
            }
            string keyName = KeyName(keyCode);
            if (String.IsNullOrEmpty(keyName)) {
                error = "不支持该按键，请改用字母、数字或功能键 F1–F24";
                return false;
            }
            if (IsReservedSystemCombo(mods, keyCode)) {
                error = "该组合为系统保留快捷键，请换用其他组合";
                return false;
            }
            if (mods == 0 && !IsFunctionKey(keyCode)) {
                error = "请搭配 Ctrl / Alt / Shift / Win 修饰键，或单独使用 F1–F24";
                return false;
            }
            if (mods == ModShift && !IsFunctionKey(keyCode)) {
                error = "仅 Shift 搭配普通键会影响正常输入，请加按 Ctrl 或 Alt";
                return false;
            }
            parsed = new ParsedHotkey {
                Modifiers = mods,
                VirtualKey = (uint)keyCode,
                Canonical = Format(mods, keyCode)
            };
            return true;
        }

        internal static bool TryParse(string text, out ParsedHotkey parsed) {
            parsed = default(ParsedHotkey);
            if (String.IsNullOrWhiteSpace(text)) return false;
            for (int i = 0; i < text.Length; i++) {
                if (Char.IsControl(text[i])) return false;
            }
            string trimmed = text.Trim();
            if (trimmed.Length > 48) return false;
            string[] tokens = trimmed.Split('+');
            uint mods = 0;
            Keys mainKey = Keys.None;
            for (int i = 0; i < tokens.Length; i++) {
                string raw = tokens[i].Trim();
                if (raw.Length == 0) {
                    // Support trailing "+" token like "Ctrl+Num+"
                    if (i > 0 && String.Equals(tokens[i - 1].Trim(), "Num", StringComparison.OrdinalIgnoreCase)) continue;
                    return false;
                }
                if (String.Equals(raw, "Ctrl", StringComparison.OrdinalIgnoreCase) || String.Equals(raw, "Control", StringComparison.OrdinalIgnoreCase)) {
                    mods |= ModControl;
                } else if (String.Equals(raw, "Alt", StringComparison.OrdinalIgnoreCase)) {
                    mods |= ModAlt;
                } else if (String.Equals(raw, "Shift", StringComparison.OrdinalIgnoreCase)) {
                    mods |= ModShift;
                } else if (String.Equals(raw, "Win", StringComparison.OrdinalIgnoreCase) || String.Equals(raw, "Windows", StringComparison.OrdinalIgnoreCase)) {
                    mods |= ModWin;
                } else {
                    if (mainKey != Keys.None) return false;
                    // Reassemble "Num+" split across '+'
                    if (String.Equals(raw, "Num", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Length && tokens[i + 1].Trim().Length == 0) {
                        raw = "Num+";
                        i++;
                    }
                    if (!TryParseKeyToken(raw, out mainKey)) return false;
                }
            }
            string ignored;
            return TryBuild(mods, mainKey, out parsed, out ignored);
        }

        internal static string Normalize(string text) {
            ParsedHotkey parsed;
            return TryParse(text, out parsed) ? parsed.Canonical : null;
        }
    }

    internal sealed class GlobalHotkeyManager : IDisposable {
        internal const int IdToggleOutput = 0x4D01;
        internal const int IdSwitchSpeaker = 0x4D02;
        internal const int IdSwitchHeadset = 0x4D03;
        internal const int IdToggleMicMute = 0x4D04;

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        internal static Func<IntPtr, int, uint, uint, bool> RegisterOverride = null;
        internal static Func<IntPtr, int, bool> UnregisterOverride = null;
        internal static Func<int> LastErrorOverride;
        internal static string RegistrationFailure(int code) {
            return code == 1409 ? "热键已被其他程序占用（Win32 1409），请更换快捷键"
                : "热键注册失败（Win32 " + code + "），请检查权限或更换快捷键";
        }

        readonly object gate = new object();
        IntPtr boundHwnd;
        readonly HashSet<int> registeredIds = new HashSet<int>();
        readonly Dictionary<string, string> slotErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        bool suspended;
        bool disposed;
        AudioHotkeySettings lastSettings;

        static bool DoRegister(IntPtr hwnd, int id, uint mods, uint vk) {
            var fn = RegisterOverride;
            if (fn != null) return fn(hwnd, id, mods, vk);
            return RegisterHotKey(hwnd, id, mods, vk);
        }

        static bool DoUnregister(IntPtr hwnd, int id) {
            var fn = UnregisterOverride;
            if (fn != null) return fn(hwnd, id);
            return UnregisterHotKey(hwnd, id);
        }

        internal string ErrorFor(string slot) {
            if (slot == null) return null;
            lock (gate) {
                string msg;
                return slotErrors.TryGetValue(slot, out msg) ? msg : null;
            }
        }

        internal bool IsRegistered(int id) {
            lock (gate) {
                return registeredIds.Contains(id);
            }
        }

        internal void UnregisterAll() {
            lock (gate) {
                UnregisterAllLocked();
            }
        }

        void UnregisterAllLocked() {
            if (boundHwnd != IntPtr.Zero && registeredIds.Count > 0) {
                foreach (int id in registeredIds) {
                    try { DoUnregister(boundHwnd, id); }
                    catch (Exception ex) { SafeDiagnostic.Transition("global_hotkeys", "unregister:" + ex.GetType().Name); }
                }
            }
            registeredIds.Clear();
        }

        internal void SetSuspended(bool value) {
            lock (gate) {
                if (disposed || suspended == value) return;
                suspended = value;
                if (suspended) {
                    UnregisterAllLocked();
                } else if (boundHwnd != IntPtr.Zero && lastSettings != null) {
                    ApplyLocked(boundHwnd, lastSettings);
                }
            }
        }

        internal void Apply(IntPtr hwnd, AudioHotkeySettings settings) {
            lock (gate) {
                ApplyLocked(hwnd, settings);
            }
        }

        void ApplyLocked(IntPtr hwnd, AudioHotkeySettings settings) {
            if (disposed) return;
            UnregisterAllLocked();
            slotErrors.Clear();
            boundHwnd = hwnd;
            lastSettings = settings != null ? settings.Clone() : new AudioHotkeySettings();
            if (suspended || hwnd == IntPtr.Zero) return;

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            RegisterSlotLocked(hwnd, IdToggleOutput, "toggle", lastSettings.ToggleOutput, used);
            RegisterSlotLocked(hwnd, IdSwitchSpeaker, "speaker", lastSettings.SwitchSpeaker, used);
            RegisterSlotLocked(hwnd, IdSwitchHeadset, "headset", lastSettings.SwitchHeadset, used);
            RegisterSlotLocked(hwnd, IdToggleMicMute, "mic_mute", lastSettings.ToggleMicMute, used);
        }

        void RegisterSlotLocked(IntPtr hwnd, int id, string slot, string raw, HashSet<string> used) {
            if (String.IsNullOrWhiteSpace(raw)) return;
            ParsedHotkey parsed;
            if (!GlobalHotkeySpec.TryParse(raw, out parsed)) {
                slotErrors[slot] = "快捷键格式无效";
                return;
            }
            if (!used.Add(parsed.Canonical)) {
                slotErrors[slot] = "与另一项音频快捷键冲突";
                return;
            }
            bool ok = false;
            int code = 0;
            try {
                ok = DoRegister(hwnd, id, parsed.Modifiers | GlobalHotkeySpec.ModNoRepeat, parsed.VirtualKey);
                if (!ok) code = LastErrorOverride != null ? LastErrorOverride() : Marshal.GetLastWin32Error();
            }
            catch (Exception ex) {
                SafeDiagnostic.Transition("global_hotkeys", "register:" + ex.GetType().Name);
                ok = false;
            }
            if (ok) {
                registeredIds.Add(id);
            } else {
                slotErrors[slot] = RegistrationFailure(code);
                SafeDiagnostic.Transition("global_hotkeys", "register_failed:slot=" + slot + ":win32=" + code);
            }
        }

        public void Dispose() {
            lock (gate) {
                if (disposed) return;
                disposed = true;
                UnregisterAllLocked();
                slotErrors.Clear();
                boundHwnd = IntPtr.Zero;
                lastSettings = null;
            }
        }
    }
}
