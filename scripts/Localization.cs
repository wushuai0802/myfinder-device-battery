using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AtkBattery;
using Microsoft.Win32.SafeHandles;

namespace AtkBatteryTray {
    // Lightweight plain-text key = value localization framework.
    // Built-in zh-CN & en-US catalogs ensure zero-dependency operation, while external
    // lang/<code>.lang (bundled) and <DataDirectory>/lang/<code>.lang (user override)
    // layers allow community translations and custom templates without recompiling.
    internal static class Localization {
        internal const string DefaultLanguage = "zh-CN";
        internal const int MaxPackBytes = 512 * 1024;
        internal const int MaxPackEntries = 2000;
        internal const int MaxEntryValueLength = 2048;
        const int MaxFormatAlignmentWidth = 256;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

        static readonly object Gate = new object();
        static string currentLanguage = DefaultLanguage;
        static Dictionary<string, string> activeMap = BuildBuiltinZhCn();
        static long setLanguageSequence;
        static long appliedLanguageSequence;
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
            long sequence = Interlocked.Increment(ref setLanguageSequence);
            string norm = NormalizeLanguageCode(code);
            var merged = new Dictionary<string, string>(BuiltinZh, StringComparer.Ordinal);
            if (String.Equals(norm, "en-US", StringComparison.OrdinalIgnoreCase)) {
                ApplyOverlay(merged, BuiltinEn);
            }

            string resolvedAppDir = appLangDir ?? DefaultAppLangDirectory();
            string resolvedUserDir = userLangDir ?? DefaultUserLangDirectory();
            if (!IsUnsafeDirectoryPath(resolvedAppDir)) {
                string appFile = Path.Combine(resolvedAppDir, norm + ".lang");
                if (!HasReparsePointInPath(appFile) && File.Exists(appFile)) {
                    ApplyOverlay(merged, ParseFile(appFile));
                }
            }
            if (!IsUnsafeDirectoryPath(resolvedUserDir)) {
                string userFile = Path.Combine(resolvedUserDir, norm + ".lang");
                if (!HasReparsePointInPath(userFile) && File.Exists(userFile)) {
                    ApplyOverlay(merged, ParseFile(userFile));
                }
            }

            lock (Gate) {
                if (sequence >= appliedLanguageSequence) {
                    appliedLanguageSequence = sequence;
                    currentLanguage = norm;
                    activeMap = merged;
                }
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
            if (HasSafeFormatWidths(template)) {
                try {
                    return String.Format(template, args);
                } catch (FormatException ex) {
                    SafeDiagnostic.Transition("localization", "fmt_err:" + key + ":" + ex.GetType().Name);
                }
            } else {
                SafeDiagnostic.Transition("localization", "fmt_width_rejected:" + key);
            }
            string builtin = null;
            if (!String.IsNullOrEmpty(key)) {
                BuiltinZh.TryGetValue(key, out builtin);
            }
            string safeFallback = !String.IsNullOrEmpty(builtin) ? builtin : fallbackZh;
            if (!String.IsNullOrEmpty(safeFallback) && !String.Equals(safeFallback, template, StringComparison.Ordinal) && HasSafeFormatWidths(safeFallback)) {
                try {
                    return String.Format(safeFallback, args);
                } catch (FormatException ex) {
                    SafeDiagnostic.Transition("localization", "fmt_fallback_err:" + key + ":" + ex.GetType().Name);
                }
            }
            return safeFallback ?? template;
        }

        internal static bool HasSafeFormatWidths(string template) {
            if (String.IsNullOrEmpty(template)) return true;
            for (int i = 0; i < template.Length; i++) {
                if (template[i] != '{') continue;
                if (i + 1 < template.Length && template[i + 1] == '{') { i++; continue; }
                int j = i + 1;
                while (j < template.Length && template[j] >= '0' && template[j] <= '9') j++;
                while (j < template.Length && template[j] == ' ') j++;
                if (j < template.Length && template[j] == ',') {
                    j++;
                    while (j < template.Length && template[j] == ' ') j++;
                    int start = j;
                    if (j < template.Length && (template[j] == '-' || template[j] == '+')) j++;
                    while (j < template.Length && template[j] >= '0' && template[j] <= '9') j++;
                    string widthText = template.Substring(start, j - start);
                    int width;
                    if (!Int32.TryParse(widthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out width)
                        || width < -MaxFormatAlignmentWidth || width > MaxFormatAlignmentWidth) {
                        return false;
                    }
                }
            }
            return true;
        }

        static bool IsUnsafeDirectoryPath(string path) {
            if (String.IsNullOrWhiteSpace(path)) return true;
            try {
                string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (String.IsNullOrWhiteSpace(full) || full.StartsWith(@"\\", StringComparison.Ordinal)) return true;
                return false;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("localization", "path_err:" + ex.GetType().Name);
                return true;
            }
        }

        internal static bool HasReparsePointInPath(string path) {
            if (String.IsNullOrWhiteSpace(path)) return true;
            string full;
            try {
                full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("localization", "path_err:" + ex.GetType().Name);
                return true;
            }
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            // Check only the target leaf itself (not ancestor directories or DriveType.Network)
            // so users running from a mapped network drive or junctioned AppData still load packs.
            try {
                FileAttributes attrs = File.GetAttributes(full);
                return (attrs & FileAttributes.ReparsePoint) != 0
                    && !AdaptationEvidence.IsCloudPlaceholderReparsePoint(full);
            } catch (FileNotFoundException) {
                return false;
            } catch (DirectoryNotFoundException) {
                return false;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("localization", "attr_err:" + ex.GetType().Name);
                return true;
            }
        }

        static bool HandleMatchesExpectedPath(SafeFileHandle handle, string expectedPath) {
            if (handle == null || handle.IsInvalid || handle.IsClosed) return false;
            try {
                var sb = new StringBuilder(1024);
                uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
                if (len == 0) return true;
                if (len >= sb.Capacity) {
                    if (len > 4096) return true;
                    sb = new StringBuilder((int)len + 2);
                    len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
                    if (len == 0 || len >= sb.Capacity) return true;
                }
                string finalPath = sb.ToString(0, (int)len);
                // Mapped network drives resolve to \\?\UNC\... and junction ancestors resolve to
                // the physical target path; both are allowed as long as the leaf itself is regular.
                if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return true;
                if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal)) finalPath = finalPath.Substring(4);
                if (finalPath.StartsWith(@"\\", StringComparison.Ordinal)) return true;
                return !HasReparsePointInPath(finalPath);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("localization", "handle_path_err:" + ex.GetType().Name);
                return true;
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
                if (IsUnsafeDirectoryPath(dir) || !Directory.Exists(dir)) continue;
                try {
                    string[] files = Directory.GetFiles(dir, "*.lang");
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < files.Length && list.Count < 32; i++) {
                        try {
                            if ((File.GetAttributes(files[i]) & FileAttributes.ReparsePoint) != 0
                                && !AdaptationEvidence.IsCloudPlaceholderReparsePoint(files[i])) continue;
                        } catch (IOException ex) {
                            SafeDiagnostic.Transition("localization", "discover_file_err:" + ex.GetType().Name);
                            continue;
                        } catch (UnauthorizedAccessException ex) {
                            SafeDiagnostic.Transition("localization", "discover_file_err:" + ex.GetType().Name);
                            continue;
                        }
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
            if (String.IsNullOrWhiteSpace(dir)) {
                throw new InvalidOperationException("User language directory is unavailable.");
            }
            if (IsUnsafeDirectoryPath(dir)) {
                throw new IOException("Refusing to write language template into an unsafe or UNC directory.");
            }
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "custom-template.lang");
            if (HasReparsePointInPath(path)) {
                throw new IOException("Refusing to overwrite a reparse-point language template.");
            }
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
            AtomicText.Write(path, sb.ToString());
            return path;
        }

        static bool IsBidiOrLineSeparator(char c) {
            if (c == '\u061C' || c == '\u200E' || c == '\u200F' || c == '\u2028' || c == '\u2029') return true;
            if (c >= '\u202A' && c <= '\u202E') return true;
            if (c >= '\u2066' && c <= '\u2069') return true;
            return false;
        }

