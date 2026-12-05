using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AtkBattery;

namespace AtkBatteryTray {
    // Lightweight plain-text key = value localization framework.
    // Built-in zh-CN & en-US catalogs ensure zero-dependency operation, while external
    // lang/<code>.lang (bundled) and <DataDirectory>/lang/<code>.lang (user override)
    // layers allow community translations and custom templates without recompiling.
    internal static class Localization {
        internal const string DefaultLanguage = "zh-CN";
        internal const int MaxPackBytes = 512 * 1024;
        internal const int MaxPackEntries = 2000;

        static readonly object Gate = new object();
        static string currentLanguage = DefaultLanguage;
        static Dictionary<string, string> activeMap = BuildBuiltinZhCn();
        static readonly Dictionary<string, string> BuiltinZh = BuildBuiltinZhCn();
        static readonly Dictionary<string, string> BuiltinEn = BuildBuiltinEnUs();

        internal static string CurrentLanguage {
            get { lock (Gate) { return currentLanguage; } }
        }

        internal static string NormalizeLanguageCode(string code) {
            if (String.IsNullOrWhiteSpace(code)) return DefaultLanguage;
            string trimmed = code.Trim();
            if (String.Equals(trimmed, "zh", StringComparison.OrdinalIgnoreCase)
                || String.Equals(trimmed, "zh-cn", StringComparison.OrdinalIgnoreCase)
                || String.Equals(trimmed, "zh_cn", StringComparison.OrdinalIgnoreCase)) {
                return "zh-CN";
            }
            if (String.Equals(trimmed, "en", StringComparison.OrdinalIgnoreCase)
                || String.Equals(trimmed, "en-us", StringComparison.OrdinalIgnoreCase)
                || String.Equals(trimmed, "en_us", StringComparison.OrdinalIgnoreCase)) {
                return "en-US";
            }
            if (trimmed.Length < 2 || trimmed.Length > 24) return DefaultLanguage;
            for (int i = 0; i < trimmed.Length; i++) {
                char c = trimmed[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
                if (!ok) return DefaultLanguage;
            }
            string upper = trimmed.ToUpperInvariant();
            if (upper == "CON" || upper == "PRN" || upper == "AUX" || upper == "NUL"
                || (upper.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal)) && upper[3] >= '1' && upper[3] <= '9')) {
                return DefaultLanguage;
            }
            return trimmed;
        }

        internal static void SetLanguage(string code, string appLangDir = null, string userLangDir = null) {
            string norm = NormalizeLanguageCode(code);
            var merged = new Dictionary<string, string>(BuiltinZh, StringComparer.Ordinal);
            if (String.Equals(norm, "en-US", StringComparison.OrdinalIgnoreCase)) {
                ApplyOverlay(merged, BuiltinEn);
            }

            string resolvedAppDir = appLangDir ?? DefaultAppLangDirectory();
            string resolvedUserDir = userLangDir ?? DefaultUserLangDirectory();
            if (!String.IsNullOrEmpty(resolvedAppDir)) {
                string appFile = Path.Combine(resolvedAppDir, norm + ".lang");
                if (File.Exists(appFile)) {
                    ApplyOverlay(merged, ParseFile(appFile));
                }
            }
            if (!String.IsNullOrEmpty(resolvedUserDir)) {
                string userFile = Path.Combine(resolvedUserDir, norm + ".lang");
                if (File.Exists(userFile)) {
                    ApplyOverlay(merged, ParseFile(userFile));
                }
            }

            lock (Gate) {
                currentLanguage = norm;
                activeMap = merged;
            }
        }

        internal static string T(string key, string fallbackZh = null) {
            if (String.IsNullOrEmpty(key)) return fallbackZh ?? "";
            lock (Gate) {
                string value;
                if (activeMap != null && activeMap.TryGetValue(key, out value) && !String.IsNullOrEmpty(value)) {
                    return value;
                }
                if (BuiltinZh.TryGetValue(key, out value) && !String.IsNullOrEmpty(value)) {
                    return value;
                }
            }
            return fallbackZh ?? key;
        }

        internal static string Format(string key, string fallbackZh, params object[] args) {
            string template = T(key, fallbackZh);
            if (args == null || args.Length == 0) return template;
            try {
                return String.Format(template, args);
            } catch (FormatException ex) {
                SafeDiagnostic.Transition("localization", "fmt_err:" + key + ":" + ex.GetType().Name);
                try {
                    return String.Format(fallbackZh ?? template, args);
                } catch (FormatException) {
                    return template;
                }
            }
        }

