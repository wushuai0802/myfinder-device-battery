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
    // The built-in catalogs live in Localization.Generated.cs, generated from lang/*.lang by tools/generate_localization.py.
    internal static partial class Localization {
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
    }
}
