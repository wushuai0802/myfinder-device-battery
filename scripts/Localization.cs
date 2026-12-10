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
                { "settings.update.auto_desc", "定期检查签名版本清单（通过夸克 / 百度 / UC 网盘直连下载）" },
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
                { "popup.pinned_badge", "Pinned · Press Esc to close" }
            };
        }
    }
}