        internal static List<string> DiscoverLanguages(string appLangDir = null, string userLangDir = null) {
            var list = new List<string> { "zh-CN", "en-US" };
            var seen = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
            string[] dirs = new string[] {
                appLangDir ?? DefaultAppLangDirectory(),
                userLangDir ?? DefaultUserLangDirectory()
            };
            for (int d = 0; d < dirs.Length; d++) {
                string dir = dirs[d];
                if (String.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                try {
                    string[] files = Directory.GetFiles(dir, "*.lang");
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < files.Length && list.Count < 32; i++) {
                        string stem = Path.GetFileNameWithoutExtension(files[i]);
                        if (String.IsNullOrWhiteSpace(stem)) continue;
                        if (String.Equals(stem, "custom-template", StringComparison.OrdinalIgnoreCase)) continue;
                        string norm = NormalizeLanguageCode(stem);
                        if (String.Equals(norm, stem, StringComparison.OrdinalIgnoreCase) && seen.Add(norm)) {
                            list.Add(norm);
                        }
                    }
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("localization", "discover_err:" + ex.GetType().Name);
                }
            }
            return list;
        }

        internal static string DisplayNameForLanguage(string code) {
            string norm = NormalizeLanguageCode(code);
            if (String.Equals(norm, "zh-CN", StringComparison.OrdinalIgnoreCase)) return "简体中文 (zh-CN)";
            if (String.Equals(norm, "en-US", StringComparison.OrdinalIgnoreCase)) return "English (en-US)";
            return norm;
        }