        static string SanitizeText(string text, bool allowNewlineAndTab, int maxLength) {
            if (String.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(Math.Min(text.Length, maxLength));
            for (int i = 0; i < text.Length && sb.Length < maxLength; i++) {
                char c = text[i];
                if (IsBidiOrLineSeparator(c)) continue;
                if (Char.IsControl(c)) {
                    if (allowNewlineAndTab && (c == '\n' || c == '\t')) sb.Append(c);
                    continue;
                }
                if (Char.IsHighSurrogate(c)) {
                    if (i + 1 < text.Length && Char.IsLowSurrogate(text[i + 1])) {
                        if (sb.Length + 2 > maxLength) break;
                        sb.Append(c);
                        sb.Append(text[i + 1]);
                        i++;
                    }
                    continue;
                }
                if (Char.IsLowSurrogate(c)) continue;
                sb.Append(c);
            }
            return sb.ToString();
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
                    string key = SanitizeText(trimmed.Substring(0, eq).Trim(), false, 128);
                    string val = trimmed.Substring(eq + 1).Trim();
                    if (key.Length == 0 || key.Length > 128) continue;
                    string unescaped = SanitizeText(UnescapeValue(val), true, MaxEntryValueLength);
                    if (unescaped.Length > 0) map[key] = unescaped;
                }
            }
            return map;
        }

        internal static Dictionary<string, string> ParseFile(string path) {
            if (String.IsNullOrWhiteSpace(path)) return new Dictionary<string, string>(StringComparer.Ordinal);
            try {
                if (HasReparsePointInPath(path)) {
                    SafeDiagnostic.Transition("localization", "pack_reparse_rejected");
                    return new Dictionary<string, string>(StringComparer.Ordinal);
                }
                if (!File.Exists(path)) return new Dictionary<string, string>(StringComparer.Ordinal);
                var fi = new FileInfo(path);
                if (fi.Length <= 0 || fi.Length > MaxPackBytes) {
                    SafeDiagnostic.Transition("localization", "pack_size_rejected:" + fi.Length);
                    return new Dictionary<string, string>(StringComparer.Ordinal);
                }
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                    if (!HandleMatchesExpectedPath(fs.SafeFileHandle, path)) {
                        SafeDiagnostic.Transition("localization", "pack_handle_path_mismatch");
                        return new Dictionary<string, string>(StringComparer.Ordinal);
                    }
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
                { "nav.scenes", "场景联动" },
                { "nav.studio", "桌搭与报告" },
                { "nav.appearance", "外观" },
                { "nav.placement", "显示位置" },
                { "nav.taskbar", "任务栏" },
                { "nav.plugins", "桌面插件" },
                { "nav.alerts", "提醒" },
                { "nav.diagnostics", "诊断与反馈" },
                { "nav.settings", "设置" },
                { "scenes.title", "场景联动" },
                { "scenes.subtitle", "根据全屏应用、指定进程或一键开关，自动联动切换音频输出、鼠标 DPI 与免打扰" },
                { "studio.title", "桌搭与报告" },
                { "studio.subtitle", "一键生成高清桌搭电量海报、查看电池健康周期报告，或导出备份包跨设备迁移" },
                { "devices.title", "设备" },
                { "devices.subtitle", "查看外设电量、续航趋势与快捷设置" },
                { "devices.refresh_btn", "刷新电量" },
                { "devices.refresh_notice", "正在刷新全部设备电量…" },
                { "appearance.title", "外观" },
                { "appearance.subtitle", "自定义配色主题、深浅模式、面板布局与字体大小，右侧实时预览" },
                { "appearance.palette", "主题配色" },
                { "appearance.theme.title", "明暗模式" },
                { "appearance.theme.desc", "跟随系统深浅色或手动锁定" },
                { "appearance.theme.auto", "跟随系统" },
                { "appearance.theme.light", "浅色" },
                { "appearance.theme.dark", "深色" },
                { "appearance.layout.title", "主面板布局" },
                { "appearance.layout.desc", "环形、电量条或网格三种样式" },
                { "appearance.font.title", "字体大小" },
                { "appearance.font.desc", "同步缩放托盘弹出面板与控制中心文字" },
                { "appearance.font.normal", "标准" },
                { "appearance.font.large", "偏大" },
                { "appearance.reduced_motion.title", "减弱动画效果" },
                { "appearance.reduced_motion.desc", "减少面板展开、切换与进度条过渡动画" },
                { "appearance.preview", "实时预览（当前主面板）" },
                { "placement.title", "显示位置" },
                { "placement.subtitle", "选择在系统托盘、桌面悬浮胶囊或任务栏旁查看外设电量" },
                { "placement.plugins_btn", "常驻桌面插件" },
                { "plugins.title", "桌面插件" },
                { "plugins.subtitle", "常驻桌面的独立声明式 JSON 透明卡片插件，与内置悬浮小组件互不干扰，支持一键切换与热重载" },
                { "plugins.widget_btn", "内置悬浮小组件" },
                { "alerts.title", "提醒" },
                { "alerts.subtitle", "配置低电量、严重低电量、开始充电与充满电系统通知，以及全局默认阈值（单设备可在设备页单独覆盖或静音）" },
                { "alerts.low.title", "低电量提醒" },
                { "alerts.low.desc", "任意外设电量低于阈值时弹出一次系统通知" },
                { "alerts.low_threshold.title", "低电量阈值" },
                { "alerts.low_threshold.desc", "所有无线外设共用此低电量提醒与警示色门槛" },
                { "alerts.critical.title", "严重低电量告警" },
                { "alerts.critical.desc", "电量跌至严重阈值时额外弹出红色紧急通知" },
                { "alerts.critical_threshold.title", "严重低电量阈值" },
                { "alerts.critical_threshold.desc", "低于常规低电量阈值，用于触发二次高优先级红色告警" },
                { "alerts.full.title", "充满电提醒" },
                { "alerts.full.desc", "外设充电达到 100% 时弹出一次系统通知，方便及时拔线" },
                { "alerts.charging.title", "开始充电提醒" },
                { "alerts.charging.desc", "外设接入充电时弹出一次轻提示通知" },
                { "alerts.sound.title", "低电量提示音" },
                { "alerts.sound.desc", "电量低于 20% / 10% 阈值时播放提示音（+5% 回差防刷屏，充电中不触发）" },
                { "diagnostics.title", "诊断与反馈" },
                { "diagnostics.subtitle", "查看读取组件运行健康度、提交设备适配请求或追踪回复" },
                { "diagnostics.engine.title", "读取组件状态" },
                { "diagnostics.engine.refresh_btn", "重新刷新" },
                { "diagnostics.feedback.title", "反馈问题" },
                { "diagnostics.feedback.desc", "在程序内提交新设备请求或异常，不需要 GitHub 账号" },
                { "diagnostics.feedback.btn", "写反馈" },
                { "diagnostics.my_feedback.title", "我的反馈" },
                { "diagnostics.my_feedback.btn", "查看" },
                { "diagnostics.copy_summary.title", "复制诊断摘要" },
                { "diagnostics.copy_summary.desc", "已自动脱敏，不含设备序列号与本机路径" },
                { "diagnostics.copy_summary.btn", "复制" },
                { "diagnostics.export_evidence.title", "导出适配资料" },
                { "diagnostics.export_evidence.desc", "采集外设 HID 接口元数据（脱敏），用于提交未适配设备排障分析" },
                { "diagnostics.export_evidence.btn", "导出资料" },
                { "diagnostics.export_evidence.busy", "导出中…" },
                { "diagnostics.compat.title", "查看兼容设备清单" },
                { "diagnostics.compat.desc", "在浏览器打开项目支持的全部设备与验证等级说明" },
                { "diagnostics.compat.btn", "打开清单" },
                { "diagnostics.env.heading", "运行环境与开源许可" },
                { "diagnostics.env.title", "运行环境" },
                { "diagnostics.license.title", "开源许可与源码" },
                { "diagnostics.license.btn", "查看源码" },
                { "settings.title", "设置" },
                { "settings.subtitle", "管理后台同步节奏、自动识别与更新策略，以及本机只读开放接口" },
                { "settings.section.general", "设备与后台同步" },
                { "settings.section.audio", "音源与麦克风绑定" },
                { "settings.section.updates_api", "更新与开放接口" },
                { "settings.autostart.title", "开机自启" },
                { "settings.probe.title", "自动识别更多设备" },
                { "settings.probe.desc", "实验功能 · 只发送读取电量的查询；更改后将重启读取组件" },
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
                { "settings.fullscreen_pause.title", "全屏游戏时暂停主动轮询" },
                { "settings.fullscreen_pause.desc", "全屏独占或无边框游戏期间暂停主动 HID 发包查询，避免高回报率鼠标微顿卡，退回桌面自动刷新" },
                { "settings.bg_interval.title", "后台同步间隔" },
                { "settings.bg_interval.desc", "托盘面板收起时的后台轮询频率" },
                { "settings.bg_interval.1m", "1 分钟" },
                { "settings.bg_interval.2m", "2 分钟" },
                { "settings.bg_interval.5m", "5 分钟" },
                { "settings.estimate.title", "续航预估方式" },
                { "settings.estimate.desc", "按近 7 天日均耗电与使用时长估算还能用几天，或切换为按连续使用时长估算" },
                { "settings.estimate.daily", "按日均习惯" },
                { "settings.estimate.active", "按连续使用" },
                { "settings.remember.title", "跨重启保留读数" },
                { "settings.remember.desc", "关闭保留不删除已有历史，需通过下方按钮单独清除" },
                { "settings.clear_history.title", "清除历史读数" },
                { "settings.clear_history.desc", "清空本地缓存的上次电量记录" },
                { "settings.clear_history.btn", "清除" },
                { "settings.audio.mixer_title", "应用音量混音器" },
                { "settings.audio.mixer_desc", "单独调节或静音当前输出设备上正在发声的应用" },
                { "settings.audio.mixer_btn", "打开混音器" },
                { "settings.update.check_btn", "检查更新" },
                { "settings.update.view_new_btn", "查看新版本" },
                { "settings.update.checking_notice", "正在检查软件更新…" },
                { "settings.update.status_title", "软件版本与更新" },
                { "settings.update.auto_title", "自动检查更新" },
                { "settings.update.auto_desc", "定期检查签名版本清单（通过夸克 / 百度 / UC / 迅雷网盘直连下载）" },
                { "settings.update.badge_title", "托盘图标显示更新角标" },
                { "settings.update.beta_title", "包含测试版更新" },
                { "settings.update.beta_desc", "开启后「检查更新」会包含 1.4 测试版（Beta）新设备与功能更新" },
                { "settings.install.title", "安装位置" },
                { "settings.install.open_btn", "打开目录" },
                { "settings.install.change_btn", "更改目录" },
                { "settings.install.reset_btn", "恢复当前" },
                { "settings.feedback_replies.title", "自动检查反馈回复" },
                { "settings.local_api.title", "本机只读开放接口（JSON-RPC 2.0）" },
                { "settings.local_api.desc_off", "默认关闭 · 开启后供 MyDockFinder / Rainmeter / OBS 等读取电量" },
                { "settings.local_api.info_title", "接口连接信息" },
                { "settings.local_api.info_desc", "凭据文件仅当前 Windows 用户可读，不含写入权限" },
                { "settings.local_api.copy_path_btn", "复制文件路径" },
                { "settings.plugins_link.title", "常驻桌面插件（透明 JSON 皮肤）" },
                { "settings.plugins_link.open_btn", "前往管理" },
                { "tray.detail", "设备电量与音频" },
                { "tray.volume_mixer", "应用音量混音器" },
                { "tray.control_center", "控制中心" },
                { "tray.unlock_widget", "解锁桌面小组件（关闭穿透）" },
                { "tray.rescue_skin", "归位并解锁桌面插件" },
                { "tray.refresh", "刷新" },
                { "tray.audio_settings", "音源设置" },
                { "tray.settings", "设置" },
                { "tray.check_updates", "检查更新" },
                { "tray.view_update", "查看新版本 {0}" },
                { "tray.my_feedback", "我的反馈" },
                { "tray.my_feedback_unread", "我的反馈（{0}）" },
                { "tray.exit", "退出" },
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
                { "menu.custom_card_image.pick", "自定义设备图片…" },
                { "menu.custom_card_image.adjust", "调整图片显示方式…" },
                { "menu.custom_card_image.reset", "恢复默认卡片图片" },
                { "menu.custom_card_image.applied", "已为「{0}」设置自定义设备图片" },
                { "menu.custom_card_image.reset_done", "已恢复「{0}」的默认卡片样式" },
                { "card_img.dialog.title", "选择设备卡片图片（.png / .jpg / .bmp）" },
                { "card_img.dialog.filter", "图片文件 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp" },
                { "card_img.preview.title", "预览设备卡片图片" },
                { "card_img.preview.subtitle", "确认「{0}」在控制中心卡片中的展示效果，可切换适配方式或更换图片" },
                { "card_img.preview.fit_label", "显示方式" },
                { "card_img.preview.fit_contain", "完整显示" },
                { "card_img.preview.fit_cover", "铺满裁切" },
                { "card_img.preview.fit_hint", "透明抠图推荐「完整显示」，桌面实拍推荐「铺满裁切」" },
                { "card_img.preview.repick", "重新选图…" },
                { "card_img.preview.confirm", "确认应用" },
                { "card_img.preview.cancel", "取消" },
                { "card_img.drop.hint", "松开设为设备图片" },
                { "card_img.hero.tip", "点击调整显示方式或拖入新图片更换" },
                { "card_img.err.format", "仅支持本地 PNG、JPG 或 BMP 图片文件" },
                { "card_img.err.webp", "暂不支持 WebP 格式，请转为 PNG 或 JPG 图片后再试" },
                { "card_img.err.missing", "所选设备图片不存在" },
                { "card_img.err.empty", "图片文件为空或已损坏" },
                { "card_img.err.too_large", "设备图片过大（上限 10 MB）" },
                { "card_img.err.read", "无法读取所选设备图片" },
                { "card_img.err.corrupt", "图片文件已损坏或格式无效" },
                { "card_img.err.dimensions", "图片分辨率超出安全范围（单边上限 4096 像素）" },
                { "card_img.err.blank", "所选图片完全透明，没有可显示的设备内容" },
                { "popup.pinned_badge", "已固定 · 按 Esc 收起" },
                { "popup.title.main", "设备电量" },
                { "popup.title.more", "更多选项" },
                { "popup.title.audio", "音源与麦克风" },
                { "popup.title.mixer", "应用音量" },
                { "popup.refresh_all", "立即同步全部设备" },
                { "popup.more_options", "更多选项" },
                { "popup.back", "返回" },
                { "popup.prev_page", "上一页" },
                { "popup.next_page", "下一页" },
                { "popup.prev_devices", "上一组设备" },
                { "popup.next_devices", "下一组设备" },
                { "popup.got_it", "知道了" },
                { "popup.empty.restore", "打开控制中心恢复设备" },
                { "popup.empty.compat", "在控制中心查看兼容表" },
                { "popup.volume.expand", "展开系统音量" },
                { "popup.volume.collapse", "收起系统音量" },
                { "popup.volume.master", "系统输出音量" },
                { "popup.volume.master_prefix", "系统输出音量：{0}" },
                { "popup.volume.pending", "系统音量 · 待应用" },
                { "popup.volume.named", "系统音量 · {0}" },
                { "popup.volume.unavailable", "不可用" },
                { "popup.mixer.entry", "应用音量混音器" },
                { "popup.mixer.entry_detail", "单独调节正在发声的应用音量" },
                { "popup.mixer.more_apps", "更多应用" },
                { "popup.mixer.refresh", "刷新正在发声的应用" },
                { "popup.mixer.active_section", "正在发声的应用" },
                { "popup.mixer.active_section_count", "正在发声的应用 ({0})" },
                { "popup.mixer.loading", "正在读取正在发声的应用…" },
                { "popup.mixer.empty_title", "当前暂无正在发声的应用" },
                { "popup.mixer.empty_detail", "播放音频后点右上角刷新即可调节" },
                { "popup.mixer.unknown_app", "未知应用" },
                { "popup.mixer.muted", "已静音" },
                { "popup.mixer.default_route", "默认" },
                { "popup.mixer.merged_sessions", "已合并 {0} 个音频会话" },
                { "popup.mixer.routed_prefix", "独立输出：{0}" },
                { "popup.mixer.footer_routes", "点图标静音 · 点右侧设备标签独立指定输出" },
                { "popup.mixer.footer_mute", "仅显示发声应用 · 点左侧图标静音" },
                { "popup.more.open_cc", "打开控制中心" },
                { "popup.more.audio", "音源与麦克风" },
                { "popup.more.appearance_settings", "外观与设置" },
                { "popup.more.diagnostics", "诊断与反馈" },
                { "popup.more.exit", "退出" },
                { "popup.placement.desktop_and_taskbar", "桌面与任务栏" },
                { "popup.placement.multi", "多处常驻" },
                { "popup.placement.widget", "桌面小组件" },
                { "popup.placement.taskbar", "任务栏电量" },
                { "popup.placement.plugin", "桌面插件" },
                { "popup.placement.devices_settings", "设备与设置" },
                { "popup.placement.off", "未开启" },
                { "popup.audio.target", "控制对象" },
                { "popup.audio.current_output", "当前系统输出" },
                { "popup.audio.speaker", "扬声器" },
                { "popup.audio.headset", "耳机" },
                { "popup.audio.not_detected", "未检测到" },
                { "popup.audio.bind_speaker_hint", "请到控制中心音频设置绑定扬声器端点" },
                { "popup.audio.bind_headset_hint", "请到控制中心音频设置绑定耳机端点" },
                { "popup.audio.mic_mute", "Windows 麦克风静音" },
                { "popup.audio.inputs_section", "音频输入（麦克风）" },
                { "popup.audio.mic_fallback", "麦克风" },
                { "popup.audio.switching", "切换中…" },
                { "popup.audio.current_default", "当前默认" },
                { "popup.audio.switch", "切换" },
                { "popup.audio.change_bindings", "在控制中心更换按钮绑定" },
                { "popup.audio.show_card", "在主界面显示耳机卡片" },
                { "popup.audio.pending_notice", "等待 Windows 确认…" },
                { "popup.audio.mic_footer", "静音状态来自 Windows 麦克风端点" },
                { "placement.card.tray.title", "托盘图标" },
                { "placement.card.tray.desc", "通知区显示电量，点击打开主面板" },
                { "placement.card.widget.title", "桌面小组件" },
                { "placement.card.widget.desc", "悬浮电量胶囊，支持贴边与防打扰" },
                { "placement.card.taskbar.title", "任务栏电量" },
                { "placement.card.taskbar.desc", "任务栏旁直接显示（顶/底/侧边）" },
                { "placement.tag.enabled", "已启用" },
                { "placement.tag.disabled", "未启用" },
                { "placement.tag.hidden", "已隐藏" },
                { "placement.tag.temp_restored", "临时恢复" },
                { "placement.tag.exp_enabled", "已启用" },
                { "placement.tag.exp_disabled", "未启用" },
                { "placement.preview_anim_btn", "▶ 试看动效" },
                { "placement.surface.auto_blend", "自动融合" },
                { "placement.surface.transparent", "全透明" },
                { "placement.surface.card", "纯平卡片" },
                { "placement.semantic.neutral", "中性静谧" },
                { "placement.semantic.tricolor", "经典三色" },
                { "placement.semantic.mono", "极简单色" },
                { "placement.tb_style.native", "极简细条" },
                { "placement.tb_style.matrix", "精密刻度" },
                { "placement.tb_style.ring", "极简微环" },
                { "placement.tray.show.title", "显示托盘图标" },
                { "placement.tray.style.title", "托盘图标样式" },
                { "placement.tray.rule.title", "主托盘显示规则" },
                { "placement.tray.groups_heading", "多托盘图标分组" },
                { "placement.widget.enable.title", "启用桌面小组件" },
                { "placement.widget.style.title", "收起形态" },
                { "placement.widget.surface.title", "外观融合模式" },
                { "placement.widget.opacity.title", "背景不透明度" },
                { "placement.widget.text_tone.title", "透明文字反差" },
                { "placement.widget.colors.title", "自定义配色（背景 / 文字）" },
                { "placement.widget.semantic.title", "电量语义色" },
                { "placement.widget.micro_anim.title", "趣味状态微动画" },
                { "placement.widget.click_through.title", "锁定位置（鼠标穿透）" },
                { "placement.widget.dock_edge.title", "贴边停靠" },
                { "placement.widget.auto_hide.title", "贴边自动隐藏" },
                { "placement.widget.hidden_style.title", "贴边隐藏样式" },
                { "placement.widget.topmost.title", "总在最前" },
                { "placement.widget.fullscreen.title", "全屏游戏 / 视频防打扰" },
                { "placement.widget.maximized.title", "窗口最大化时缩为指示条" },
                { "placement.widget.max_devices.title", "收起时最多显示设备数" },
                { "placement.taskbar.enable.title", "启用任务栏电量" },
                { "placement.taskbar.card_opacity.title", "卡片不透明度" },
                { "placement.taskbar.geo_style.title", "几何风格" },
                { "placement.taskbar.display_style.title", "显示样式" },
                { "placement.taskbar.layout_density.title", "排版密度" },
                { "placement.taskbar.crowd_fallback.title", "拥挤自动分级退避" },
                { "placement.taskbar.earbuds_mode.title", "真无线双耳排版" },
                { "placement.taskbar.scale.title", "显示大小" },
                { "placement.taskbar.max_devices.title", "最多显示设备数" },
                { "placement.taskbar.hide_offline.title", "设备休眠 / 离线时隐藏" },
                { "placement.taskbar.offline_display.title", "休眠 / 离线显示样式" },
                { "placement.taskbar.monitor.title", "显示屏幕" },
                { "placement.taskbar.mirror.title", "镜像其他屏幕" },
                { "placement.taskbar.dock_side.title", "水平停靠位置" },
                { "placement.taskbar.dock_side.desc", "默认紧贴通知区左侧；Windows 11 任务栏居中对齐时可切至任务栏左侧，避免右侧插件拥挤与图标重叠" },
                { "placement.taskbar.dock_side.right", "通知区左侧（默认）" },
                { "placement.taskbar.dock_side.left", "任务栏左侧（居中适用）" },
                { "placement.taskbar.offset.title", "位置偏移微调" },
                { "placement.taskbar.offset.desc_right", "默认紧贴通知区边缘（水平向左 / 侧边向上），也可直接沿任务栏拖动微调" },
                { "placement.taskbar.offset.desc_left", "默认紧贴任务栏左边缘（向右微调以避开小组件按钮），也可直接沿任务栏拖动微调" },
                { "placement.taskbar.offset.right_shift", "右移 {0} px" },
                { "placement.taskbar.offset.left_shift", "左移 {0} px" },
                { "placement.taskbar.offset.default", "0 px (默认)" },
                { "placement.taskbar.offset.reset", "重置" },
                { "taskbar.page.title", "任务栏" },
                { "taskbar.page.subtitle", "任务栏电量的样式、位置与显示内容；右键菜单里收起的选项都在这里" },
                { "taskbar.page.open_panel", "打开设备电量面板" },
                { "taskbar.page.device.title", "显示设备 · {0}" },
                { "taskbar.page.device.desc", "关闭后该设备会从任务栏、主面板和托盘中隐藏，可随时在这里恢复" },
                { "taskbar.menu.refresh", "立即刷新电量" },
                { "taskbar.menu.control_center", "打开控制中心" },
                { "taskbar.menu.settings", "任务栏样式与显示设置" },
                { "placement.taskbar.env_status.title", "当前环境状态" },
                { "placement.taskbar.network_speed.title", "显示实时网速" },
                { "placement.taskbar.disk_read.title", "显示硬盘实时读取" },
                { "plugins.section.status", "运行状态与启动" },
                { "plugins.section.card_skins", "常驻桌面卡片（{0} 套）" },
                { "plugins.section.compact_skins", "经典紧凑皮肤（{0} 套）" },
                { "plugins.section.custom_skins", "我的自定义皮肤（{0} 套）" },
                { "plugins.section.gallery", "皮肤画廊" },
                { "plugins.gallery.empty", "未发现可用皮肤文件。请先构建桌面插件或在下方自定义目录中放入 .json 皮肤。" },
                { "plugins.section.behavior", "窗口行为与自定义目录" },
                { "plugins.badge.running", "运行中" },
                { "plugins.badge.stopped", "未运行" },
                { "plugins.badge.unbuilt", "未构建" },
                { "plugins.btn.rescue", "归位解锁" },
                { "plugins.btn.stop", "停止插件" },
                { "plugins.btn.launch", "一键启动" },
                { "plugins.process.title", "透明桌面插件进程" },
                { "plugins.autostart.title", "随主程序自动启动" },
                { "plugins.autostart.desc", "主程序启动且本机只读接口就绪时，自动拉起上次选定的桌面插件皮肤" },
                { "plugins.click_through.title", "锁定位置（鼠标穿透）" },
                { "plugins.click_through.desc", "开启后点击直接穿透到底层窗口；按住 Ctrl + 左 Alt 可临时恢复拖动" },
                { "plugins.topmost.title", "总在最前（窗口置顶）" },
                { "plugins.topmost.desc", "开启后悬浮于普通窗口之上；关闭时更适合作为常驻桌面壁纸卡片" },
                { "plugins.opacity.title", "整体不透明度" },
                { "plugins.opacity.desc", "实时调节桌面插件的整体显示强度，支持 60%–100% 快捷档位" },
                { "plugins.folder.title", "自定义皮肤目录" },
                { "plugins.folder.desc", "将 .json 皮肤放入该目录即可实时热重载，主程序升级不会覆盖" },
                { "plugins.folder.open_btn", "打开目录" },
                { "menu.custom_card_image.official_pack", "获取官方 {0} 外设素材包" },
                { "card_img.preview.pack_btn", "获取官方素材包 ▾" },
                { "card_img.pack.extract_copied", "已复制素材库提取码（{0}），正在打开网盘…" },
                { "card_img.preview.theme_label", "预览背景" },
                { "card_img.preview.theme_light", "浅色" },
                { "card_img.preview.theme_dark", "深色" },
                { "card_img.preview.drop_hint", "也可直接将新图片拖入此窗口替换预览" },
                { "card_img.preview.reset", "恢复默认" },
                { "devices.view.grid", "总览卡片" },
                { "devices.view.list", "分栏详情" },
                { "devices.sort.manual", "手动顺序" },
                { "devices.sort.urgent", "最紧急优先" },
                { "devices.hidden.show", "显示已隐藏 ({0})" },
                { "devices.hidden.hide", "收起已隐藏 ({0})" },
                { "devices.step_aside.title", "已自动避让正在运行的官方驱动（{0}）" },
                { "devices.step_aside.desc", "为避免与官方驱动同时读写 USB 接口引发冲突，相关设备暂不读取电量；完全退出官方驱动（含系统托盘）后点「刷新电量」即可自动恢复。" },
                { "menu.tray_pin.set", "设为托盘主图标" },
                { "menu.tray_pin.unset", "取消固定为托盘图标" },
                { "menu.tray_pin.set_done", "已将「{0}」设为托盘主图标" },
                { "menu.tray_pin.unset_done", "已恢复自动选择托盘图标" },
                { "menu.device_hide.hide", "在主面板隐藏" },
                { "menu.device_hide.show", "恢复在主面板显示" },
                { "menu.device_hide.remove_ghost", "取消隐藏并移除此离线记录" },
                { "devices.showcase.add_btn", "添加展示卡" },
                { "placement.preview.bg.dark", "深色" },
                { "placement.preview.bg.light", "浅色" },
                { "placement.preview.bg.accent", "彩色主题栏" },
                { "placement.preview.bg.pattern", "透明花纹" },
                { "placement.opacity.transparent", "全透明" },
                { "placement.opacity.opaque", "不透明" },
                { "placement.colors.desc", "可选自定义底板与文字颜色（#RRGGBB）；全透明模式下仅文字色生效，系统高对比度下自动遵循系统配色" },
                { "placement.semantic.desc", "中性静谧仅在充电与低电时着色；经典三色按绿/黄/红区分；极简单色全黑白灰" },
                { "placement.color.bg_transparent", "背景 · 全透明" },
                { "placement.color.bg_value", "背景 {0}" },
                { "placement.color.bg_auto", "背景 · 自动" },
                { "placement.color.text_value", "文字 {0}" },
                { "placement.color.text_auto", "文字 · 自动" },
                { "placement.color.reset", "恢复自动" },
                { "placement.tray.show.desc_fallback", "任务栏电量当前处于降级隐藏状态，已临时恢复托盘图标以确保可随时打开控制中心" },
                { "placement.tray.show.desc", "开启任务栏电量或桌面小组件后可独立关闭，避免与任务栏电量重复显示" },
                { "placement.tray.show.need_alternative", "请先开启「任务栏电量」或「桌面小组件」，再隐藏托盘图标" },
                { "placement.taskbar.enable.desc", "采用独立无焦点贴合层，绝不注入 Explorer；不支持环境自动降级隐藏" },
                { "placement.taskbar.surface.desc", "自动融合实时贴合任务栏主题色与明暗，全透明隐藏底板，纯平卡片可自定义不透明度" },
                { "placement.taskbar.card_opacity.desc", "调节纯平卡片底板的不透明度，上方实时预览" },
                { "placement.taskbar.geo_style.desc", "纯平无阴影高精度绘制：极简细条、精密刻度与极简微环" },
                { "placement.taskbar.micro_anim.desc", "插入充电、外设连断、首次适配与充满时呈现克制的临界阻尼微动效（静置 0% CPU）" },
                { "placement.taskbar.display_style.icon_and_pct", "图标 + 数字" },
                { "placement.taskbar.display_style.pct_only", "仅数字" },
                { "placement.taskbar.display_style.desc", "水平任务栏横向排布，左/右侧边任务栏自动切换纵向紧凑排布" },
                { "placement.taskbar.prefer_photo.title", "优先显示设备真机图" },
                { "placement.taskbar.prefer_photo.desc", "任务栏有图标时优先绘制已配置的设备真机缩略图，关闭则始终显示简笔图标（未配图自动回退简笔图标）" },
                { "placement.taskbar.layout_density.standard", "标准横排" },
                { "placement.taskbar.layout_density.stacked", "上下窄版（省宽）" },
                { "placement.taskbar.layout_density.desc", "上下窄版将图标置于百分比上方，横向宽度约减半，适合应用图标较多的任务栏" },
                { "placement.taskbar.crowd_fallback.desc", "任务栏空间紧张时自动从常规 → 上下窄版 → 极简微环 → 隐藏并回落托盘图标，空出后自动恢复" },
                { "placement.taskbar.earbuds_mode.inline", "单行 L/R" },
                { "placement.taskbar.earbuds_mode.stacked", "上下两行" },
                { "placement.taskbar.earbuds_mode.lowest", "仅显较低值" },
                { "placement.taskbar.earbuds_mode.desc", "AirPods / TWS 双耳在任务栏的显示方式；入盒或离线单耳自动置灰" },
                { "placement.taskbar.scale.standard", "标准" },
                { "placement.taskbar.scale.large", "大号" },
                { "placement.taskbar.scale.desc", "选择标准尺寸或更大号的字体与图标（自动适配任务栏高度不裁切）" },
                { "placement.taskbar.max_devices.desc", "默认 3 台，可按外设数量调整至 1–6 台；空间不足时自动缩减显示" },
                { "placement.taskbar.network_speed.desc", "默认关闭；开启后在任务栏浮层末尾显示实时上下行网速（读取系统性能计数器），关闭即停止采样" },
                { "placement.taskbar.disk_read.desc", "默认关闭；开启后在任务栏浮层末尾显示物理磁盘实时读取速率，关闭即停止采样" },
                { "placement.taskbar.hide_offline.desc", "开启后外设休眠或断开即自动隐藏；关闭后在任务栏常驻显示并标注「休眠」" },
                { "placement.taskbar.offline_display.sleep_label", "显示「休眠」" },
                { "placement.taskbar.offline_display.dimmed_percent", "淡色上次电量" },
                { "placement.taskbar.offline_display.desc", "关闭上方隐藏开关后生效：保留休眠或离线设备时，可显示「休眠」字样或淡色上次电量" },
                { "placement.taskbar.prioritize_lowest.title", "优先显示最低电量设备" },
                { "placement.taskbar.prioritize_lowest.desc", "按电量从低到高排序，仅显示 1 个图标时自动盯紧最低电量设备" },
                { "placement.taskbar.monitor.primary", "主屏任务栏" },
                { "placement.taskbar.monitor.secondary", "副屏 {0}" },
                { "placement.taskbar.monitor.desc_multi", "支持固定显示在副屏任务栏，主屏全屏游戏时副屏电量仍保持可见（需系统开启多屏任务栏）" },
                { "placement.taskbar.monitor.desc_single", "当前为单屏环境；连接副屏后可选择固定显示在副屏任务栏" },
                { "placement.taskbar.mirror.desc", "默认仅在上方所选单屏显示；关闭后可在所有已连接显示器的任务栏同时显示，并独立配置偏移、排版与风格" },
                { "placement.taskbar.layout_mode.standard", "标准" },
                { "placement.taskbar.layout_mode.stacked", "上下窄版" },
                { "placement.taskbar.monitor_layout.desc", "{0} · 拖动该屏浮层可独立保存偏移量" },
                { "placement.taskbar.monitor_layout.primary", "主屏独立排版" },
                { "placement.taskbar.monitor_layout.secondary", "副屏 {0} 独立排版" },
                { "placement.taskbar.screen.primary", "主屏" },
                { "placement.taskbar.screen.secondary", "副屏 {0}" },
                { "placement.taskbar.env_status.ready", "环境就绪" },
                { "placement.taskbar.env_status.off", "未开启" },
                { "taskbar.page.device.fallback", "设备" },
                { "taskbar.page.device.sleeping", "{0}（休眠）" },
                { "taskbar.page.device.hidden_fallback", "已隐藏的设备" },
                { "menu.family_inaccurate", "此设备读数不准（停用实验性匹配）…" },
                { "menu.family_inaccurate.busy", "另一项读取设置正在处理（busy），请稍后再试；本设备暂未停用" },
                { "menu.family_inaccurate.title", "停用此设备的实验性匹配" },
                { "menu.family_inaccurate.confirm", "将不再向「{0}」发送实验性电量查询，卡片会移除，以免显示错误电量。\n之后可随时在「设置 → 已停止读取的设备」中恢复。" },
                { "diagnostics.support.heading", "支持项目" },
                { "diagnostics.device_pack.title", "型号数据包版本" },
                { "diagnostics.device_pack.desc", "版本 {0} · 发布于 {1} · 上次成功检查：{2}" },
                { "diagnostics.device_pack.published", "{0}（当日第 {1} 版）" },
                { "diagnostics.device_pack.unknown_date", "发布时间未知" },
                { "diagnostics.device_pack.none", "未使用型号数据包（使用内置读取器）· 上次成功检查：{0}" },
                { "diagnostics.device_pack.never", "未成功" },
                { "claim.pay_time.invalid", "付款时间格式无效，请按「2026-12-22 16:40」格式填写真实存在的付款日期与时间（可点击右侧「填当前时间」）。" },
                { "claim.pay_time.future", "付款时间晚于当前时间，请核对微信账单后重新填写。" },
                { "claim.pay_time.too_old", "付款时间早于一年前，请核对微信账单后重新填写。" },
                { "claim.privacy.digits_warning", "检测到昵称或付款名中含有较长的连续数字（可能是订单号或手机号）。为保护隐私，建议删除后再提交；确认无误请再次点击「提交登记」。" },
                { "claim.redact.button", "截图打码" },
                { "claim.redact.need_image", "请先粘贴或拖入付款截图，再进行打码。" },
                { "claim.redact.failed", "打码后的截图处理失败，已保留原图，请重试。" },
                { "claim.redact.applied", "已为 {0} 张截图应用打码遮罩，上传的将是打码后的图片。" },
                { "claim.redact.title", "付款截图隐私打码" },
                { "claim.redact.title_multi", "付款截图隐私打码（{0}/{1}）" },
                { "claim.redact.hint", "按住鼠标左键拖动框选订单号、交易单号或手机号，松开即覆盖深色遮罩；遮罩会直接烧录进上传的图片，可随时撤销或重置。" },
                { "claim.redact.undo", "撤销" },
                { "claim.redact.reset", "重置" },
                { "claim.redact.apply", "应用打码" },
                { "claim.redact.cancel", "取消" },
                { "trial.badge", "典藏试装 · {0}" },
                { "trial.switched", "已切换典藏流光体验质感，剩余 {0} 秒" },
                { "trial.clock_rollback", "检测到系统时间早于上次典藏试装记录，请校准系统时间后再试" },
                { "trial.lifetime_cap", "本大版本 {0} 次典藏试装机会已用完，赞赏即可永久常驻全部 5 套质感" },
                { "trial.daily_cap", "今日 5 分钟典藏试装已使用，赞赏即可永久常驻全部 5 套质感" },
                { "trial.save_failed", "无法保存体验状态，请稍后重试" },
                { "trial.started", "已开启今日 5 分钟典藏试装（{0}），本大版本剩余 {1} 次" },
                { "trial.claim_grace.need_receipt", "需附带有效的付款截图并提交成功后，才能开启一次性登记宽限" },
                { "trial.claim_grace.not_confirmed", "登记尚未被服务确认，暂不开启登记宽限" },
                { "trial.claim_grace.used", "一次性 15 分钟登记宽限已使用过，审核通过后即可永久启用典藏质感" },
                { "trial.claim_grace.save_failed", "无法保存登记宽限状态，请稍后重试" },
                { "trial.claim_grace.granted", "已开启一次性 15 分钟登记宽限体验，审核通过后感谢码会回复到「我的反馈」" },
                { "popup.dpi.unread", "DPI 未读取" },
                { "popup.dpi.waiting", "等待 DPI 档位回读" },
                { "update.preserve_assets", "✓ 自动保留全部自定义设备真机图、电量历史、个人设置与支持者勋章" },
                { "update.local_zip.title", "本地安装包离线验签升级" },
                { "update.local_zip.hint", "拖入从网盘下载的 .zip 发行包，或点击选择文件；离线校验 RSA-3072 数字签名与哈希后无缝升级" },
                { "update.local_zip.pick_btn", "选择本地 .zip…" },
                { "update.local_zip.dialog_title", "选择官方发行 .zip 安装包" },
                { "update.local_zip.dialog_filter", "发行压缩包 (*.zip)|*.zip" },
                { "update.local_zip.verifying", "正在离线校验本地安装包签名与哈希…" },
                { "update.local_zip.handoff", "本地安装包离线验签通过，正在退出并升级…" },
                { "update.local_zip.err_ext", "请拖入或选择 .zip 格式的官方发行压缩包。" },
                { "update.local_zip.err_downgrade", "所选安装包版本（{0}）不高于当前版本（{1}），无需升级。" },
                { "update.local_zip.err_sig", "离线签名校验未通过：请确认压缩包来自官方渠道，并保留同目录签名文件（SHA256SUMS.txt + .sig 或 package-manifest.json.sig）。" },
                { "update.local_zip.err_generic", "本地安装包校验失败：{0}" },
                { "update.coffee_hook", "免手动下网盘 · 程序内 R2 一键高速直连热更新" },
                { "update.coffee_hook_btn", "☕ 咖啡支持者解锁一键直连" },
                { "tray.pin_install", "固定安装到本机程序目录…" },
                { "tray.pin_install.title", "一键固定安装到系统程序目录" },
                { "tray.pin_install.confirm", "检测到当前正从便携解压目录运行，且已成功显示设备电量。\n将本程序固定安装到：\n{0}\n\n✓ 自动保留全部自定义设备真机图、电量历史、个人设置与支持者勋章\n（保留您当前的开机自启偏好，不强制开启自启，原解压目录不受影响。）" },
                { "tray.pin_install.starting", "正在固定安装到本机程序目录，完成后将自动重启…" },
                { "tray.pin_install.failed", "固定安装未能启动：{0}" },
                { "tray.pin_install.unavailable", "当前便携目录缺少安装脚本或程序文件不完整，无法执行固定安装。" },
                { "tray.local_zip_upgrade", "本地 .zip 离线验签升级…" },
                { "feedback.precheck.title", "提交前本地排查提示（不阻断提交）" },
                { "feedback.precheck.outdated", "当前版本 {0} 已有更新版本 {1}，部分问题可能已在新版修复，建议先升级体验。" },
                { "feedback.precheck.device_status", "设备 {0}（{1}）：{2}" },
                { "feedback.precheck.driver_hint", "已知兼容提示（{0}）：若同时运行厂商驱动软件可能独占 HID 接口，建议先退出厂商驱动后刷新重试。" },
                { "feedback.precheck.submit_anyway", "仍要提交反馈" },
                { "feedback.precheck.dismiss", "知道了" },
                { "popup.dpi.pending", "DPI 等待确认…" },
                { "popup.dpi.onboard_hint", "设备板载 DPI 档位" },
                { "popup.audio.mic_prefix", "Windows 麦克风" },
                { "popup.audio.output_pending", "音源等待确认…" },
                { "popup.pin.title", "钉住悬浮窗口" },
                { "popup.pin.unpin", "取消钉住（恢复失焦收起）" },
                { "popup.pin.pinned_notice", "已钉住 · 按 Esc 随时收起" },
                { "popup.pin.unpinned_notice", "已取消钉住" },
                { "popup.copy.title", "复制电量摘要" },
                { "popup.copy.copied", "已复制电量摘要" },
                { "popup.copy.empty", "暂无可复制的设备电量" },
                { "support.tier.supporter.desc", "经典 6 套典藏皮肤 · AI 皮肤 3 槽位 · Air-Pop 柔和呼吸框与星标 · 无水印海报与 4 套典藏底纹 · 8 款徽章 × 5 套荣誉卡 · 专属 VIP QQ 群「项目支持者」称号 · 手办亚克力底座/经典像素伴侣（v2.1.0）" },
                { "support.tier.coffee.desc", "含支持者全部权益 + 一键高速 R2 直连更新 + 新增 split-flap/neo-brutal 高定皮肤（共 24 套） + AI 皮肤无限槽位与金属/碳纤维材质 + Air-Pop 棱镜流光与 NO.xxx 铭牌 + 3D 倾转荣誉证 & 机械翻牌钟/VU 电表/博朗闭麦控台 & 全套微拟音（v2.1.0） + 群双倍许愿票" },
                { "support.tier.founder.title", "★ 核心赞助者（曜金顶配）" },
                { "support.tier.founder.desc", "含咖啡全部权益 + 独占 champagne-acoustic/holo-prism 全量 26 套皮肤 + 独占 18K 曜金流光/全息棱镜材质与「曜金创作者」角标 + Air-Pop 曜金充能微粒与皇冠铭牌 + R2 最高优先配额 & Beta 抢先体验标识 + 独占曜金火漆印章/全彩像素猫猫伴侣/律动手办底座/大师拟音（v2.1.0） + 群三倍许愿票" },
                { "claim.preview.supporter", "匹配档位：✦ 支持者 · 经典 6 套典藏皮肤 · AI 皮肤 3 槽位 · Air-Pop 呼吸框与星标 · 无水印海报与 4 套底纹 · 8 款徽章 × 5 套荣誉卡 · 手办底座/像素伴侣（v2.1.0） · 最多绑定 3 台设备" },
                { "claim.preview.coffee", "匹配档位：☕ 咖啡支持者（推荐） · 含支持者全部权益 + 一键高速 R2 直连更新 + split-flap/neo-brutal 共 24 套高定皮肤 + AI 无限槽位/金属碳纤维 + Air-Pop 棱镜流光与 NO.xxx 铭牌 + 3D 荣誉证/翻牌钟/VU 表/闭麦控台/微拟音（v2.1.0） + 双倍许愿票 · 最多绑定 3 台设备" },
                { "claim.preview.founder", "匹配档位：★ 核心赞助者（曜金顶配） · 含咖啡全部权益 + 独占 champagne-acoustic/holo-prism 全量 26 套皮肤 + 18K 曜金/全息棱镜材质与曜金创作者角标 + Air-Pop 曜金微粒与皇冠铭牌 + R2 最高优先配额 & Beta 标识 + 火漆印章/全彩像素猫猫/律动底座/大师拟音（v2.1.0） + 三倍许愿票 · 最多绑定 5 台设备" },
                { "card_pack.01", "01 鼠标精选分包" },
                { "card_pack.02", "02 键盘客制化分包" },
                { "card_pack.03", "03 耳机与 TWS 分包" },
                { "card_pack.04", "04 手柄与主机外设分包" },
                { "card_pack.05", "05 麦克风声卡音箱分包" },
                { "card_pack.06", "06 显示器与挂灯分包" },
                { "card_pack.07", "07 显卡 CPU 机箱分包" },
                { "card_pack.08", "08 桌垫拓展坞桌搭分包" },
                { "card_pack.unmatched_hint", "检测到未配图设备，推荐按需下载对应品类分包（10–35 MB）并用 ZIP 免解压导入：{0}" },
                { "plugins.folder.symlink_blocked", "自定义皮肤目录包含符号链接，已拒绝打开" },
                { "plugins.folder.opened", "已打开自定义皮肤目录（升级主程序不覆盖）：{0}" },
                { "plugins.folder.open_failed", "无法打开自定义皮肤目录：{0}" },
                { "plugins.ai.copy_prompt_btn", "复制 AI 皮肤生成提示词" },
                { "plugins.ai.copy_prompt_ok", "已复制 Schema v1.2 提示词模板，粘贴给任意 AI 描述你想要的桌搭风格即可生成 JSON" },
                { "plugins.ai.clipboard_unavailable", "无法访问系统剪贴板，请稍后重试" },
                { "plugins.ai.import_clipboard_btn", "从剪贴板导入皮肤" },
                { "plugins.ai.import_failed", "剪贴板中未检测到有效的声明式皮肤 JSON" },
                { "plugins.ai.import_applied", "已安全校验并热加载新皮肤：{0}（{1}）" },
                { "plugins.ai.import_saved", "已导入自定义皮肤到用户目录：{0}（{1}）" },
                { "plugins.ai.title", "AI 一句话造皮肤（Schema v1.2）" },
                { "plugins.ai.desc", "复制自描述 Schema v1.2 提示词给任意 AI 生成皮肤 JSON，回贴剪贴板即可自动剥离围栏、零脚本白名单校验并热加载" },
                { "plugins.ai.err.empty", "剪贴板为空，请先复制 AI 生成的皮肤 JSON" },
                { "plugins.ai.err.too_large", "皮肤 JSON 超过 256 KiB 安全上限" },
                { "plugins.ai.err.forbidden_content", "皮肤 JSON 包含禁止的脚本、表达式或外部链接，已拦截" },
                { "plugins.ai.err.parse_failed", "JSON 语法无效，请检查括号与引号是否完整" },
                { "plugins.ai.err.not_object", "皮肤 JSON 顶层必须是对象" },
                { "plugins.ai.err.bad_schema", "不支持的皮肤 Schema 版本（仅支持 schema: 1 / schemaVersion: 1.2）" },
                { "plugins.ai.err.bad_layout", "皮肤 layout.mode 不在白名单内（horizontal / vertical / grid / absolute）" },
                { "plugins.ai.err.element_budget", "皮肤元素数量为空或超出安全预算（模板 <= 64，展开 <= 256）" },
                { "plugins.ai.err.bad_color", "皮肤包含非法颜色格式（仅允许 #RRGGBB、#RRGGBBAA、transparent、语义色或 $token）" },
                { "plugins.ai.err.save_failed", "保存皮肤文件失败：{0}" },
                { "plugins.ai.err.bad_element", "皮肤包含非法元素定义" },
                { "plugins.ai.err.bad_image_src", "皮肤 image.src 仅允许皮肤目录内安全相对 PNG 路径" },
                { "plugins.pack_hint.all_matched", "当前在线设备均已配置本地真机图；也可以随时按需导入 01–08 品类分包 ZIP（10–35 MB）" },
                { "plugins.pack_hint.mirror_btn", "获取品类分包 ▾" },
                { "plugins.pack_hint.import_zip_btn", "ZIP 免解压导入" },
                { "plugins.pack_hint.zip_dialog_title", "选择外设透明图品类分包 (.zip)" },
                { "plugins.pack_hint.zip_applied", "已从品类分包免解压匹配并应用 {0} 台设备真机图" },
                { "plugins.pack_hint.title", "外设真机图品类分包（01–08）" },
                { "plugins.section.collector_locked", "典藏透明桌面皮肤（{0} 套 · 点击大图试看）" },
                { "plugins.section.collector_trial", "典藏透明桌面皮肤（{0} 套 · {1}）" },
                { "plugins.collector.open_support_btn", "了解支持项目 →" },
                { "plugins.collector.teaser_title", "典藏透明桌面皮肤（{0} 套可选）" },
                { "plugins.collector.teaser_desc", "核心皮肤全部永久免费；支持项目后可额外解锁以上 {0} 套典藏卡片皮肤并在桌面常驻启用" },
                { "plugins.ai.err.slot_limit_free", "免费档位自定义皮肤上限为 1 套（可覆盖同名皮肤，或升级支持者解锁 3 套 / 咖啡档位无限套数）" },
                { "plugins.ai.err.slot_limit_supporter", "当前档位自定义皮肤上限为 {0} 套（可覆盖同名皮肤，或补差升档咖啡/曜金解锁无限套数）" },
                { "plugins.lock.founder", "★ 曜金独占" },
                { "plugins.lock.coffee", "☕ 咖啡解锁" },
                { "plugins.lock.supporter", "✦ 支持者解锁" },
                { "plugins.lock.free_prompt", "「{0}」为 {1}：可先体验 5 分钟实景试摆，或前往支持解锁永久常驻" },
                { "plugins.lock.upgrade_prompt", "「{0}」需 {1}：已购支持者可直接补差升档解锁，点击前往支持页" },
                { "plugins.badge.founder_creator", "★ 曜金创作者" },
                { "plugins.ai.slot_unlimited", "无限套数" },
                { "plugins.ai.slot_quota", "{0}/{1} 套" },
                { "plugins.ai.preset_btn", "风格预设 ▾" },
                { "plugins.ai.preset_copied", "已复制「{0}」AI 风格预设提示词模板" },
                { "plugins.ai.preset.carbon", "碳纤维金属舱（咖啡+）" },
                { "plugins.ai.preset.brushed", "拉丝金属战术 HUD（咖啡+）" },
                { "plugins.ai.preset.splitflap", "航站机械翻页牌（咖啡+）" },
                { "plugins.ai.preset.founder_gold", "★ 18K 曜金声学殿堂（曜金独占）" },
                { "plugins.ai.preset.holo_prism", "★ 全息棱镜流光矩阵（曜金独占）" },
                { "plugins.ai.title_with_slot", "AI 一句话造皮肤（Schema v1.2 · {0}）" },
                { "plugins.section.custom_skins_founder", "我的自定义皮肤（{0} 套 · ★ 曜金创作者）" },
                { "plugins.section.collector_unlocked_all", "典藏透明桌面皮肤（{0} 套 · 全部已解锁）" },
                { "plugins.collector.upgrade_btn", "补差升档直达 →" },
                { "plugins.collector.upgrade_title", "支持老用户补差升档解锁更高阶典藏皮肤与无限 AI 槽位" },
                { "plugins.collector.upgrade_desc", "老支持者既有 6 套典藏零缩水；补差升档咖啡/曜金可解锁机械翻页牌、新粗野主义、香槟声学殿堂、全息棱镜与无限 AI 皮肤导入" }
            };
        }

        static Dictionary<string, string> BuildBuiltinEnUs() {
            return new Dictionary<string, string>(StringComparer.Ordinal) {
                { "app.title", "MyFinder Control Center" },
                { "nav.devices", "Devices" },
                { "nav.scenes", "Scenes" },
                { "nav.studio", "Studio & Data" },
                { "nav.appearance", "Appearance" },
                { "nav.placement", "Placement" },
                { "nav.taskbar", "Taskbar" },
                { "nav.plugins", "Widgets" },
                { "nav.alerts", "Alerts" },
                { "nav.diagnostics", "Diagnostics" },
                { "nav.settings", "Settings" },
                { "scenes.title", "Scenes" },
                { "scenes.subtitle", "Automatically switch audio output, mouse DPI, and quiet mode by fullscreen, process, or one click" },
                { "studio.title", "Studio & Data" },
                { "studio.subtitle", "Create HD desk setup posters, inspect battery health reports, or export portable backups" },
                { "devices.title", "Devices" },
                { "devices.subtitle", "View device battery levels, runtime trends, and quick settings" },
                { "devices.refresh_btn", "Refresh battery" },
                { "devices.refresh_notice", "Refreshing all device batteries..." },
                { "appearance.title", "Appearance" },
                { "appearance.subtitle", "Customize color palette, dark/light mode, popup layout, and font size with live preview" },
                { "appearance.palette", "Color Palette" },
                { "appearance.theme.title", "Theme Mode" },
                { "appearance.theme.desc", "Follow Windows theme or lock to light or dark" },
                { "appearance.theme.auto", "System" },
                { "appearance.theme.light", "Light" },
                { "appearance.theme.dark", "Dark" },
                { "appearance.layout.title", "Popup Layout" },
                { "appearance.layout.desc", "Choose ring, bar, or grid layout" },
                { "appearance.font.title", "Font Size" },
                { "appearance.font.desc", "Scale text across the hover popup and Control Center" },
                { "appearance.font.normal", "Standard" },
                { "appearance.font.large", "Large" },
                { "appearance.reduced_motion.title", "Reduce Motion" },
                { "appearance.reduced_motion.desc", "Minimize panel reveal, transition, and progress animations" },
                { "appearance.preview", "Live Preview (Main Popup)" },
                { "placement.title", "Placement" },
                { "placement.subtitle", "Choose where to show device battery: system tray, desktop widget, or taskbar overlay" },
                { "placement.plugins_btn", "Desktop Plugins" },
                { "plugins.title", "Desktop Plugins" },
                { "plugins.subtitle", "Standalone transparent JSON skin widget independent from the built-in desktop capsule, with one-click switching and hot reload" },
                { "plugins.widget_btn", "Built-in Widget" },
                { "alerts.title", "Alerts" },
                { "alerts.subtitle", "Configure low, critical, charging, and full-charge notifications plus global thresholds (overridable per device)" },
                { "alerts.low.title", "Low battery alerts" },
                { "alerts.low.desc", "Show a Windows notification when any device drops below threshold" },
                { "alerts.low_threshold.title", "Low battery threshold" },
                { "alerts.low_threshold.desc", "Shared alert and warning-color threshold for wireless devices" },
                { "alerts.critical.title", "Critical battery alerts" },
                { "alerts.critical.desc", "Send an urgent notification when battery reaches critical level" },
                { "alerts.critical_threshold.title", "Critical battery threshold" },
                { "alerts.critical_threshold.desc", "Lower threshold for secondary high-priority critical alerts" },
                { "alerts.full.title", "Full charge alerts" },
                { "alerts.full.desc", "Notify once when a charging device reaches 100%" },
                { "alerts.charging.title", "Charging started alerts" },
                { "alerts.charging.desc", "Notify gently when a device begins charging" },
                { "alerts.sound.title", "Low battery sound alert" },
                { "alerts.sound.desc", "Play a sound below 20% / 10% threshold (+5% hysteresis, muted while charging)" },
                { "diagnostics.title", "Diagnostics & Feedback" },
                { "diagnostics.subtitle", "Inspect engine health, submit device support requests, or track replies" },
                { "diagnostics.engine.title", "Engine status" },
                { "diagnostics.engine.refresh_btn", "Refresh" },
                { "diagnostics.feedback.title", "Report an issue" },
                { "diagnostics.feedback.desc", "Submit new device requests or bugs in-app without a GitHub account" },
                { "diagnostics.feedback.btn", "Write feedback" },
                { "diagnostics.my_feedback.title", "My feedback" },
                { "diagnostics.my_feedback.btn", "View" },
                { "diagnostics.copy_summary.title", "Copy diagnostic summary" },
                { "diagnostics.copy_summary.desc", "Automatically redacted without serial numbers or local paths" },
                { "diagnostics.copy_summary.btn", "Copy" },
                { "diagnostics.export_evidence.title", "Export adaptation evidence" },
                { "diagnostics.export_evidence.desc", "Collect redacted HID metadata to help diagnose unsupported devices" },
                { "diagnostics.export_evidence.btn", "Export" },
                { "diagnostics.export_evidence.busy", "Exporting..." },
                { "diagnostics.compat.title", "Compatibility list" },
                { "diagnostics.compat.desc", "Open the full supported-device matrix and verification tiers in browser" },
                { "diagnostics.compat.btn", "Open list" },
                { "diagnostics.env.heading", "Runtime & Open Source License" },
                { "diagnostics.env.title", "Runtime" },
                { "diagnostics.license.title", "License & source code" },
                { "diagnostics.license.btn", "View source" },
                { "settings.title", "Settings" },
                { "settings.subtitle", "Manage sync interval, auto-detection, updates, language packs, and local read-only API" },
                { "settings.section.general", "Devices & Background Sync" },
                { "settings.section.audio", "Audio & Microphone Bindings" },
                { "settings.section.updates_api", "Updates & Local API" },
                { "settings.autostart.title", "Launch at startup" },
                { "settings.probe.title", "Auto-detect more devices" },
                { "settings.probe.desc", "Experimental · read-only battery queries; restarts the reading engine when changed" },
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
                { "settings.fullscreen_pause.title", "Pause active polling in fullscreen games" },
                { "settings.fullscreen_pause.desc", "Pause active HID polling during fullscreen/borderless games to avoid high-polling-rate micro-stutters; refreshes on exit" },
                { "settings.bg_interval.title", "Background sync interval" },
                { "settings.bg_interval.desc", "Polling cadence while the hover popup is closed" },
                { "settings.bg_interval.1m", "1 min" },
                { "settings.bg_interval.2m", "2 min" },
                { "settings.bg_interval.5m", "5 min" },
                { "settings.estimate.title", "Battery runtime estimate" },
                { "settings.estimate.desc", "Estimate remaining days from 7-day usage habits, or switch to continuous active hours" },
                { "settings.estimate.daily", "Daily habit" },
                { "settings.estimate.active", "Continuous use" },
                { "settings.remember.title", "Keep readings across restarts" },
                { "settings.remember.desc", "Turning off keeps existing cache until cleared below" },
                { "settings.clear_history.title", "Clear cached readings" },
                { "settings.clear_history.desc", "Erase locally cached battery history" },
                { "settings.clear_history.btn", "Clear" },
                { "settings.audio.mixer_title", "App Volume Mixer" },
                { "settings.audio.mixer_desc", "Adjust or mute per-app volume on the active output device" },
                { "settings.audio.mixer_btn", "Open mixer" },
                { "settings.update.check_btn", "Check for updates" },
                { "settings.update.view_new_btn", "View update" },
                { "settings.update.checking_notice", "Checking for updates..." },
                { "settings.update.status_title", "App version & updates" },
                { "settings.update.auto_title", "Check for updates automatically" },
                { "settings.update.auto_desc", "Periodically check signed release manifests (download via cloud mirrors)" },
                { "settings.update.badge_title", "Show update badge on tray icon" },
                { "settings.update.beta_title", "Include beta updates" },
                { "settings.update.beta_desc", "Include beta pre-releases with new device support and features when checking for updates" },
                { "settings.install.title", "Install location" },
                { "settings.install.open_btn", "Open folder" },
                { "settings.install.change_btn", "Change folder" },
                { "settings.install.reset_btn", "Keep current" },
                { "settings.feedback_replies.title", "Check feedback replies automatically" },
                { "settings.local_api.title", "Local read-only API (JSON-RPC 2.0)" },
                { "settings.local_api.desc_off", "Off by default · exposes read-only battery snapshots to MyDockFinder, Rainmeter, OBS, etc." },
                { "settings.local_api.info_title", "API session info" },
                { "settings.local_api.info_desc", "Session file is readable only by the current Windows user and is strictly read-only" },
                { "settings.local_api.copy_path_btn", "Copy file path" },
                { "settings.plugins_link.title", "Desktop skin plugin (Transparent JSON)" },
                { "settings.plugins_link.open_btn", "Manage" },
                { "tray.detail", "Devices & Audio" },
                { "tray.volume_mixer", "App Volume Mixer" },
                { "tray.control_center", "Control Center" },
                { "tray.unlock_widget", "Unlock Desktop Widget (Disable Click-Through)" },
                { "tray.rescue_skin", "Reset & Unlock Desktop Plugin" },
                { "tray.refresh", "Refresh" },
                { "tray.audio_settings", "Audio Settings" },
                { "tray.settings", "Settings" },
                { "tray.check_updates", "Check for Updates" },
                { "tray.view_update", "View Update {0}" },
                { "tray.my_feedback", "My Feedback" },
                { "tray.my_feedback_unread", "My Feedback ({0})" },
                { "tray.exit", "Exit" },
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
                { "menu.custom_card_image.pick", "Custom device image..." },
                { "menu.custom_card_image.adjust", "Adjust image fit..." },
                { "menu.custom_card_image.reset", "Reset default card image" },
                { "menu.custom_card_image.applied", "Custom card image applied for \"{0}\"" },
                { "menu.custom_card_image.reset_done", "Restored default card style for \"{0}\"" },
                { "card_img.dialog.title", "Choose custom device image (.png / .jpg / .bmp)" },
                { "card_img.dialog.filter", "Images (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp" },
                { "card_img.preview.title", "Preview Device Card Image" },
                { "card_img.preview.subtitle", "Review how \"{0}\" looks in Control Center cards, switch fit mode, or pick another image" },
                { "card_img.preview.fit_label", "Display Fit" },
                { "card_img.preview.fit_contain", "Contain" },
                { "card_img.preview.fit_cover", "Cover" },
                { "card_img.preview.fit_hint", "\"Contain\" works best for transparent cutouts; \"Cover\" works best for photos" },
                { "card_img.preview.repick", "Choose Another..." },
                { "card_img.preview.confirm", "Apply" },
                { "card_img.preview.cancel", "Cancel" },
                { "card_img.drop.hint", "Drop to set device image" },
                { "card_img.hero.tip", "Click to adjust fit or drop a new image to replace" },
                { "card_img.err.format", "Only local PNG, JPG, or BMP images are supported" },
                { "card_img.err.webp", "WebP is not supported; please convert to PNG or JPG first" },
                { "card_img.err.missing", "Selected device image does not exist" },
                { "card_img.err.empty", "Image file is empty or corrupt" },
                { "card_img.err.too_large", "Device image is too large (max 10 MB)" },
                { "card_img.err.read", "Failed to read selected device image" },
                { "card_img.err.corrupt", "Image file is corrupt or invalid" },
                { "card_img.err.dimensions", "Image dimensions exceed safety limit (max 4096px per side)" },
                { "card_img.err.blank", "Selected image is completely transparent with no visible content" },
                { "popup.pinned_badge", "Pinned · Press Esc to close" },
                { "popup.title.main", "Device Battery" },
                { "popup.title.more", "More Options" },
                { "popup.title.audio", "Audio & Microphone" },
                { "popup.title.mixer", "App Volume" },
                { "popup.refresh_all", "Sync all devices now" },
                { "popup.more_options", "More options" },
                { "popup.back", "Back" },
                { "popup.prev_page", "Previous page" },
                { "popup.next_page", "Next page" },
                { "popup.prev_devices", "Previous devices" },
                { "popup.next_devices", "Next devices" },
                { "popup.got_it", "Got it" },
                { "popup.empty.restore", "Open Control Center to restore devices" },
                { "popup.empty.compat", "View compatibility list in Control Center" },
                { "popup.volume.expand", "Expand system volume" },
                { "popup.volume.collapse", "Collapse system volume" },
                { "popup.volume.master", "System output volume" },
                { "popup.volume.master_prefix", "System output volume: {0}" },
                { "popup.volume.pending", "System volume · Pending" },
                { "popup.volume.named", "System volume · {0}" },
                { "popup.volume.unavailable", "Unavailable" },
                { "popup.mixer.entry", "App Volume Mixer" },
                { "popup.mixer.entry_detail", "Adjust volume per active audio app" },
                { "popup.mixer.more_apps", "More apps" },
                { "popup.mixer.refresh", "Refresh active audio apps" },
                { "popup.mixer.active_section", "Active audio apps" },
                { "popup.mixer.active_section_count", "Active audio apps ({0})" },
                { "popup.mixer.loading", "Loading active audio apps..." },
                { "popup.mixer.empty_title", "No active audio apps right now" },
                { "popup.mixer.empty_detail", "Play audio, then click refresh in the top-right to adjust" },
                { "popup.mixer.unknown_app", "Unknown app" },
                { "popup.mixer.muted", "Muted" },
                { "popup.mixer.default_route", "Default" },
                { "popup.mixer.merged_sessions", "Merged {0} audio sessions" },
                { "popup.mixer.routed_prefix", "Routed output: {0}" },
                { "popup.mixer.footer_routes", "Click icon to mute · Click output badge to route per app" },
                { "popup.mixer.footer_mute", "Active audio apps only · Click left icon to mute" },
                { "popup.more.open_cc", "Open Control Center" },
                { "popup.more.audio", "Audio & Microphone" },
                { "popup.more.appearance_settings", "Appearance & Settings" },
                { "popup.more.diagnostics", "Diagnostics & Feedback" },
                { "popup.more.exit", "Exit" },
                { "popup.placement.desktop_and_taskbar", "Desktop & Taskbar" },
                { "popup.placement.multi", "Multiple" },
                { "popup.placement.widget", "Desktop Widget" },
                { "popup.placement.taskbar", "Taskbar Battery" },
                { "popup.placement.plugin", "Desktop Plugin" },
                { "popup.placement.devices_settings", "Devices & Settings" },
                { "popup.placement.off", "Off" },
                { "popup.audio.target", "Target" },
                { "popup.audio.current_output", "Current output" },
                { "popup.audio.speaker", "Speaker" },
                { "popup.audio.headset", "Headset" },
                { "popup.audio.not_detected", "Not detected" },
                { "popup.audio.bind_speaker_hint", "Bind speaker endpoint in Control Center audio settings" },
                { "popup.audio.bind_headset_hint", "Bind headset endpoint in Control Center audio settings" },
                { "popup.audio.mic_mute", "Windows microphone mute" },
                { "popup.audio.inputs_section", "Audio input (Microphone)" },
                { "popup.audio.mic_fallback", "Microphone" },
                { "popup.audio.switching", "Switching..." },
                { "popup.audio.current_default", "Current default" },
                { "popup.audio.switch", "Switch" },
                { "popup.audio.change_bindings", "Change button bindings in Control Center" },
                { "popup.audio.show_card", "Show headset card on main popup" },
                { "popup.audio.pending_notice", "Waiting for Windows confirmation..." },
                { "popup.audio.mic_footer", "Mute status reflects the Windows microphone endpoint" },
                { "placement.card.tray.title", "Tray Icon" },
                { "placement.card.tray.desc", "Show battery in notification area; click to open popup" },
                { "placement.card.widget.title", "Desktop Widget" },
                { "placement.card.widget.desc", "Floating battery capsule with edge docking and DND" },
                { "placement.card.taskbar.title", "Taskbar Battery" },
                { "placement.card.taskbar.desc", "Display directly beside taskbar (top/bottom/side)" },
                { "placement.tag.enabled", "Enabled" },
                { "placement.tag.disabled", "Disabled" },
                { "placement.tag.hidden", "Hidden" },
                { "placement.tag.temp_restored", "Temp restored" },
                { "placement.tag.exp_enabled", "Enabled" },
                { "placement.tag.exp_disabled", "Disabled" },
                { "placement.preview_anim_btn", "▶ Preview animation" },
                { "placement.surface.auto_blend", "Auto blend" },
                { "placement.surface.transparent", "Transparent" },
                { "placement.surface.card", "Flat card" },
                { "placement.semantic.neutral", "Neutral" },
                { "placement.semantic.tricolor", "Tricolor" },
                { "placement.semantic.mono", "Monochrome" },
                { "placement.tb_style.native", "Minimal bar" },
                { "placement.tb_style.matrix", "Precision ticks" },
                { "placement.tb_style.ring", "Micro ring" },
                { "placement.tray.show.title", "Show tray icon" },
                { "placement.tray.style.title", "Tray icon style" },
                { "placement.tray.rule.title", "Primary tray display rule" },
                { "placement.tray.groups_heading", "Multi-tray icon groups" },
                { "placement.widget.enable.title", "Enable desktop widget" },
                { "placement.widget.style.title", "Collapsed style" },
                { "placement.widget.surface.title", "Surface blend mode" },
                { "placement.widget.opacity.title", "Background opacity" },
                { "placement.widget.text_tone.title", "Transparent text contrast" },
                { "placement.widget.colors.title", "Custom colors (Background / Text)" },
                { "placement.widget.semantic.title", "Battery semantic colors" },
                { "placement.widget.micro_anim.title", "Subtle status animations" },
                { "placement.widget.click_through.title", "Lock position (Click-through)" },
                { "placement.widget.dock_edge.title", "Edge docking" },
                { "placement.widget.auto_hide.title", "Auto-hide on edge" },
                { "placement.widget.hidden_style.title", "Edge hidden style" },
                { "placement.widget.topmost.title", "Always on top" },
                { "placement.widget.fullscreen.title", "Fullscreen game / video DND" },
                { "placement.widget.maximized.title", "Collapse to bar when maximized" },
                { "placement.widget.max_devices.title", "Max devices when collapsed" },
                { "placement.taskbar.enable.title", "Enable taskbar battery" },
                { "placement.taskbar.card_opacity.title", "Card opacity" },
                { "placement.taskbar.geo_style.title", "Visual style" },
                { "placement.taskbar.display_style.title", "Display style" },
                { "placement.taskbar.layout_density.title", "Layout density" },
                { "placement.taskbar.crowd_fallback.title", "Auto-adapt when crowded" },
                { "placement.taskbar.earbuds_mode.title", "TWS earbuds layout" },
                { "placement.taskbar.scale.title", "Display size" },
                { "placement.taskbar.max_devices.title", "Max displayed devices" },
                { "placement.taskbar.hide_offline.title", "Hide sleeping / offline devices" },
                { "placement.taskbar.offline_display.title", "Sleeping / offline display style" },
                { "placement.taskbar.monitor.title", "Display monitor" },
                { "placement.taskbar.mirror.title", "Mirror across monitors" },
                { "placement.taskbar.dock_side.title", "Horizontal Dock Side" },
                { "placement.taskbar.dock_side.desc", "Docks beside the notification area by default; switch to the left edge on centered Windows 11 taskbars to avoid right-side clutter and overlap" },
                { "placement.taskbar.dock_side.right", "Right (Near Tray)" },
                { "placement.taskbar.dock_side.left", "Left (Centered)" },
                { "placement.taskbar.offset.title", "Position offset" },
                { "placement.taskbar.offset.desc_right", "Starts beside the notification area (left on horizontal bars, up on vertical bars); you can also drag directly along the taskbar" },
                { "placement.taskbar.offset.desc_left", "Starts at the left taskbar edge (nudge right to clear Widgets); you can also drag directly along the taskbar" },
                { "placement.taskbar.offset.right_shift", "Right +{0} px" },
                { "placement.taskbar.offset.left_shift", "Left -{0} px" },
                { "placement.taskbar.offset.default", "0 px (Default)" },
                { "placement.taskbar.offset.reset", "Reset" },
                { "taskbar.page.title", "Taskbar" },
                { "taskbar.page.subtitle", "Style, position and contents of the taskbar battery. Options removed from the right-click menu are here." },
                { "taskbar.page.open_panel", "Open device panel" },
                { "taskbar.page.device.title", "Show device · {0}" },
                { "taskbar.page.device.desc", "When off, the device is hidden from the taskbar, main panel and tray. You can restore it here." },
                { "taskbar.menu.refresh", "Refresh battery now" },
                { "taskbar.menu.control_center", "Open Control Center" },
                { "taskbar.menu.settings", "Taskbar style & display settings" },
                { "placement.taskbar.env_status.title", "Current environment status" },
                { "placement.taskbar.network_speed.title", "Show live network speed" },
                { "placement.taskbar.disk_read.title", "Show live disk read" },
                { "plugins.section.status", "Status & Startup" },
                { "plugins.section.card_skins", "Desktop Cards ({0})" },
                { "plugins.section.compact_skins", "Classic Compact Skins ({0})" },
                { "plugins.section.custom_skins", "My Custom Skins ({0})" },
                { "plugins.section.gallery", "Skin Gallery" },
                { "plugins.gallery.empty", "No skins found. Build the desktop plugin first or place .json skins in the custom folder below." },
                { "plugins.section.behavior", "Window Behavior & Custom Folder" },
                { "plugins.badge.running", "Running" },
                { "plugins.badge.stopped", "Stopped" },
                { "plugins.badge.unbuilt", "Not built" },
                { "plugins.btn.rescue", "Reset & unlock" },
                { "plugins.btn.stop", "Stop plugin" },
                { "plugins.btn.launch", "Launch" },
                { "plugins.process.title", "Transparent desktop plugin" },
                { "plugins.autostart.title", "Auto-start with app" },
                { "plugins.autostart.desc", "Automatically launch your last selected skin when the app starts and Local API is ready" },
                { "plugins.click_through.title", "Lock position (Click-through)" },
                { "plugins.click_through.desc", "Clicks pass through to windows underneath; hold Ctrl+Left Alt to drag temporarily" },
                { "plugins.topmost.title", "Always on top" },
                { "plugins.topmost.desc", "Stay above normal windows; turn off to keep as a wallpaper-style desktop card" },
                { "plugins.opacity.title", "Overall opacity" },
                { "plugins.opacity.desc", "Adjust overall plugin visibility in real time (60%–100% presets)" },
                { "plugins.folder.title", "Custom skins folder" },
                { "plugins.folder.desc", "Drop .json skins here for instant hot reload; preserved across app upgrades" },
                { "plugins.folder.open_btn", "Open folder" },
                { "menu.custom_card_image.official_pack", "Official {0} Gear Asset Pack" },
                { "card_img.preview.pack_btn", "Official Pack ▾" },
                { "card_img.pack.extract_copied", "Copied extract code ({0}), opening cloud drive…" },
                { "card_img.preview.theme_label", "Preview Theme" },
                { "card_img.preview.theme_light", "Light" },
                { "card_img.preview.theme_dark", "Dark" },
                { "card_img.preview.drop_hint", "You can also drag a new image here to replace" },
                { "card_img.preview.reset", "Reset Default" },
                { "devices.view.grid", "Overview Grid" },
                { "devices.view.list", "Split Details" },
                { "devices.sort.manual", "Manual Order" },
                { "devices.sort.urgent", "Lowest First" },
                { "devices.hidden.show", "Show Hidden ({0})" },
                { "devices.hidden.hide", "Hide Hidden ({0})" },
                { "devices.step_aside.title", "Stepped aside for running vendor software ({0})" },
                { "devices.step_aside.desc", "Battery queries are paused to avoid USB conflicts with vendor software. Fully exit it (including system tray) and click Refresh to resume." },
                { "menu.tray_pin.set", "Pin as Tray Primary" },
                { "menu.tray_pin.unset", "Unpin Tray Primary" },
                { "menu.tray_pin.set_done", "Pinned \"{0}\" as tray primary icon" },
                { "menu.tray_pin.unset_done", "Restored automatic tray icon selection" },
                { "menu.device_hide.hide", "Hide in Main Panel" },
                { "menu.device_hide.show", "Show in Main Panel" },
                { "menu.device_hide.remove_ghost", "Unhide and Remove Offline Record" },
                { "devices.showcase.add_btn", "Add Showcase Card" },
                { "placement.preview.bg.dark", "Dark" },
                { "placement.preview.bg.light", "Light" },
                { "placement.preview.bg.accent", "Accent bar" },
                { "placement.preview.bg.pattern", "Pattern" },
                { "placement.opacity.transparent", "Transparent" },
                { "placement.opacity.opaque", "Opaque" },
                { "placement.colors.desc", "Optional custom background and text colors (#RRGGBB); only text applies when transparent; respects high contrast" },
                { "placement.semantic.desc", "Neutral tints only when charging or low; Tricolor uses green/yellow/red; Monochrome uses grayscale" },
                { "placement.color.bg_transparent", "BG · Clear" },
                { "placement.color.bg_value", "BG {0}" },
                { "placement.color.bg_auto", "BG · Auto" },
                { "placement.color.text_value", "Text {0}" },
                { "placement.color.text_auto", "Text · Auto" },
                { "placement.color.reset", "Reset" },
                { "placement.tray.show.desc_fallback", "Taskbar battery is temporarily hidden; tray icon is restored so Control Center stays reachable" },
                { "placement.tray.show.desc", "Can be hidden once Taskbar Battery or Desktop Widget is enabled to avoid duplicate icons" },
                { "placement.tray.show.need_alternative", "Enable Taskbar Battery or Desktop Widget before hiding the tray icon" },
                { "placement.taskbar.enable.desc", "Uses an independent focus-free overlay without injecting Explorer; hides gracefully if unsupported" },
                { "placement.taskbar.surface.desc", "Auto blend matches taskbar tone and brightness; Transparent hides the backing; Flat card allows custom opacity" },
                { "placement.taskbar.card_opacity.desc", "Adjust opacity of the flat card backing with live preview above" },
                { "placement.taskbar.geo_style.desc", "Crisp flat vector rendering: minimal bar, precision ticks, and micro ring" },
                { "placement.taskbar.micro_anim.desc", "Subtle damped micro-animations on charge, connect/disconnect, first detect, and full charge (0% idle CPU)" },
                { "placement.taskbar.display_style.icon_and_pct", "Icon + %" },
                { "placement.taskbar.display_style.pct_only", "% only" },
                { "placement.taskbar.display_style.desc", "Horizontal layout on top/bottom taskbars; compact vertical layout on left/right taskbars" },
                { "placement.taskbar.prefer_photo.title", "Prefer device photos" },
                { "placement.taskbar.prefer_photo.desc", "Show custom device thumbnails when icons are enabled; falls back to line icons when off or unset" },
                { "placement.taskbar.layout_density.standard", "Standard" },
                { "placement.taskbar.layout_density.stacked", "Stacked (compact)" },
                { "placement.taskbar.layout_density.desc", "Stacked places the icon above the percentage, cutting width in half for crowded taskbars" },
                { "placement.taskbar.crowd_fallback.desc", "When space is tight, steps down Standard -> Stacked -> Micro ring -> tray fallback, and restores automatically" },
                { "placement.taskbar.earbuds_mode.inline", "Inline L/R" },
                { "placement.taskbar.earbuds_mode.stacked", "Stacked" },
                { "placement.taskbar.earbuds_mode.lowest", "Lowest only" },
                { "placement.taskbar.earbuds_mode.desc", "How TWS L/R earbuds appear on the taskbar; in-case or offline buds are dimmed" },
                { "placement.taskbar.scale.standard", "Standard" },
                { "placement.taskbar.scale.large", "Large" },
                { "placement.taskbar.scale.desc", "Standard or larger text and icons (auto-fitted to taskbar height without clipping)" },
                { "placement.taskbar.max_devices.desc", "Default 3 (adjustable 1-6); automatically trims when taskbar space is tight" },
                { "placement.taskbar.network_speed.desc", "Off by default; appends live up/down network speed from Windows counters; stops sampling when off" },
                { "placement.taskbar.disk_read.desc", "Off by default; appends live physical disk read rate; stops sampling when off" },
                { "placement.taskbar.hide_offline.desc", "Hide sleeping or disconnected devices automatically; when off, keep them visible as sleeping" },
                { "placement.taskbar.offline_display.sleep_label", "Sleep label" },
                { "placement.taskbar.offline_display.dimmed_percent", "Dimmed last %" },
                { "placement.taskbar.offline_display.desc", "Applies when hiding offline devices is off: show a sleep label or dimmed last battery %" },
                { "placement.taskbar.prioritize_lowest.title", "Prioritize lowest battery" },
                { "placement.taskbar.prioritize_lowest.desc", "Sort lowest battery first so a single-slot view always tracks the most urgent device" },
                { "placement.taskbar.monitor.primary", "Primary taskbar" },
                { "placement.taskbar.monitor.secondary", "Display {0}" },
                { "placement.taskbar.monitor.desc_multi", "Pin to a secondary taskbar so battery stays visible during fullscreen games (requires multi-display taskbar)" },
                { "placement.taskbar.monitor.desc_single", "Single display detected; connect another monitor to pin to a secondary taskbar" },
                { "placement.taskbar.mirror.desc", "Shown on the selected monitor by default; when off, mirrors across all connected taskbars with per-display overrides" },
                { "placement.taskbar.layout_mode.standard", "Standard" },
                { "placement.taskbar.layout_mode.stacked", "Stacked" },
                { "placement.taskbar.monitor_layout.desc", "{0} · drag the overlay on that display to save its own offset" },
                { "placement.taskbar.monitor_layout.primary", "Primary display layout" },
                { "placement.taskbar.monitor_layout.secondary", "Display {0} layout" },
                { "placement.taskbar.screen.primary", "Primary" },
                { "placement.taskbar.screen.secondary", "Secondary {0}" },
                { "placement.taskbar.env_status.ready", "Ready" },
                { "placement.taskbar.env_status.off", "Off" },
                { "taskbar.page.device.fallback", "Device" },
                { "taskbar.page.device.sleeping", "{0} (sleeping)" },
                { "taskbar.page.device.hidden_fallback", "Hidden device" },
                { "menu.family_inaccurate", "Inaccurate reading (disable experimental match)…" },
                { "menu.family_inaccurate.busy", "Another reader setting operation is busy; please try again shortly." },
                { "menu.family_inaccurate.title", "Disable Experimental Matching" },
                { "menu.family_inaccurate.confirm", "Experimental battery queries for \"{0}\" will be disabled and its card hidden to avoid inaccurate readings.\nYou can re-enable it anytime in Settings -> Disabled Devices." },
                { "diagnostics.support.heading", "Support the Project" },
                { "diagnostics.device_pack.title", "Device pack version" },
                { "diagnostics.device_pack.desc", "Version {0} · published {1} · last successful check: {2}" },
                { "diagnostics.device_pack.published", "{0} (build {1} of the day)" },
                { "diagnostics.device_pack.unknown_date", "unknown date" },
                { "diagnostics.device_pack.none", "No device pack in use (built-in readers) · last successful check: {0}" },
                { "diagnostics.device_pack.never", "never" },
                { "claim.pay_time.invalid", "Invalid payment time. Enter a real date and time such as 2026-12-22 16:40 (or click the current-time button)." },
                { "claim.pay_time.future", "The payment time is in the future; please check your WeChat bill." },
                { "claim.pay_time.too_old", "The payment time is more than a year ago; please check your WeChat bill." },
                { "claim.privacy.digits_warning", "Your nickname or payer name contains a long run of digits (possibly an order ID or phone number). For privacy, remove it first; click Submit again to continue anyway." },
                { "claim.redact.button", "Redact screenshot" },
                { "claim.redact.need_image", "Paste or drop a payment screenshot first." },
                { "claim.redact.failed", "Failed to process the redacted screenshot; the original was kept. Please retry." },
                { "claim.redact.applied", "Applied redaction masks to {0} screenshot(s); the redacted version will be uploaded." },
                { "claim.redact.title", "Redact Payment Screenshot" },
                { "claim.redact.title_multi", "Redact Payment Screenshot ({0}/{1})" },
                { "claim.redact.hint", "Drag with the left mouse button over order IDs, transaction numbers or phone numbers to cover them with a solid mask. Masks are burned into the uploaded image; undo or reset anytime." },
                { "claim.redact.undo", "Undo" },
                { "claim.redact.reset", "Reset" },
                { "claim.redact.apply", "Apply" },
                { "claim.redact.cancel", "Cancel" },
                { "trial.badge", "Collector Trial · {0}" },
                { "trial.switched", "Switched collector finish; {0}s left" },
                { "trial.clock_rollback", "The system clock is earlier than the last collector trial record; please correct the clock and retry" },
                { "trial.lifetime_cap", "All {0} collector trials for this major version are used; support the project to keep all 5 finishes permanently" },
                { "trial.daily_cap", "Today's 5-minute collector trial is used; support the project to keep all 5 finishes permanently" },
                { "trial.save_failed", "Unable to save trial state; please try again later" },
                { "trial.started", "Today's 5-minute collector trial started ({0}); {1} left for this major version" },
                { "trial.claim_grace.need_receipt", "Attach a valid payment screenshot and submit successfully to unlock the one-time claim grace period" },
                { "trial.claim_grace.not_confirmed", "The claim has not been confirmed by the service yet; grace period not started" },
                { "trial.claim_grace.used", "The one-time 15-minute claim grace period was already used; finishes unlock permanently after approval" },
                { "trial.claim_grace.save_failed", "Unable to save grace state; please try again later" },
                { "trial.claim_grace.granted", "One-time 15-minute claim grace started; your thank-you code will arrive in My Feedback after approval" },
                { "popup.dpi.unread", "DPI not read" },
                { "popup.dpi.waiting", "Waiting for DPI stage readback" },
                { "update.preserve_assets", "✓ Automatically preserves custom device photos, battery history, personal settings and supporter badge" },
                { "update.local_zip.title", "Offline local .zip verified upgrade" },
                { "update.local_zip.hint", "Drop an official release .zip here or pick a file; verifies offline RSA-3072 signature & hashes before seamless upgrade" },
                { "update.local_zip.pick_btn", "Choose local .zip…" },
                { "update.local_zip.dialog_title", "Choose official release .zip archive" },
                { "update.local_zip.dialog_filter", "Release Archives (*.zip)|*.zip" },
                { "update.local_zip.verifying", "Verifying local archive signature and hashes offline…" },
                { "update.local_zip.handoff", "Local archive signature verified; exiting to apply upgrade…" },
                { "update.local_zip.err_ext", "Please drop or choose an official release .zip archive." },
                { "update.local_zip.err_downgrade", "Selected archive version ({0}) is not newer than current version ({1})." },
                { "update.local_zip.err_sig", "Offline signature verification failed: ensure the archive is official and keep companion signature files (SHA256SUMS.txt + .sig or package-manifest.json.sig)." },
                { "update.local_zip.err_generic", "Local archive verification failed: {0}" },
                { "update.coffee_hook", "Skip cloud drives · In-app R2 one-click high-speed direct hot-update" },
                { "update.coffee_hook_btn", "☕ Unlock direct updates with Coffee Supporter" },
                { "tray.pin_install", "Install to local Programs folder…" },
                { "tray.pin_install.title", "One-click Install to Programs Folder" },
                { "tray.pin_install.confirm", "You are running from a portable folder and live device battery has been confirmed.\nInstall MyFinder Device Battery to:\n{0}\n\n✓ Automatically preserves custom device photos, battery history, personal settings and supporter badge\n(Your current autostart preference is preserved; the portable folder is left untouched.)" },
                { "tray.pin_install.starting", "Installing to local Programs folder; restarting automatically when done…" },
                { "tray.pin_install.failed", "Unable to start installation: {0}" },
                { "tray.pin_install.unavailable", "Installation scripts or required files are missing from this portable folder." },
                { "tray.local_zip_upgrade", "Offline upgrade from local .zip…" },
                { "feedback.precheck.title", "Pre-submit local tips (never blocks submission)" },
                { "feedback.precheck.outdated", "A newer version {1} is available (current: {0}). Some issues may already be fixed in the update." },
                { "feedback.precheck.device_status", "Device {0} ({1}): {2}" },
                { "feedback.precheck.driver_hint", "Known compatibility tip ({0}): running vendor driver software simultaneously may lock the HID interface; try closing it and refreshing." },
                { "feedback.precheck.submit_anyway", "Submit feedback anyway" },
                { "feedback.precheck.dismiss", "Got it" },
                { "popup.dpi.pending", "Waiting for DPI confirmation..." },
                { "popup.dpi.onboard_hint", "Onboard device DPI stage" },
                { "popup.audio.mic_prefix", "Windows microphone" },
                { "popup.audio.output_pending", "Waiting for audio switch..." },
                { "popup.pin.title", "Pin popup on top" },
                { "popup.pin.unpin", "Unpin popup (auto-hide on blur)" },
                { "popup.pin.pinned_notice", "Pinned on top · Press Esc to close" },
                { "popup.pin.unpinned_notice", "Unpinned" },
                { "popup.copy.title", "Copy battery summary" },
                { "popup.copy.copied", "Battery summary copied" },
                { "popup.copy.empty", "No device battery available to copy" },
                { "support.tier.supporter.desc", "6 classic collector skins · 3 AI skin slots · Air-Pop breathing rim & star badge · watermark-free poster & 4 collector backdrops · 8 badges × 5 honor cards · VIP QQ group Supporter title · acrylic figure base & classic pixel buddy (v2.1.0)" },
                { "support.tier.coffee.desc", "All Supporter perks + one-click high-speed R2 direct updates + split-flap & neo-brutal haute skins (24 total) + unlimited AI skin slots with metal/carbon finishes + Air-Pop prism shimmer & NO.xxx nameplate + 3D tilt honor card, split-flap clock, VU meter, Braun mute console & micro-foley SFX (v2.1.0) + 2× wish votes" },
                { "support.tier.founder.title", "★ Founder Sponsor (Obsidian Gold)" },
                { "support.tier.founder.desc", "All Coffee perks + exclusive champagne-acoustic & holo-prism full 26 skins + exclusive 18K gold shimmer / holo-prism finishes & Gold Creator badge + Air-Pop gold charge particles & crown nameplate + top-priority R2 quota & Beta early-access badge + exclusive gold wax seal, full-color pixel cat, rhythmic figure base & master SFX (v2.1.0) + 3× wish votes" },
                { "claim.preview.supporter", "Matched tier: ✦ Supporter · 6 collector skins · 3 AI skin slots · Air-Pop breathing rim & star · watermark-free poster & 4 backdrops · 8 badges × 5 honor cards · figure base & pixel buddy (v2.1.0) · up to 3 devices" },
                { "claim.preview.coffee", "Matched tier: ☕ Coffee Supporter (Recommended) · All Supporter perks + one-click R2 direct updates + 24 skins incl. split-flap/neo-brutal + unlimited AI slots & metal/carbon + Air-Pop prism & NO.xxx plate + 3D honor card, clock/VU/console & micro-foley (v2.1.0) + 2× wish votes · up to 3 devices" },
                { "claim.preview.founder", "Matched tier: ★ Founder Sponsor (Obsidian Gold) · All Coffee perks + full 26 skins incl. champagne-acoustic/holo-prism + 18K gold/holo finishes & Gold Creator badge + Air-Pop gold particles & crown plate + top R2 quota & Beta badge + wax seal, pixel cat, rhythmic base & master SFX (v2.1.0) + 3× wish votes · up to 5 devices" },
                { "card_pack.01", "01 Mice Pack" },
                { "card_pack.02", "02 Keyboards Pack" },
                { "card_pack.03", "03 Headsets & TWS Pack" },
                { "card_pack.04", "04 Gamepads Pack" },
                { "card_pack.05", "05 Mics & Audio Pack" },
                { "card_pack.06", "06 Monitors & Lightbars Pack" },
                { "card_pack.07", "07 GPU, CPU & Cases Pack" },
                { "card_pack.08", "08 Desk Accessories Pack" },
                { "card_pack.unmatched_hint", "Unmatched devices found; download the matching category pack (10–35 MB) and import the ZIP directly: {0}" },
                { "plugins.folder.symlink_blocked", "Custom skins folder contains a symbolic link and was blocked" },
                { "plugins.folder.opened", "Opened custom skins folder (preserved across upgrades): {0}" },
                { "plugins.folder.open_failed", "Unable to open custom skins folder: {0}" },
                { "plugins.ai.copy_prompt_btn", "Copy AI Skin Prompt" },
                { "plugins.ai.copy_prompt_ok", "Copied Schema v1.2 prompt template; paste it to any AI and describe your desired desk style" },
                { "plugins.ai.clipboard_unavailable", "Unable to access the system clipboard; please retry" },
                { "plugins.ai.import_clipboard_btn", "Import Skin from Clipboard" },
                { "plugins.ai.import_failed", "No valid declarative skin JSON found in the clipboard" },
                { "plugins.ai.import_applied", "Validated and hot-reloaded new skin: {0} ({1})" },
                { "plugins.ai.import_saved", "Imported custom skin into user folder: {0} ({1})" },
                { "plugins.ai.title", "AI One-Sentence Skin Builder (Schema v1.2)" },
                { "plugins.ai.desc", "Copy the self-describing Schema v1.2 prompt to any AI, then import from clipboard with fence stripping and zero-script whitelist validation" },
                { "plugins.ai.err.empty", "Clipboard is empty; copy AI-generated skin JSON first" },
                { "plugins.ai.err.too_large", "Skin JSON exceeds the 256 KiB safety limit" },
                { "plugins.ai.err.forbidden_content", "Skin JSON contains forbidden scripts, expressions, or external URLs" },
                { "plugins.ai.err.parse_failed", "Invalid JSON syntax; check brackets and quotes" },
                { "plugins.ai.err.not_object", "Skin JSON root must be an object" },
                { "plugins.ai.err.bad_schema", "Unsupported skin schema version (requires schema: 1 / schemaVersion: 1.2)" },
                { "plugins.ai.err.bad_layout", "Skin layout.mode is not in the whitelist (horizontal / vertical / grid / absolute)" },
                { "plugins.ai.err.element_budget", "Skin element count is empty or exceeds safety budget (templates <= 64, expanded <= 256)" },
                { "plugins.ai.err.bad_color", "Skin contains an invalid color (use #RRGGBB, #RRGGBBAA, transparent, semantic color, or $token)" },
                { "plugins.ai.err.save_failed", "Failed to save skin file: {0}" },
                { "plugins.ai.err.bad_element", "Skin contains an invalid element definition" },
                { "plugins.ai.err.bad_image_src", "Skin image.src only allows safe relative PNG paths inside the skin folder" },
                { "plugins.pack_hint.all_matched", "All online devices already have local photos; you can still import 01–08 category pack ZIPs (10–35 MB) anytime" },
                { "plugins.pack_hint.mirror_btn", "Get Category Packs ▾" },
                { "plugins.pack_hint.import_zip_btn", "Import Pack ZIP" },
                { "plugins.pack_hint.zip_dialog_title", "Select Device Photo Category Pack (.zip)" },
                { "plugins.pack_hint.zip_applied", "Matched and applied photos for {0} device(s) directly from the category pack ZIP" },
                { "plugins.pack_hint.title", "Device Photo Category Packs (01–08)" },
                { "plugins.section.collector_locked", "Collector Transparent Skins ({0} · Click to Preview)" },
                { "plugins.section.collector_trial", "Collector Transparent Skins ({0} · {1})" },
                { "plugins.collector.open_support_btn", "Support the Project →" },
                { "plugins.collector.teaser_title", "Collector Transparent Skins ({0} Optional)" },
                { "plugins.collector.teaser_desc", "All core skins stay free forever; supporting the project unlocks all {0} collector card skins for permanent desktop use" },
                { "plugins.ai.err.slot_limit_free", "Free tier supports up to 1 custom skin (overwrite the same ID, or upgrade to Supporter for 3 / Coffee for unlimited slots)" },
                { "plugins.ai.err.slot_limit_supporter", "Current tier supports up to {0} custom skins (overwrite an existing ID, or upgrade to Coffee/Founder for unlimited slots)" },
                { "plugins.lock.founder", "★ Founder Only" },
                { "plugins.lock.coffee", "☕ Coffee Tier" },
                { "plugins.lock.supporter", "✦ Supporter Tier" },
                { "plugins.lock.free_prompt", "\"{0}\" requires {1}: try the 5-minute live trial first, or support the project to unlock permanently" },
                { "plugins.lock.upgrade_prompt", "\"{0}\" requires {1}: existing supporters can pay the difference to upgrade directly" },
                { "plugins.badge.founder_creator", "★ Founder Creator" },
                { "plugins.ai.slot_unlimited", "Unlimited" },
                { "plugins.ai.slot_quota", "{0}/{1} slots" },
                { "plugins.ai.preset_btn", "Style Presets ▾" },
                { "plugins.ai.preset_copied", "Copied \"{0}\" AI style preset prompt" },
                { "plugins.ai.preset.carbon", "Carbon Fiber Cockpit (Coffee+)" },
                { "plugins.ai.preset.brushed", "Brushed Metal HUD (Coffee+)" },
                { "plugins.ai.preset.splitflap", "Mechanical Split-Flap (Coffee+)" },
                { "plugins.ai.preset.founder_gold", "★ 18K Champagne Acoustic (Founder)" },
                { "plugins.ai.preset.holo_prism", "★ Holographic Prism Matrix (Founder)" },
                { "plugins.ai.title_with_slot", "AI One-Sentence Skin Builder (Schema v1.2 · {0})" },
                { "plugins.section.custom_skins_founder", "My Custom Skins ({0} · ★ Founder Creator)" },
                { "plugins.section.collector_unlocked_all", "Collector Transparent Skins ({0} · All Unlocked)" },
                { "plugins.collector.upgrade_btn", "Upgrade Tier →" },
                { "plugins.collector.upgrade_title", "Upgrade by paying only the difference for higher collector tiers & unlimited AI slots" },
                { "plugins.collector.upgrade_desc", "Existing supporters keep all 6 classic skins intact; upgrading to Coffee/Founder unlocks Split-Flap, Neo-Brutal, Champagne Acoustic, Holo Prism, and unlimited AI skin imports" }
            };
        }
    }
}
