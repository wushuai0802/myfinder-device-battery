using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AtkBattery {
    internal static class AdaptationEvidence {
        internal const int ActionId = 264;
        internal const int MaxEmbeddedChars = 14000;
        internal const int MinEmbeddedChars = 256;
        internal const int MaxStdoutChars = 262144;
        internal const string SectionHeader = "外设接口适配资料（已脱敏，HID 描述符摘要）";
        internal const string UnavailableNote = "外设接口适配资料：未能自动采集（可在控制中心「诊断与反馈」手动导出）";
        internal static Func<int, IList<string>, string> CompactCollectorOverride { get; set; }
        static readonly Regex VidPidRegex = new Regex("^[0-9A-Fa-f]{4}:[0-9A-Fa-f]{4}$", RegexOptions.CultureInvariant);

        static bool Within(string path, string directory) {
            string root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        internal static ProcessStartInfo CreateStartInfo(string installRoot, string dataRoot, string target) {
            if (String.IsNullOrWhiteSpace(target) || target.Length < 3 || target[1] != ':' ||
                (target[2] != Path.DirectorySeparatorChar && target[2] != Path.AltDirectorySeparatorChar) ||
                target.IndexOf(':', 2) >= 0)
                throw new ArgumentException("An absolute export path is required.");
            target = Path.GetFullPath(target);
            string driveRoot = Path.GetPathRoot(target);
            if (driveRoot.Length != 3 || driveRoot[1] != ':' ||
                new DriveInfo(driveRoot).DriveType == DriveType.Network)
                throw new ArgumentException("A local export file is required.");
            DevicePackFiles.NoLinks(target);
            DevicePackFiles.NoLinks(installRoot);
            DevicePackFiles.NoLinks(dataRoot);
            if (Within(target, installRoot) || Within(target, dataRoot) ||
                Directory.Exists(target) || !Directory.Exists(Path.GetDirectoryName(target)))
                throw new ArgumentException("Choose a file outside the application folders.");

            string engine = Path.Combine(installRoot, "engine");
            string script = Path.Combine(engine, "hid_inventory.py");
            string interpreter = Path.Combine(engine, "runtime", "python.exe");
            if (!File.Exists(interpreter) || !File.Exists(script))
                throw new FileNotFoundException("The metadata export tool is missing.");
            return new ProcessStartInfo(interpreter,
                "-I -B " + UpdateProcess.Quote(script) + " --out " + UpdateProcess.Quote(target)) {
                WorkingDirectory = engine,
                UseShellExecute = false,
                CreateNoWindow = true
            };
        }

        internal static ProcessStartInfo CreateCompactStartInfo(string installRoot, int maxChars, IEnumerable<string> priorityVidPids = null) {
            if (String.IsNullOrWhiteSpace(installRoot))
                throw new ArgumentException("Install root is required.");
            DevicePackFiles.NoLinks(installRoot);
            string engine = Path.Combine(installRoot, "engine");
            string script = Path.Combine(engine, "hid_inventory.py");
            string interpreter = Path.Combine(engine, "runtime", "python.exe");
            if (!File.Exists(interpreter) || !File.Exists(script))
                throw new FileNotFoundException("The metadata export tool is missing.");
            int bounded = Math.Max(MinEmbeddedChars, Math.Min(MaxEmbeddedChars, maxChars));
            var args = new StringBuilder("-I -B ");
            args.Append(UpdateProcess.Quote(script));
            args.Append(" --stdout --compact --max-chars ");
            args.Append(bounded.ToString(CultureInfo.InvariantCulture));
            var priority = new List<string>();
            if (priorityVidPids != null) {
                foreach (string token in priorityVidPids) {
                    string trimmed = (token ?? "").Trim().ToUpperInvariant();
                    if (VidPidRegex.IsMatch(trimmed) && !priority.Contains(trimmed)) {
                        priority.Add(trimmed);
                        if (priority.Count >= 16) break;
                    }
                }
            }
            if (priority.Count > 0) {
                args.Append(" --priority ");
                args.Append(String.Join(",", priority.ToArray()));
            }
            return new ProcessStartInfo(interpreter, args.ToString()) {
                WorkingDirectory = engine,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8
            };
        }

        internal static bool Export(ProcessStartInfo start) {
            try {
                using (var child = Process.Start(start)) {
                    if (child == null) return false;
                    if (child.WaitForExit(30000)) return child.ExitCode == 0;
                    if (!child.HasExited) child.Kill();
                }
            } catch (Win32Exception) {
                return false;
            } catch (InvalidOperationException) {
                return false;
            }
            return false;
        }

        internal static string CollectCompact(ProcessStartInfo start, int timeoutMs = 10000) {
            if (start == null) return null;
            try {
                using (var child = Process.Start(start)) {
                    if (child == null) return null;
                    var output = new StringBuilder();
                    var readerDone = new ManualResetEventSlim(false);
                    ThreadPool.QueueUserWorkItem(delegate {
                        try {
                            var buffer = new char[4096];
                            int read;
                            while ((read = child.StandardOutput.Read(buffer, 0, buffer.Length)) > 0) {
                                int remaining = MaxStdoutChars - output.Length;
                                if (remaining > 0) output.Append(buffer, 0, Math.Min(read, remaining));
                            }
                        } catch (IOException) {
                            output.Length = 0;
                        } catch (ObjectDisposedException) {
                            output.Length = 0;
                        } finally {
                            readerDone.Set();
                        }
                    });
                    if (!child.WaitForExit(Math.Max(500, timeoutMs))) {
                        try { if (!child.HasExited) child.Kill(); } catch (InvalidOperationException) { return null; } catch (Win32Exception) { return null; }
                        readerDone.Wait(500);
                        return null;
                    }
                    child.WaitForExit();
                    readerDone.Wait(1500);
                    if (child.ExitCode != 0) return null;
                    string text = output.ToString().TrimStart('\uFEFF').Trim();
                    return text.Length > 0 ? text : null;
                }
            } catch (Win32Exception) {
                return null;
            } catch (InvalidOperationException) {
                return null;
            } catch (IOException) {
                return null;
            }
        }

        internal static string CollectCompactForReport(int maxChars, IList<string> priorityVidPids) {
            int bounded = Math.Max(MinEmbeddedChars, Math.Min(MaxEmbeddedChars, maxChars));
            var hook = CompactCollectorOverride;
            if (hook != null) return hook(bounded, priorityVidPids ?? new string[0]);
            try {
                var start = CreateCompactStartInfo(AppDomain.CurrentDomain.BaseDirectory, bounded, priorityVidPids);
                return CollectCompact(start, 10000);
            } catch (FileNotFoundException) {
                return null;
            } catch (IOException) {
                return null;
            } catch (ArgumentException) {
                return null;
            } catch (Win32Exception) {
                return null;
            }
        }

        static string RedactValueString(string value) {
            if (String.IsNullOrEmpty(value)) return value ?? "";
            value = Regex.Replace(value, @"(?i)(?:[a-z]:[\\/]|\\\\|(?:hid|usb|bthenum|bthledevice)[\\#]|(?<!\w)/(?:[^\s/]+/))[^\r\n""']*", "[path]");
            value = Regex.Replace(value, @"(?i)(?:\b(?:serial(?:[_ -]?number)?|s/n|sn|physical[_ -]?id|process[_ -]?id|pid|instance[_ -]?(?:id|time)|endpoint[_ -]?(?:id|name))\b|序列号|进程号)\s*[:=#：]?\s*(?:""[^""]*""|'[^']*'|[^\s]+)", "[private]");
            value = Regex.Replace(value, @"(?i)\bdevice-[a-f0-9]{24}\b|\b[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\b|\b(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}\b|\b\d{4}-\d{2}-\d{2}T\S+", "[device]");
            var clean = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++) {
                char ch = value[i];
                clean.Append(Char.IsControl(ch) ? ' ' : ch);
            }
            return clean.ToString();
        }

        static string UnescapeJsonString(string rawInner) {
            if (rawInner.IndexOf('\\') < 0) return rawInner;
            var sb = new StringBuilder(rawInner.Length);
            for (int i = 0; i < rawInner.Length; i++) {
                char c = rawInner[i];
                if (c == '\\' && i + 1 < rawInner.Length) {
                    char next = rawInner[++i];
                    if (next == '"' || next == '\\' || next == '/') sb.Append(next);
                    else if (next == 'b') sb.Append('\b');
                    else if (next == 'f') sb.Append('\f');
                    else if (next == 'n') sb.Append('\n');
                    else if (next == 'r') sb.Append('\r');
                    else if (next == 't') sb.Append('\t');
                    else if (next == 'u' && i + 4 < rawInner.Length) {
                        int code;
                        if (Int32.TryParse(rawInner.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code)) {
                            sb.Append((char)code);
                            i += 4;
                        }
                    } else sb.Append(next);
                } else {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        static void AppendEscapedJsonString(StringBuilder sb, string value) {
            sb.Append('"');
            for (int i = 0; i < value.Length; i++) {
                char c = value[i];
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c == '\u2028') sb.Append("\\u2028");
                else if (c == '\u2029') sb.Append("\\u2029");
                else if (c < 0x20) sb.Append(' ');
                else sb.Append(c);
            }
            sb.Append('"');
        }

        // Redact sensitive patterns inside JSON string VALUES only, leaving object keys (e.g. "pid") and JSON structure intact.
        internal static string SanitizeCompactJson(string rawJson) {
            if (String.IsNullOrWhiteSpace(rawJson)) return null;
            string src = rawJson.TrimStart('\uFEFF').Trim();
            if (!src.StartsWith("{", StringComparison.Ordinal) || !src.EndsWith("}", StringComparison.Ordinal) ||
                src.IndexOf("\"interfaces\":", StringComparison.Ordinal) < 0) {
                return null;
            }
            var sb = new StringBuilder(src.Length);
            int i = 0;
            while (i < src.Length) {
                char ch = src[i];
                if (ch != '"') {
                    sb.Append(ch);
                    i++;
                    continue;
                }
                int start = i + 1;
                int j = start;
                while (j < src.Length) {
                    if (src[j] == '\\' && j + 1 < src.Length) { j += 2; continue; }
                    if (src[j] == '"') break;
                    j++;
                }
                if (j >= src.Length) {
                    sb.Append(RedactValueString(src.Substring(i)));
                    break;
                }
                int look = j + 1;
                while (look < src.Length && Char.IsWhiteSpace(src[look])) look++;
                bool isKey = look < src.Length && src[look] == ':';
                if (isKey) {
                    sb.Append(src, i, j - i + 1);
                } else {
                    string unescaped = UnescapeJsonString(src.Substring(start, j - start));
                    AppendEscapedJsonString(sb, RedactValueString(unescaped));
                }
                i = j + 1;
            }
            return sb.ToString();
        }

        static List<string> ExtractCompactInterfaceObjects(string json) {
            int keyIdx = json.IndexOf("\"interfaces\":", StringComparison.Ordinal);
            if (keyIdx < 0) return null;
            int arrStart = json.IndexOf('[', keyIdx + 13);
            if (arrStart < 0) return null;
            var items = new List<string>();
            int i = arrStart + 1;
            bool inStr = false;
            int depth = 0;
            int objStart = -1;
            while (i < json.Length) {
                char c = json[i];
                if (inStr) {
                    if (c == '\\' && i + 1 < json.Length) { i += 2; continue; }
                    if (c == '"') inStr = false;
                } else {
                    if (c == '"') inStr = true;
                    else if (c == '{') {
                        if (depth == 0) objStart = i;
                        depth++;
                    } else if (c == '}') {
                        depth--;
                        if (depth == 0 && objStart >= 0) {
                            items.Add(json.Substring(objStart, i - objStart + 1));
                            objStart = -1;
                        }
                    } else if (c == ']' && depth == 0) {
                        return items;
                    }
                }
                i++;
            }
            return null;
        }

        internal static string BoundCompactJson(string rawJson, int maxChars) {
            if (maxChars <= 0) return null;
            string clean = SanitizeCompactJson(rawJson);
            if (String.IsNullOrEmpty(clean)) return null;
            if (clean.Length <= maxChars) return clean;

            var interfaces = ExtractCompactInterfaceObjects(clean);
            if (interfaces != null) {
                int total = interfaces.Count;
                var totalMatch = Regex.Match(clean, "\"total\"\\s*:\\s*(\\d+)", RegexOptions.CultureInvariant);
                int parsedTotal;
                if (totalMatch.Success && Int32.TryParse(totalMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out parsedTotal) && parsedTotal >= total) {
                    total = parsedTotal;
                }
                var kept = new List<string>();
                string best = null;
                Func<int, string> build = delegate(int count) {
                    var sb = new StringBuilder("{\"schema\":1,\"compact\":true,\"total\":");
                    sb.Append(total.ToString(CultureInfo.InvariantCulture));
                    sb.Append(",\"included\":");
                    sb.Append(count.ToString(CultureInfo.InvariantCulture));
                    sb.Append(",\"omitted\":");
                    sb.Append(Math.Max(0, total - count).ToString(CultureInfo.InvariantCulture));
                    sb.Append(",\"interfaces\":[");
                    for (int idx = 0; idx < count; idx++) {
                        if (idx > 0) sb.Append(',');
                        sb.Append(kept[idx]);
                    }
                    sb.Append("]}");
                    return sb.ToString();
                };
                string empty = build(0);
                if (empty.Length > maxChars) return null;
                best = empty;
                for (int idx = 0; idx < interfaces.Count; idx++) {
                    kept.Add(interfaces[idx]);
                    string candidate = build(kept.Count);
                    if (candidate.Length <= maxChars) {
                        best = candidate;
                    } else {
                        kept.RemoveAt(kept.Count - 1);
                        break;
                    }
                }
                return best;
            }

            const string marker = "[已截断]";
            if (maxChars <= marker.Length) return null;
            return FeedbackInput.Prefix(clean, maxChars - marker.Length) + marker;
        }

        internal static int ComputeEmbeddedBudget(string baseDiagnostics, int hardTotalLimit = 20000) {
            int baseLen = String.IsNullOrEmpty(baseDiagnostics) ? 0 : baseDiagnostics.Length;
            int overhead = (baseLen > 0 ? 6 : 2) + SectionHeader.Length;
            int remaining = hardTotalLimit - baseLen - overhead;
            return Math.Min(MaxEmbeddedChars, Math.Max(0, remaining));
        }

        internal static string CombineDiagnostics(string baseDiagnostics, bool includeBase, string rawAdaptationJson, bool includeAdaptation, int hardTotalLimit = 20000) {
            string basePart = includeBase ? (baseDiagnostics ?? "") : "";
            if (basePart.Length > hardTotalLimit) {
                const string marker = "[已截断]";
                basePart = hardTotalLimit > marker.Length ? FeedbackInput.Prefix(basePart, hardTotalLimit - marker.Length) + marker : "";
            }
            if (!includeAdaptation) {
                return includeBase ? basePart : null;
            }
            int budget = ComputeEmbeddedBudget(basePart, hardTotalLimit);
            string bounded = budget >= MinEmbeddedChars ? BoundCompactJson(rawAdaptationJson, budget) : null;
            if (String.IsNullOrEmpty(bounded)) {
                string note = String.IsNullOrEmpty(basePart) ? UnavailableNote : basePart + "\r\n\r\n" + UnavailableNote;
                if (note.Length <= hardTotalLimit) return note;
                return includeBase ? basePart : null;
            }
            string combined = String.IsNullOrEmpty(basePart)
                ? SectionHeader + "\r\n" + bounded
                : basePart + "\r\n\r\n" + SectionHeader + "\r\n" + bounded;
            return combined.Length <= hardTotalLimit ? combined : (includeBase ? basePart : null);
        }
    }
}