        internal static string ExportCustomTemplate(string targetDirectory = null) {
            string dir = String.IsNullOrWhiteSpace(targetDirectory) ? DefaultUserLangDirectory() : targetDirectory.Trim();
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "custom-template.lang");
            var sb = new StringBuilder();
            sb.AppendLine("# MyFinder Device Battery - Custom Language Pack Template (UTF-8, key = value)");
            sb.AppendLine("# 1. Copy & rename this file to <lang-code>.lang (e.g. ja-JP.lang or zh-TW.lang) in this folder.");
            sb.AppendLine("# 2. Translate values on the right side of '='. Use \\n for line breaks. Keep {0}/{1} placeholders intact.");
            sb.AppendLine("# 3. Re-open Settings in MyFinder Control Center to select your custom language pack.");
            sb.AppendLine();
            var keys = new List<string>(BuiltinZh.Keys);
            keys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < keys.Count; i++) {
                string k = keys[i];
                string v = EscapeValue(BuiltinZh[k]);
                sb.Append(k).Append(" = ").AppendLine(v);
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            return path;
        }

        internal static Dictionary<string, string> ParseContent(string content) {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (String.IsNullOrEmpty(content)) return map;
            using (var reader = new StringReader(content)) {
                string line;
                while ((line = reader.ReadLine()) != null) {
                    if (map.Count >= MaxPackEntries) break;
                    string trimmed = line.Trim();
                    if (trimmed.Length == 0) continue;
                    if (trimmed[0] == '\uFEFF') trimmed = trimmed.Substring(1).TrimStart();
                    if (trimmed.Length == 0 || trimmed[0] == '#' || trimmed[0] == ';') continue;
                    int eq = trimmed.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = trimmed.Substring(0, eq).Trim();
                    string val = trimmed.Substring(eq + 1).Trim();
                    if (key.Length == 0 || key.Length > 128) continue;
                    map[key] = UnescapeValue(val);
                }
            }
            return map;
        }

        internal static Dictionary<string, string> ParseFile(string path) {
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) return new Dictionary<string, string>(StringComparer.Ordinal);
            try {
                var fi = new FileInfo(path);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) {
                    SafeDiagnostic.Transition("localization", "pack_reparse_rejected");
                    return new Dictionary<string, string>(StringComparer.Ordinal);
                }
                if (fi.Length <= 0 || fi.Length > MaxPackBytes) {
                    SafeDiagnostic.Transition("localization", "pack_size_rejected:" + fi.Length);
                    return new Dictionary<string, string>(StringComparer.Ordinal);
                }
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                    byte[] buf = new byte[MaxPackBytes + 1];
                    int total = 0;
                    int read;
                    while (total < buf.Length && (read = fs.Read(buf, total, buf.Length - total)) > 0) {
                        total += read;
                    }
                    if (total <= 0 || total > MaxPackBytes) {
                        SafeDiagnostic.Transition("localization", "pack_stream_size_rejected:" + total);
                        return new Dictionary<string, string>(StringComparer.Ordinal);
                    }
                    int offset = (total >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF) ? 3 : 0;
                    string text = new UTF8Encoding(false).GetString(buf, offset, total - offset);
                    return ParseContent(text);
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("localization", "parse_err:" + ex.GetType().Name);
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }
        }

        static string DefaultAppLangDirectory() {
            try {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                if (!String.IsNullOrEmpty(baseDir)) {
                    string direct = Path.Combine(baseDir, "lang");
                    if (Directory.Exists(direct)) return direct;
                    string parent = Path.GetDirectoryName(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (!String.IsNullOrEmpty(parent)) {
                        string up = Path.Combine(parent, "lang");
                        if (Directory.Exists(up)) return up;
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("localization", "app_dir_err:" + ex.GetType().Name);
            }
            return null;
        }

        static string DefaultUserLangDirectory() {
            try {
                return Path.Combine(DeviceSettings.DataDirectory, "lang");
            } catch (Exception ex) {
                SafeDiagnostic.Transition("localization", "user_dir_err:" + ex.GetType().Name);
                return null;
            }
        }

        static void ApplyOverlay(Dictionary<string, string> target, Dictionary<string, string> overlay) {
            if (target == null || overlay == null) return;
            foreach (var kv in overlay) {
                if (!String.IsNullOrEmpty(kv.Key) && !String.IsNullOrEmpty(kv.Value)) {
                    target[kv.Key] = kv.Value;
                }
            }
        }

        static string EscapeValue(string value) {
            if (String.IsNullOrEmpty(value)) return "";
            return value.Replace("\\", "\\\\").Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\t", "\\t");
        }

        static string UnescapeValue(string value) {
            if (String.IsNullOrEmpty(value) || value.IndexOf('\\') < 0) return value ?? "";
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++) {
                char c = value[i];
                if (c == '\\' && i + 1 < value.Length) {
                    char next = value[i + 1];
                    if (next == 'n') { sb.Append('\n'); i++; continue; }
                    if (next == 't') { sb.Append('\t'); i++; continue; }
                    if (next == '\\') { sb.Append('\\'); i++; continue; }
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        static Dictionary<string, string> BuildBuiltinZhCn() {
            return new Dictionary<string, string>(StringComparer.Ordinal) {
                { "app.title", "MyFinder 控制中心" },
                { "nav.devices", "设备" },
                { "nav.appearance", "外观" },
                { "nav.placement", "显示位置" },
                { "nav.plugins", "桌面插件" },
                { "nav.alerts", "提醒" },
                { "nav.diagnostics", "诊断与反馈" },
                { "nav.settings", "设置" },
                { "settings.title", "设置" },
                { "settings.subtitle", "管理后台同步节奏、自动识别与更新策略，以及本机只读开放接口" },
                { "settings.autostart.title", "开机自启" },
                { "settings.dpi.title", "悬浮卡显示并允许调节鼠标 DPI" },
                { "settings.dpi.desc", "关闭后隐藏悬浮卡、控制中心与桌面小组件中的 DPI 档位条，且不再向鼠标查询或发送 DPI 修改指令" },
                { "settings.pin_card.title", "点击固定悬浮卡 (Card on click)" },
                { "settings.pin_card.desc", "开启后，左键点击托盘或任务栏电量打开悬浮卡时将保持固定，不受鼠标移出或点击窗口外影响；再次点击或按 Esc 收起" },
                { "settings.pin_card.notice_on", "已开启「点击固定悬浮卡」，点击托盘或任务栏打开后将固定显示" },
                { "settings.pin_card.notice_off", "已关闭「点击固定悬浮卡」，恢复点击外部自动收起" },
                { "settings.language.title", "界面语言（外部语言包）" },
                { "settings.language.desc", "支持内置简体中文 / English，也可在用户数据目录 lang\\ 下放入自定义 .lang 文件即时生效" },
                { "settings.language.export_btn", "生成自定义语言模板" },
                { "settings.language.export_desc", "在用户配置目录导出 key = value 模板文件（custom-template.lang），修改并重命名即可扩展新语言" },
                { "settings.language.exported", "已导出语言模板：{0}" },
                { "settings.language.switched", "界面语言已切换为：{0}" },
                { "menu.custom_icon.pick", "自定义图标 (.ico / .png)…" },
                { "menu.custom_icon.reset", "恢复默认图标" },
                { "menu.custom_icon.applied", "已为「{0}」设置自定义图标" },
                { "menu.custom_icon.reset_done", "已恢复「{0}」的默认图标" },
                { "icon.dialog.title", "选择设备自定义图标（.ico 或 .png）" },
                { "icon.dialog.filter", "图标与图片 (*.ico;*.png)|*.ico;*.png" },
                { "icon.err.format", "仅支持本地 .ico 或 .png 图标文件" },
                { "icon.err.missing", "所选图标文件不存在" },
                { "icon.err.empty", "图标文件为空或已损坏" },
                { "icon.err.too_large", "图标文件过大（上限 2 MB）" },
                { "icon.err.read", "无法读取所选图标文件" },
                { "icon.err.corrupt", "图标文件已损坏或格式无效" },
                { "icon.err.dimensions", "图标分辨率超出安全范围（上限 2048×2048）" },
                { "popup.pinned_badge", "已固定 · 按 Esc 收起" }
            };
        }

        static Dictionary<string, string> BuildBuiltinEnUs() {
            return new Dictionary<string, string>(StringComparer.Ordinal) {
                { "app.title", "MyFinder Control Center" },
                { "nav.devices", "Devices" },
                { "nav.appearance", "Appearance" },
                { "nav.placement", "Placement" },
                { "nav.plugins", "Widgets" },
                { "nav.alerts", "Alerts" },
                { "nav.diagnostics", "Diagnostics" },
                { "nav.settings", "Settings" },
                { "settings.title", "Settings" },
                { "settings.subtitle", "Manage sync interval, auto-detection, updates, language packs, and local read-only API" },
                { "settings.autostart.title", "Launch at startup" },
                { "settings.dpi.title", "Show & adjust mouse DPI on hover card" },
                { "settings.dpi.desc", "When off, hides DPI chips across hover card, control center, and widget, and stops DPI queries" },
                { "settings.pin_card.title", "Card on click (Pin hover card)" },
                { "settings.pin_card.desc", "Keep the battery popup pinned after left-clicking tray or taskbar until clicked again or Esc is pressed" },
                { "settings.pin_card.notice_on", "Card on click enabled: hover card stays pinned until dismissed" },
                { "settings.pin_card.notice_off", "Card on click disabled: hover card auto-dismisses on blur" },
                { "settings.language.title", "Language (External Packs)" },
                { "settings.language.desc", "Built-in zh-CN / en-US plus custom key = value .lang packs placed in user data lang\\" },
                { "settings.language.export_btn", "Export custom template" },
                { "settings.language.export_desc", "Export a key = value template (custom-template.lang) to your user data folder for translation" },
                { "settings.language.exported", "Exported language template: {0}" },
                { "settings.language.switched", "Interface language switched to: {0}" },
                { "menu.custom_icon.pick", "Custom icon (.ico / .png)..." },
                { "menu.custom_icon.reset", "Reset default icon" },
                { "menu.custom_icon.applied", "Custom icon applied for \"{0}\"" },
                { "menu.custom_icon.reset_done", "Restored default icon for \"{0}\"" },
                { "icon.dialog.title", "Choose custom device icon (.ico or .png)" },
                { "icon.dialog.filter", "Icons & PNG (*.ico;*.png)|*.ico;*.png" },
                { "icon.err.format", "Only local .ico or .png files are supported" },
                { "icon.err.missing", "Selected icon file does not exist" },
                { "icon.err.empty", "Icon file is empty or corrupt" },
                { "icon.err.too_large", "Icon file is too large (max 2 MB)" },
                { "icon.err.read", "Failed to read selected icon file" },
                { "icon.err.corrupt", "Icon file is corrupt or invalid" },
                { "icon.err.dimensions", "Icon dimensions exceed safety limit (max 2048x2048)" },
                { "popup.pinned_badge", "Pinned · Press Esc to close" }
            };
        }
    }
}
