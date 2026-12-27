using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AtkBattery {
    internal sealed class AdaptationExportResult {
        internal bool Succeeded;
        internal string ErrorCode;
        internal string UserMessage;
    }

    internal static class AdaptationEvidence {
        internal const int ActionId = 264;
        internal const int MaxEmbeddedChars = 14000;
        internal const int MinEmbeddedChars = 256;
        internal const int MaxStdoutChars = 262144;
        internal const int MaxFullExportChars = 4 * 1024 * 1024;
        internal const string SectionHeader = "外设接口适配资料（已脱敏，HID 描述符摘要）";
        internal const string UnavailableNote = "外设接口适配资料：未能自动采集（可在控制中心「诊断与反馈」手动导出）";
        internal static Func<int, IList<string>, string> CompactCollectorOverride { get; set; }
        static readonly Regex VidPidRegex = new Regex("^[0-9A-Fa-f]{4}:[0-9A-Fa-f]{4}$", RegexOptions.CultureInvariant);

        // Exact Microsoft winnt.h IO_REPARSE_TAG_CLOUD* tags: 0x9000001A .. 0x9000F01A.
        const uint IoReparseTagCloudMask = 0xFFFF0FFFu;
        const uint IoReparseTagCloudExact = 0x9000001Au;
        static readonly IntPtr InvalidFindHandle = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Win32FindDataW {
            internal uint dwFileAttributes;
            internal uint ftCreationTimeLow;
            internal uint ftCreationTimeHigh;
            internal uint ftLastAccessTimeLow;
            internal uint ftLastAccessTimeHigh;
            internal uint ftLastWriteTimeLow;
            internal uint ftLastWriteTimeHigh;
            internal uint nFileSizeHigh;
            internal uint nFileSizeLow;
            internal uint dwReserved0;
            internal uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            internal string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            internal string cAlternateFileName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr FindFirstFileW(string lpFileName, out Win32FindDataW lpFindFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool FindClose(IntPtr hFindFile);

        internal static bool IsCloudPlaceholderReparsePoint(string path) {
            string trimmed = (path ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (trimmed.Length <= 2) return false;
            Win32FindDataW data;
            IntPtr handle = FindFirstFileW(trimmed, out data);
            if (handle == IntPtr.Zero || handle == InvalidFindHandle) return false;
            try {
                return (data.dwReserved0 & IoReparseTagCloudMask) == IoReparseTagCloudExact;
            } finally {
                FindClose(handle);
            }
        }

        // Reject symlinks, junctions and unknown reparse points on export paths, while allowing
        // Windows OneDrive / Cloud Files folders (IO_REPARSE_TAG_CLOUD*) such as Desktop/Documents.
        internal static void NoSymlinkOrJunction(string path) {
            for (string part = Path.GetFullPath(path); !String.IsNullOrEmpty(part); part = Path.GetDirectoryName(part)) {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(part); } catch (FileNotFoundException) { continue; } catch (DirectoryNotFoundException) { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0 && !IsCloudPlaceholderReparsePoint(part)) {
                    throw new InvalidDataException("pack_linked_path");
                }
            }
        }

        internal static string ResolveInstallRoot(string baseDirectory) {
            if (String.IsNullOrWhiteSpace(baseDirectory)) return "";
            string full = Path.GetFullPath(baseDirectory);
            if (File.Exists(Path.Combine(full, "engine", "hid_inventory.py"))) return full;
            string parent = Path.GetFullPath(Path.Combine(full, ".."));
            if (File.Exists(Path.Combine(parent, "engine", "hid_inventory.py"))) return parent;
            return parent;
        }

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
            NoSymlinkOrJunction(target);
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

        internal static ProcessStartInfo CreateFullStdoutStartInfo(string installRoot) {
            if (String.IsNullOrWhiteSpace(installRoot))
                throw new ArgumentException("Install root is required.");
            DevicePackFiles.NoLinks(installRoot);
            string engine = Path.Combine(installRoot, "engine");
            string script = Path.Combine(engine, "hid_inventory.py");
            string interpreter = Path.Combine(engine, "runtime", "python.exe");
            if (!File.Exists(interpreter) || !File.Exists(script))
                throw new FileNotFoundException("The metadata export tool is missing.");
            return new ProcessStartInfo(interpreter,
                "-I -B " + UpdateProcess.Quote(script) + " --stdout") {
                WorkingDirectory = engine,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8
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
            return ExportDetailed(start, null, null).Succeeded;
        }

        static bool LooksLikeWritePermissionFailure(string stderrText) {
            if (String.IsNullOrWhiteSpace(stderrText)) return false;
            return stderrText.IndexOf("PermissionError", StringComparison.OrdinalIgnoreCase) >= 0 ||
                stderrText.IndexOf("WinError 5", StringComparison.OrdinalIgnoreCase) >= 0 ||
                stderrText.IndexOf("WinError 32", StringComparison.OrdinalIgnoreCase) >= 0 ||
                stderrText.IndexOf("Access is denied", StringComparison.OrdinalIgnoreCase) >= 0 ||
                stderrText.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static bool IsLocalDriveFilePath(string path) {
            if (String.IsNullOrWhiteSpace(path) || path.Length < 3 || path[1] != ':' ||
                (path[2] != Path.DirectorySeparatorChar && path[2] != Path.AltDirectorySeparatorChar) ||
                path.IndexOf(':', 2) >= 0)
                return false;
            try {
                string full = Path.GetFullPath(path);
                string driveRoot = Path.GetPathRoot(full);
                if (String.IsNullOrEmpty(driveRoot) || driveRoot.Length != 3 || driveRoot[1] != ':') return false;
                return new DriveInfo(driveRoot).DriveType != DriveType.Network;
            } catch (ArgumentException) {
                return false;
            } catch (IOException) {
                return false;
            }
        }

        static bool TryWriteExportFromHost(string targetPath, string payload, string installRoot, out string writeErrorCode) {
            writeErrorCode = null;
            if (!IsLocalDriveFilePath(targetPath)) {
                writeErrorCode = "invalid_path";
                return false;
            }
            string fullTarget = Path.GetFullPath(targetPath);
            if ((!String.IsNullOrWhiteSpace(installRoot) && Within(fullTarget, installRoot)) || Directory.Exists(fullTarget)) {
                writeErrorCode = "invalid_path";
                return false;
            }
            string dir = Path.GetDirectoryName(fullTarget);
            if (String.IsNullOrEmpty(dir) || !Directory.Exists(dir)) {
                writeErrorCode = "dir_missing";
                return false;
            }
            string tempFile = Path.Combine(dir, ".myfinder-export-" + Guid.NewGuid().ToString("N") + ".tmp");
            try {
                NoSymlinkOrJunction(fullTarget);
                var utf8NoBom = new UTF8Encoding(false);
                byte[] bytes = utf8NoBom.GetBytes(payload.EndsWith("\n", StringComparison.Ordinal) ? payload : (payload + "\n"));
                using (var fs = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush();
                }
                for (int attempt = 0; attempt < 3; attempt++) {
                    try {
                        NoSymlinkOrJunction(fullTarget);
                        AtomicText.ReplaceFile(tempFile, fullTarget);
                        return true;
                    } catch (UnauthorizedAccessException) {
                        if (attempt >= 2) {
                            writeErrorCode = "host_access_denied";
                            return false;
                        }
                        Thread.Sleep(120);
                    } catch (IOException) {
                        if (attempt >= 2) {
                            writeErrorCode = "host_io_error";
                            return false;
                        }
                        Thread.Sleep(120);
                    }
                }
                writeErrorCode = "host_io_error";
                return false;
            } catch (InvalidDataException) {
                writeErrorCode = "linked_path";
                return false;
            } catch (UnauthorizedAccessException) {
                writeErrorCode = "host_access_denied";
                return false;
            } catch (IOException) {
                writeErrorCode = "host_io_error";
                return false;
            } finally {
                try {
                    if (File.Exists(tempFile)) File.Delete(tempFile);
                } catch (IOException) {
                    SafeDiagnostic.Transition("adaptation_export", "tmp_cleanup_skipped");
                } catch (UnauthorizedAccessException) {
                    SafeDiagnostic.Transition("adaptation_export", "tmp_cleanup_denied");
                }
            }
        }

        sealed class BoundedStreamCollector : IDisposable {
            readonly object gate = new object();
            readonly StringBuilder buffer = new StringBuilder();
            readonly ManualResetEventSlim done = new ManualResetEventSlim(false);
            readonly int maxChars;
            readonly bool clearOnError;
            readonly string diagPrefix;
            bool overflowed;
            bool disposed;

            internal BoundedStreamCollector(int maxChars, bool clearOnError, string diagPrefix = null) {
                this.maxChars = Math.Max(0, maxChars);
                this.clearOnError = clearOnError;
                this.diagPrefix = diagPrefix;
            }

            internal bool Overflowed {
                get { lock (gate) return overflowed; }
            }

            internal void Start(StreamReader reader) {
                if (reader == null) {
                    lock (gate) {
                        if (!disposed) {
                            try { done.Set(); } catch (ObjectDisposedException) { SafeDiagnostic.Transition("adaptation_export", "collector_set_disposed"); }
                        }
                    }
                    return;
                }
                try {
                    ThreadPool.QueueUserWorkItem(delegate {
                        try {
                            var chunk = new char[maxChars > 0 ? Math.Min(4096, Math.Max(256, maxChars)) : 1024];
                            int read;
                            while ((read = reader.Read(chunk, 0, chunk.Length)) > 0) {
                                if (maxChars <= 0) continue;
                                lock (gate) {
                                    int rem = maxChars - buffer.Length;
                                    if (read > rem) overflowed = true;
                                    if (rem > 0) {
                                        int take = Math.Min(read, rem);
                                        if (read > rem && take > 0 && Char.IsHighSurrogate(chunk[take - 1])) take--;
                                        if (take > 0) buffer.Append(chunk, 0, take);
                                    }
                                }
                            }
                        } catch (IOException) {
                            if (clearOnError) {
                                lock (gate) buffer.Length = 0;
                            } else if (!String.IsNullOrEmpty(diagPrefix)) {
                                SafeDiagnostic.Transition("adaptation_export", diagPrefix + "_io");
                            }
                        } catch (ObjectDisposedException) {
                            if (clearOnError) {
                                lock (gate) buffer.Length = 0;
                            } else if (!String.IsNullOrEmpty(diagPrefix)) {
                                SafeDiagnostic.Transition("adaptation_export", diagPrefix + "_disposed");
                            }
                        } finally {
                            lock (gate) {
                                if (!disposed) {
                                    try { done.Set(); } catch (ObjectDisposedException) { SafeDiagnostic.Transition("adaptation_export", "collector_set_disposed"); }
                                }
                            }
                        }
                    });
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("adaptation_export", "collector_queue_" + ex.GetType().Name);
                    lock (gate) {
                        if (!disposed) {
                            try { done.Set(); } catch (ObjectDisposedException) { SafeDiagnostic.Transition("adaptation_export", "collector_set_disposed"); }
                        }
                    }
                }
            }

            internal bool Wait(int timeoutMs) {
                try {
                    return done.Wait(timeoutMs);
                } catch (ObjectDisposedException) {
                    return false;
                }
            }

            internal string Snapshot() {
                lock (gate) return buffer.ToString();
            }

            public void Dispose() {
                lock (gate) {
                    if (disposed) return;
                    disposed = true;
                    done.Dispose();
                }
            }
        }

        internal static AdaptationExportResult ExportDetailed(ProcessStartInfo start, string fallbackInstallRoot, string fallbackTargetPath) {
            if (start == null) {
                return new AdaptationExportResult { Succeeded = false, ErrorCode = "null_start", UserMessage = "导出失败，请检查保存位置后重试。" };
            }
            var runStart = new ProcessStartInfo(start.FileName, start.Arguments) {
                WorkingDirectory = start.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8
            };
            string stderrText = "";
            int exitCode = -1;
            bool timedOut = false;
            try {
                using (var child = Process.Start(runStart)) {
                    if (child == null) {
                        SafeDiagnostic.Transition("adaptation_export", "process_null");
                        return new AdaptationExportResult { Succeeded = false, ErrorCode = "process_null", UserMessage = "导出进程启动失败，请检查安全软件拦截或程序文件完整性。" };
                    }
                    using (var errCollector = new BoundedStreamCollector(4096, false, "stderr")) {
                        errCollector.Start(child.StandardError);
                        if (!child.WaitForExit(35000)) {
                            timedOut = true;
                            try { if (!child.HasExited) child.Kill(); } catch (InvalidOperationException) { SafeDiagnostic.Transition("adaptation_export", "kill_race"); } catch (Win32Exception) { SafeDiagnostic.Transition("adaptation_export", "kill_denied"); }
                            errCollector.Wait(500);
                        } else {
                            child.WaitForExit();
                            errCollector.Wait(1500);
                            exitCode = child.ExitCode;
                        }
                        stderrText = errCollector.Snapshot().Trim();
                    }
                }
            } catch (Win32Exception ex) {
                SafeDiagnostic.Transition("adaptation_export", "win32_" + ex.NativeErrorCode);
                return new AdaptationExportResult { Succeeded = false, ErrorCode = "win32_" + ex.NativeErrorCode, UserMessage = "无法启动导出工具（可能被安全软件拦截），请放行后再试。" };
            } catch (InvalidOperationException) {
                SafeDiagnostic.Transition("adaptation_export", "invalid_op");
                return new AdaptationExportResult { Succeeded = false, ErrorCode = "invalid_op", UserMessage = "导出失败，请检查保存位置后重试。" };
            }

            if (!timedOut && exitCode == 0) {
                return new AdaptationExportResult { Succeeded = true, ErrorCode = "ok", UserMessage = "已保存接口资料，请手动附到对应反馈。" };
            }

            if (timedOut) {
                SafeDiagnostic.Transition("adaptation_export", "timeout");
                return new AdaptationExportResult { Succeeded = false, ErrorCode = "timeout", UserMessage = "导出超时（部分外设响应缓慢），请稍后重试。" };
            }

            bool permError = LooksLikeWritePermissionFailure(stderrText);
            SafeDiagnostic.Transition("adaptation_export", "exit_" + exitCode + (permError ? "_perm" : ""));

            // Fallback: if child python.exe failed to write to a protected/sync folder (e.g. Controlled Folder Access
            // or antivirus locking temp dir on Desktop), collect via --stdout and write from host process.
            if (!String.IsNullOrWhiteSpace(fallbackInstallRoot) && !String.IsNullOrWhiteSpace(fallbackTargetPath)) {
                try {
                    var stdoutStart = CreateFullStdoutStartInfo(fallbackInstallRoot);
                    string payload = CollectFullStdout(stdoutStart, 35000);
                    if (!String.IsNullOrWhiteSpace(payload) && payload.StartsWith("{", StringComparison.Ordinal) && payload.EndsWith("}", StringComparison.Ordinal)) {
                        string hostErr;
                        if (TryWriteExportFromHost(fallbackTargetPath, payload, fallbackInstallRoot, out hostErr)) {
                            SafeDiagnostic.Transition("adaptation_export", "fallback_stdout_ok");
                            return new AdaptationExportResult { Succeeded = true, ErrorCode = "fallback_stdout_ok", UserMessage = "已保存接口资料，请手动附到对应反馈。" };
                        }
                        SafeDiagnostic.Transition("adaptation_export", "fallback_" + (hostErr ?? "write_failed"));
                        if (hostErr == "host_access_denied") {
                            return new AdaptationExportResult { Succeeded = false, ErrorCode = hostErr, UserMessage = "保存位置无写入权限或被系统保护拦截，请换到 D 盘等普通目录重试。" };
                        }
                    }
                } catch (InvalidDataException) {
                    SafeDiagnostic.Transition("adaptation_export", "fallback_linked_path");
                } catch (IOException) {
                    SafeDiagnostic.Transition("adaptation_export", "fallback_io");
                } catch (ArgumentException) {
                    SafeDiagnostic.Transition("adaptation_export", "fallback_arg");
                } catch (Win32Exception) {
                    SafeDiagnostic.Transition("adaptation_export", "fallback_win32");
                }
            }

            if (permError) {
                return new AdaptationExportResult { Succeeded = false, ErrorCode = "permission_denied", UserMessage = "保存位置无写入权限或被安全软件/同步盘拦截，请换到 D 盘等普通目录重试。" };
            }
            return new AdaptationExportResult { Succeeded = false, ErrorCode = "exit_" + exitCode, UserMessage = "导出失败（错误码 " + exitCode + "），请更换保存位置或稍后重试。" };
        }

        static string CollectFullStdout(ProcessStartInfo start, int timeoutMs) {
            if (start == null) return null;
            try {
                using (var child = Process.Start(start)) {
                    if (child == null) return null;
                    using (var outCollector = new BoundedStreamCollector(MaxFullExportChars, true))
                    using (var errCollector = new BoundedStreamCollector(0, false, "fallback_stderr")) {
                        outCollector.Start(child.StandardOutput);
                        errCollector.Start(child.StandardError);
                        if (!child.WaitForExit(Math.Max(500, timeoutMs))) {
                            try { if (!child.HasExited) child.Kill(); } catch (InvalidOperationException) { return null; } catch (Win32Exception) { return null; }
                            outCollector.Wait(500);
                            errCollector.Wait(500);
                            return null;
                        }
                        child.WaitForExit();
                        bool drained = outCollector.Wait(1500);
                        errCollector.Wait(500);
                        if (child.ExitCode != 0 || !drained || outCollector.Overflowed) return null;
                        string text = outCollector.Snapshot().TrimStart('\uFEFF').Trim();
                        return text.Length > 0 ? text : null;
                    }
                }
            } catch (Win32Exception) {
                return null;
            } catch (InvalidOperationException) {
                return null;
            } catch (IOException) {
                return null;
            }
        }

        internal static string CollectCompact(ProcessStartInfo start, int timeoutMs = 10000) {
            if (start == null) return null;
            try {
                using (var child = Process.Start(start)) {
                    if (child == null) return null;
                    using (var outCollector = new BoundedStreamCollector(MaxStdoutChars, true)) {
                        outCollector.Start(child.StandardOutput);
                        if (!child.WaitForExit(Math.Max(500, timeoutMs))) {
                            try { if (!child.HasExited) child.Kill(); } catch (InvalidOperationException) { return null; } catch (Win32Exception) { return null; }
                            outCollector.Wait(500);
                            return null;
                        }
                        child.WaitForExit();
                        bool drained = outCollector.Wait(1500);
                        if (child.ExitCode != 0 || !drained || outCollector.Overflowed) return null;
                        string text = outCollector.Snapshot().TrimStart('\uFEFF').Trim();
                        return text.Length > 0 ? text : null;
                    }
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
                string installRoot = ResolveInstallRoot(AppDomain.CurrentDomain.BaseDirectory);
                var start = CreateCompactStartInfo(installRoot, bounded, priorityVidPids);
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

        static readonly TimeSpan RedactRegexTimeout = TimeSpan.FromSeconds(1);

        static bool IsBidiFormatChar(char c) {
            return c == '\u061C' || c == '\u200E' || c == '\u200F' ||
                (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069');
        }

        static bool IsAsciiHex(string s, int start, int length) {
            if (start < 0 || start + length > s.Length) return false;
            for (int k = start; k < start + length; k++) {
                char c = s[k];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        internal static string RedactSensitiveTokens(string value) {
            if (String.IsNullOrEmpty(value)) return value ?? "";
            try {
                // Unicode word boundaries treat adjacent Chinese characters as part of the token.
                const string start = @"(?<![A-Za-z0-9_-])", end = @"(?![A-Za-z0-9_-])";
                const string credential = @"[A-Za-z0-9._~+/\-]+=*";
                // PEM private keys (complete block or bare header).
                value = Regex.Replace(value, @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|$)", "[redacted-token]", RegexOptions.CultureInvariant, RedactRegexTimeout);
                // Preserve Authorization header name so diagnostics keep context while erasing credentials.
                value = Regex.Replace(value, start +
                    @"((?i:Authorization)\s*[:=：]\s*)(?:(?i:Bearer|Basic|Token)\s+)?" +
                    credential + end, "$1[redacted-token]", RegexOptions.CultureInvariant, RedactRegexTimeout);
                // Bare Bearer (including whitespace, folded line, %20 or + encoded).
                value = Regex.Replace(value, start +
                    @"(?i:Bearer)(?:(?:\s+|%20|\+)+|\s*[:=：]\s*)" +
                    credential + end, "[redacted-token]", RegexOptions.CultureInvariant, RedactRegexTimeout);
                // URL-encoded Authorization%3A%20Bearer%20... and nested token%3D...
                value = Regex.Replace(value, @"(?i)(Authorization%3A(?:%20|\+)*(?:(?:Bearer|Basic|Token)(?:%20|\+)+)?|token%3D)[A-Za-z0-9._~%\-]+", "[redacted-token]", RegexOptions.CultureInvariant, RedactRegexTimeout);
                // Sensitive HTTP headers (Cookie, Set-Cookie, X-Api-Key), at line start or inline.
                value = Regex.Replace(value, @"(?i)(?<![A-Za-z0-9_-])((?:Set-Cookie|Cookie|X-Api-Key)\s*[:=：]\s*)[^\r\n]+", "$1[redacted-token]", RegexOptions.CultureInvariant, RedactRegexTimeout);
                // Query/assignment secrets (presigned URLs, OAuth tokens, passwords, generic auth).
                value = Regex.Replace(value, @"(?i)((?:^|[?&;\s])(?:X-Amz-(?:Signature|Credential|Security-Token)|X-Goog-Signature|sig|Signature|Key-Pair-Id|token|access_token|password|auth)=)[^&\s""'#]+", "$1[redacted-token]", RegexOptions.CultureInvariant, RedactRegexTimeout);
                // Project codes (plain & URL-encoded dashes), GitHub tokens, sk- keys.
                value = Regex.Replace(value, start +
                    @"(?:(?i:MF-SUP1|MF-LEASE1)\.[A-Za-z0-9._-]+|(?i:MFQQ|MF2F)(?:-|%2D)[A-Za-z0-9]+(?:(?:-|%2D)[A-Za-z0-9]+)*|gh[pousr]_[A-Za-z0-9_-]+|github_pat_[A-Za-z0-9_-]+|sk-[A-Za-z0-9_-]{6,})" +
                    end, "[redacted-token]", RegexOptions.CultureInvariant, RedactRegexTimeout);
                return value;
            } catch (RegexMatchTimeoutException) {
                return "[redacted]";
            }
        }

        static string RedactValueString(string value) {
            if (String.IsNullOrEmpty(value)) return value ?? "";
            try {
                value = Regex.Replace(value, @"(?i)(?:[a-z]:[\\/]|\\\\|(?:hid|usb|bthenum|bthledevice)[\\#]|(?<!\w)/(?:[^\s/]+/))[^\r\n""']*", "[path]", RegexOptions.None, RedactRegexTimeout);
                value = RedactSensitiveTokens(value);
                value = Regex.Replace(value, @"(?i)(?:\b(?:serial(?:[_ -]?number)?|s/n|sn|physical[_ -]?id|process[_ -]?id|(?<!VID:)pid|instance[_ -]?(?:id|time)|endpoint[_ -]?(?:id|name))\b|序列号|进程号)(?:\s*[:=#：]\s*|\s+)(?:""[^""]*""|'[^']*'|[^\s]+)", "[private]", RegexOptions.None, RedactRegexTimeout);
                value = Regex.Replace(value, @"(?i)\bdevice-[a-f0-9]{24}\b|\b[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\b|\b(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}\b|\b\d{4}-\d{2}-\d{2}T\S+", "[device]", RegexOptions.None, RedactRegexTimeout);
            } catch (RegexMatchTimeoutException) {
                value = "[redacted]";
            }
            var clean = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++) {
                char ch = value[i];
                if (Char.IsHighSurrogate(ch)) {
                    if (i + 1 < value.Length && Char.IsLowSurrogate(value[i + 1])) {
                        clean.Append(ch);
                        clean.Append(value[++i]);
                    }
                    continue;
                }
                if (Char.IsLowSurrogate(ch) || IsBidiFormatChar(ch)) continue;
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
                    else if (next == 'u' && i + 4 < rawInner.Length && IsAsciiHex(rawInner, i + 1, 4)) {
                        int code = Int32.Parse(rawInner.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        char decoded = (char)code;
                        i += 4;
                        if (Char.IsHighSurrogate(decoded)) {
                            if (i + 6 < rawInner.Length && rawInner[i + 1] == '\\' && rawInner[i + 2] == 'u' && IsAsciiHex(rawInner, i + 3, 4)) {
                                int lowCode = Int32.Parse(rawInner.Substring(i + 3, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                                char low = (char)lowCode;
                                if (Char.IsLowSurrogate(low)) {
                                    sb.Append(decoded);
                                    sb.Append(low);
                                    i += 6;
                                    continue;
                                }
                            }
                            sb.Append('\uFFFD');
                        } else if (Char.IsLowSurrogate(decoded)) {
                            sb.Append('\uFFFD');
                        } else {
                            sb.Append(decoded);
                        }
                    } else if (next == 'u') {
                        sb.Append("\\u");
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
                if (Char.IsHighSurrogate(c)) {
                    if (i + 1 < value.Length && Char.IsLowSurrogate(value[i + 1])) {
                        sb.Append(c);
                        sb.Append(value[++i]);
                    }
                    continue;
                }
                if (Char.IsLowSurrogate(c) || IsBidiFormatChar(c)) continue;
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
                    return null;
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
