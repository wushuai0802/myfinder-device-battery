using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace MyFinderLauncher {
    internal enum LauncherDecisionKind {
        LaunchLocal,
        OfferInstalledCopy,
        BlockedTransient,
        IncompletePayload
    }

    internal sealed class LauncherDecision {
        internal LauncherDecisionKind Kind;
        internal string TargetExecutable;
        internal string WorkingDirectory;
        internal string ForwardArguments;
        internal string MissingSummary;
    }

    internal static class LauncherPolicy {
        internal const string PreserveAssetsNotice = "✓ 自动保留全部自定义设备真机图、电量历史、个人设置与支持者勋章";
        internal const string AppExecutableRelative = @"outputs\AtkMouseBattery.exe";
        internal const string EngineServerRelative = @"engine\server.py";
        internal const string EnginePythonRelative = @"engine\runtime\python.exe";
        internal const string DefaultInstalledRelative = @"Programs\MyFinderDeviceBattery\outputs\AtkMouseBattery.exe";
        internal const string DataFolderName = "MyFinderDeviceBattery";
        internal const string InstallReceiptName = "install.json";
        internal const string CurrentPointerName = "current.json";
        internal const string SlotJournalName = "slot-journal.json";
        internal const string AppIdValue = "myfinder-device-battery";

        // 与 scripts/Diagnostics.cs 中 TransientLocation 规则完全一致，严禁删除 MOTW (Zone.Identifier)。
        static readonly string[] TransientMarkers = {
            @"\appdata\local\temp\",
            @"\windows\temp\",
            @"\inetcache\",
            @"\temporary internet files\",
            @"\content.ie5\"
        };

        static readonly Regex ArchivePreviewRegex = new Regex(
            @"\\temp\\(?:7z[a-z][0-9a-f]{4,}|rar\$[a-z]{2,4}[0-9]+(?:\.[0-9]+)?|wz[0-9a-f]{2,}|bandizip|360zip|haozip|peazip)[^\\]*\\",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex InstallDirectoryJsonRegex = new Regex(
            "\"InstallDirectory\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)+)\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex SlotNameRegex = new Regex(
            @"\Aapp-(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-beta\.(0|[1-9][0-9]*))?\z",
            RegexOptions.CultureInvariant);

        internal static bool IsValidSlotName(string slotName) {
            return !String.IsNullOrEmpty(slotName) && SlotNameRegex.IsMatch(slotName);
        }

        internal static string TryReadJsonStringField(string raw, string fieldName) {
            if (String.IsNullOrEmpty(raw) || String.IsNullOrEmpty(fieldName)) return null;
            string pattern = "\"" + Regex.Escape(fieldName) + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"";
            var match = Regex.Match(raw, pattern, RegexOptions.CultureInvariant);
            if (!match.Success) return null;
            return UnescapeJsonString(match.Groups[1].Value);
        }

        static string TryReadSmallJsonFile(string path) {
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(path) || HasReparsePoint(path)) return null;
            try {
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > 65536) return null;
                return File.ReadAllText(path, Encoding.UTF8);
            } catch (Exception ex) {
                Debug.WriteLine("LauncherPolicy.TryReadSmallJsonFile: " + ex.GetType().Name);
                return null;
            }
        }

        static int CompareSlotVersionDesc(string a, string b) {
            Match ma = SlotNameRegex.Match(a ?? "");
            Match mb = SlotNameRegex.Match(b ?? "");
            if (!ma.Success || !mb.Success) return String.CompareOrdinal(b ?? "", a ?? "");
            int majA = Int32.Parse(ma.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            int majB = Int32.Parse(mb.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            int cmp = majB.CompareTo(majA);
            if (cmp != 0) return cmp;
            int minA = Int32.Parse(ma.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            int minB = Int32.Parse(mb.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            cmp = minB.CompareTo(minA);
            if (cmp != 0) return cmp;
            int patA = Int32.Parse(ma.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
            int patB = Int32.Parse(mb.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
            cmp = patB.CompareTo(patA);
            if (cmp != 0) return cmp;
            bool betaA = ma.Groups[4].Success;
            bool betaB = mb.Groups[4].Success;
            if (!betaA && !betaB) return 0;
            if (!betaA) return -1;
            if (!betaB) return 1;
            int bA = Int32.Parse(ma.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture);
            int bB = Int32.Parse(mb.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture);
            return bB.CompareTo(bA);
        }

        static void AddSlotCandidate(List<string> ordered, HashSet<string> seen, string slotName) {
            if (!IsValidSlotName(slotName)) return;
            if (seen.Add(slotName)) ordered.Add(slotName);
        }

        static bool IsSlotComplete(string rootDirectory, string slotName) {
            if (!IsValidSlotName(slotName)) return false;
            string slotDir = Path.Combine(rootDirectory, slotName);
            if (!Directory.Exists(slotDir) || HasReparsePoint(slotDir)) return false;
            return FindMissingPayloadItems(slotDir).Length == 0;
        }

        internal static string TryResolveSlotExecutable(string rootDirectory) {
            if (String.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory)) return null;
            string pointerPath = Path.Combine(rootDirectory, CurrentPointerName);
            if (!File.Exists(pointerPath) || HasReparsePoint(pointerPath)) return null;

            string pointerRaw = TryReadSmallJsonFile(pointerPath);
            string appId = TryReadJsonStringField(pointerRaw, "appId");
            bool pointerValid = !String.IsNullOrEmpty(pointerRaw) && String.Equals(appId, AppIdValue, StringComparison.Ordinal);
            string activeSlot = pointerValid ? TryReadJsonStringField(pointerRaw, "activeSlot") : null;
            string pointerPrev = pointerValid ? TryReadJsonStringField(pointerRaw, "previousSlot") : null;

            string journalRaw = TryReadSmallJsonFile(Path.Combine(rootDirectory, SlotJournalName));
            string journalState = TryReadJsonStringField(journalRaw, "state");
            string journalTarget = TryReadJsonStringField(journalRaw, "targetSlot");
            string journalPrev = TryReadJsonStringField(journalRaw, "previousSlot");

            var ordered = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool preferJournalPrev = String.Equals(journalState, "switching", StringComparison.Ordinal)
                && IsValidSlotName(journalTarget)
                && String.Equals(activeSlot, journalTarget, StringComparison.Ordinal)
                && !IsSlotComplete(rootDirectory, journalTarget);

            if (preferJournalPrev) {
                AddSlotCandidate(ordered, seen, journalPrev);
                AddSlotCandidate(ordered, seen, pointerPrev);
                AddSlotCandidate(ordered, seen, activeSlot);
            } else {
                AddSlotCandidate(ordered, seen, activeSlot);
                AddSlotCandidate(ordered, seen, pointerPrev);
                AddSlotCandidate(ordered, seen, journalPrev);
            }

            try {
                var discovered = new List<string>();
                foreach (string dir in Directory.GetDirectories(rootDirectory, "app-*")) {
                    string name = Path.GetFileName(dir);
                    if (IsValidSlotName(name) && !HasReparsePoint(dir)) discovered.Add(name);
                }
                discovered.Sort(CompareSlotVersionDesc);
                for (int i = 0; i < discovered.Count; i++) {
                    AddSlotCandidate(ordered, seen, discovered[i]);
                }
            } catch (Exception ex) {
                Debug.WriteLine("LauncherPolicy.TryResolveSlotExecutable(scan): " + ex.GetType().Name);
            }

            for (int i = 0; i < ordered.Count; i++) {
                if (IsSlotComplete(rootDirectory, ordered[i])) {
                    return Path.GetFullPath(Path.Combine(rootDirectory, ordered[i], AppExecutableRelative));
                }
            }

            if (FindMissingPayloadItems(rootDirectory).Length == 0) {
                return Path.GetFullPath(Path.Combine(rootDirectory, AppExecutableRelative));
            }
            return null;
        }

        static readonly string[] OfflineSubcommands = {
            "--audio-broker",
            "--exit",
            "--package-smoke",
            "--preview",
            "--verify-update-package",
            "--verify-unpacked-package",
            "--verify-local-zip",
            "--validate-update-directory",
            "--validate-update-archive"
        };

        internal static bool IsTransientPath(string executablePath, string tempDirectory) {
            if (String.IsNullOrWhiteSpace(executablePath)) return false;
            string full;
            try {
                full = Path.GetFullPath(executablePath.Trim());
            } catch (Exception ex) {
                Debug.WriteLine("LauncherPolicy.IsTransientPath: " + ex.GetType().Name);
                return false;
            }
            string probe = full.Replace('/', '\\');
            if (!probe.EndsWith("\\", StringComparison.Ordinal)) probe += "\\";
            if (!String.IsNullOrWhiteSpace(tempDirectory)) {
                try {
                    string temp = Path.GetFullPath(tempDirectory.Trim()).Replace('/', '\\').TrimEnd('\\') + "\\";
                    if (probe.StartsWith(temp, StringComparison.OrdinalIgnoreCase)) return true;
                } catch (Exception ex) {
                    Debug.WriteLine("LauncherPolicy.IsTransientPath(temp): " + ex.GetType().Name);
                }
            }
            for (int i = 0; i < TransientMarkers.Length; i++) {
                if (probe.IndexOf(TransientMarkers[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return ArchivePreviewRegex.IsMatch(probe);
        }

        internal static bool HasReparsePoint(string path) {
            if (String.IsNullOrWhiteSpace(path)) return true;
            try {
                string full = Path.GetFullPath(path);
                string root = (Path.GetPathRoot(full) ?? "").TrimEnd('\\', '/');
                for (string cursor = full.TrimEnd('\\', '/'); !String.IsNullOrEmpty(cursor) && !String.Equals(cursor, root, StringComparison.OrdinalIgnoreCase);) {
                    if (File.Exists(cursor) || Directory.Exists(cursor)) {
                        if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0) return true;
                    }
                    string parent = Path.GetDirectoryName(cursor);
                    if (String.IsNullOrEmpty(parent) || String.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase)) break;
                    cursor = parent.TrimEnd('\\', '/');
                }
                return false;
            } catch (Exception ex) {
                Debug.WriteLine("LauncherPolicy.HasReparsePoint: " + ex.GetType().Name);
                return true;
            }
        }

        internal static string[] FindMissingPayloadItems(string rootDirectory) {
            var missing = new List<string>();
            if (String.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory)) {
                missing.Add(AppExecutableRelative);
                missing.Add(EngineServerRelative);
                missing.Add(EnginePythonRelative);
                return missing.ToArray();
            }
            string[] required = { AppExecutableRelative, EngineServerRelative, EnginePythonRelative };
            for (int i = 0; i < required.Length; i++) {
                string full = Path.Combine(rootDirectory, required[i]);
                if (!File.Exists(full) || HasReparsePoint(full)) {
                    missing.Add(required[i]);
                }
            }
            return missing.ToArray();
        }

        internal static string TryReadReceiptInstallDirectory(string receiptPath) {
            if (String.IsNullOrWhiteSpace(receiptPath) || !File.Exists(receiptPath) || HasReparsePoint(receiptPath)) return null;
            try {
                var info = new FileInfo(receiptPath);
                if (info.Length <= 0 || info.Length > 2097152) return null;
                string raw = File.ReadAllText(receiptPath, Encoding.UTF8);
                var match = InstallDirectoryJsonRegex.Match(raw);
                if (!match.Success) return null;
                string unescaped = UnescapeJsonString(match.Groups[1].Value);
                if (String.IsNullOrWhiteSpace(unescaped) || !Path.IsPathRooted(unescaped)) return null;
                return Path.GetFullPath(unescaped);
            } catch (Exception ex) {
                Debug.WriteLine("LauncherPolicy.TryReadReceiptInstallDirectory: " + ex.GetType().Name);
                return null;
            }
        }

        static string UnescapeJsonString(string value) {
            if (String.IsNullOrEmpty(value)) return value;
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++) {
                char c = value[i];
                if (c == '\\' && i + 1 < value.Length) {
                    char next = value[++i];
                    if (next == '\\') sb.Append('\\');
                    else if (next == '"') sb.Append('"');
                    else if (next == '/') sb.Append('/');
                    else if (next == 'u' && i + 4 < value.Length) {
                        int code;
                        if (Int32.TryParse(value.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out code)) {
                            sb.Append((char)code);
                            i += 4;
                        }
                    } else {
                        sb.Append(next);
                    }
                } else {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        internal static string FindInstalledCopy(string dataDirectory, string localAppDataDirectory, string tempDirectory) {
            var candidates = new List<string>();
            if (!String.IsNullOrWhiteSpace(dataDirectory)) {
                string receiptRoot = TryReadReceiptInstallDirectory(Path.Combine(dataDirectory, InstallReceiptName));
                if (!String.IsNullOrWhiteSpace(receiptRoot)) {
                    candidates.Add(receiptRoot);
                }
            }
            if (!String.IsNullOrWhiteSpace(localAppDataDirectory)) {
                candidates.Add(Path.Combine(localAppDataDirectory, @"Programs\MyFinderDeviceBattery"));
            }
            for (int i = 0; i < candidates.Count; i++) {
                string root = candidates[i];
                if (String.IsNullOrWhiteSpace(root)) continue;
                string slotExe = TryResolveSlotExecutable(root);
                if (!String.IsNullOrEmpty(slotExe) && !IsTransientPath(slotExe, tempDirectory)) {
                    return Path.GetFullPath(slotExe);
                }
                string exe = Path.Combine(root, AppExecutableRelative);
                if (IsTransientPath(exe, tempDirectory)) continue;
                if (FindMissingPayloadItems(root).Length == 0) {
                    return Path.GetFullPath(exe);
                }
            }
            return null;
        }

        internal static bool IsOfflineSubcommand(string[] args) {
            if (args == null || args.Length == 0 || String.IsNullOrEmpty(args[0])) return false;
            for (int i = 0; i < OfflineSubcommands.Length; i++) {
                if (String.Equals(args[0], OfflineSubcommands[i], StringComparison.Ordinal)) return true;
            }
            return false;
        }

        internal static string QuoteArgument(string value) {
            if (value == null) return "\"\"";
            if (value.Length > 0 && value.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return value;
            var sb = new StringBuilder("\"");
            int slashes = 0;
            for (int i = 0; i < value.Length; i++) {
                char c = value[i];
                if (c == '\\') {
                    slashes++;
                    continue;
                }
                if (c == '"') {
                    sb.Append('\\', slashes * 2 + 1);
                    sb.Append('"');
                } else {
                    sb.Append('\\', slashes);
                    sb.Append(c);
                }
                slashes = 0;
            }
            sb.Append('\\', slashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        internal static string BuildForwardArguments(string[] incomingArgs) {
            var list = new List<string>();
            bool hasShow = false;
            bool hasTakeover = false;
            bool silent = false;
            bool offline = IsOfflineSubcommand(incomingArgs);
            if (incomingArgs != null) {
                for (int i = 0; i < incomingArgs.Length; i++) {
                    string arg = incomingArgs[i];
                    if (String.IsNullOrEmpty(arg)) continue;
                    if (String.Equals(arg, "--silent", StringComparison.Ordinal) || String.Equals(arg, "--quiet", StringComparison.Ordinal)) {
                        silent = true;
                        continue;
                    }
                    if (String.Equals(arg, "--show", StringComparison.Ordinal) || String.Equals(arg, "--show-updated", StringComparison.Ordinal)) hasShow = true;
                    if (String.Equals(arg, "--takeover", StringComparison.Ordinal)) hasTakeover = true;
                    list.Add(arg);
                }
            }
            if (!offline && !silent) {
                if (!hasShow) list.Add("--show");
                if (!hasTakeover) list.Add("--takeover");
            }
            var parts = new string[list.Count];
            for (int i = 0; i < list.Count; i++) parts[i] = QuoteArgument(list[i]);
            return String.Join(" ", parts);
        }

        internal static LauncherDecision Decide(string launcherExecutablePath, string[] args, string tempDirectory, string dataDirectory, string localAppDataDirectory) {
            string forwardArgs = BuildForwardArguments(args);
            string launcherFull = String.IsNullOrWhiteSpace(launcherExecutablePath) ? "" : Path.GetFullPath(launcherExecutablePath);
            string rootDirectory = String.IsNullOrEmpty(launcherFull) ? "" : Path.GetDirectoryName(launcherFull);

            if (IsTransientPath(launcherFull, tempDirectory)) {
                string installedExe = FindInstalledCopy(dataDirectory, localAppDataDirectory, tempDirectory);
                if (!String.IsNullOrEmpty(installedExe)) {
                    return new LauncherDecision {
                        Kind = LauncherDecisionKind.OfferInstalledCopy,
                        TargetExecutable = installedExe,
                        WorkingDirectory = Path.GetDirectoryName(installedExe),
                        ForwardArguments = forwardArgs
                    };
                }
                return new LauncherDecision {
                    Kind = LauncherDecisionKind.BlockedTransient,
                    ForwardArguments = forwardArgs
                };
            }

            if (!String.IsNullOrWhiteSpace(rootDirectory) && File.Exists(Path.Combine(rootDirectory, CurrentPointerName))) {
                string slotExe = TryResolveSlotExecutable(rootDirectory);
                if (!String.IsNullOrEmpty(slotExe)) {
                    return new LauncherDecision {
                        Kind = LauncherDecisionKind.LaunchLocal,
                        TargetExecutable = slotExe,
                        WorkingDirectory = Path.GetDirectoryName(slotExe),
                        ForwardArguments = forwardArgs
                    };
                }
                return new LauncherDecision {
                    Kind = LauncherDecisionKind.IncompletePayload,
                    MissingSummary = CurrentPointerName + " / " + AppExecutableRelative
                };
            }

            string[] missing = FindMissingPayloadItems(rootDirectory);
            if (missing.Length > 0) {
                return new LauncherDecision {
                    Kind = LauncherDecisionKind.IncompletePayload,
                    MissingSummary = String.Join("、", missing)
                };
            }

            string localExe = Path.GetFullPath(Path.Combine(rootDirectory, AppExecutableRelative));
            return new LauncherDecision {
                Kind = LauncherDecisionKind.LaunchLocal,
                TargetExecutable = localExe,
                WorkingDirectory = Path.GetDirectoryName(localExe),
                ForwardArguments = forwardArgs
            };
        }
    }

    static class Program {
        const string DialogTitle = "MyFinder 设备电量";

        [STAThread]
        static int Main(string[] args) {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string launcherPath = Assembly.GetExecutingAssembly().Location;
            if (String.IsNullOrWhiteSpace(launcherPath)) {
                launcherPath = Application.ExecutablePath;
            }
            string tempDir = SafeGetTempPath();
            string localAppData = SafeGetLocalAppData();
            string dataDir = Environment.GetEnvironmentVariable("MYFINDER_DATA_DIR");
            if (String.IsNullOrWhiteSpace(dataDir) && !String.IsNullOrWhiteSpace(localAppData)) {
                dataDir = Path.Combine(localAppData, LauncherPolicy.DataFolderName);
            }

            LauncherDecision decision = LauncherPolicy.Decide(launcherPath, args, tempDir, dataDir, localAppData);
            switch (decision.Kind) {
                case LauncherDecisionKind.LaunchLocal:
                    return StartTargetAndExit(decision.TargetExecutable, decision.WorkingDirectory, decision.ForwardArguments);

                case LauncherDecisionKind.OfferInstalledCopy: {
                    string msg =
                        "检测到您正在压缩软件的临时预览目录中直接运行，关闭压缩包后临时文件会被清空。\n\n" +
                        "本机已安装正式版：\n" + decision.TargetExecutable + "\n\n" +
                        "是否立即唤起已安装的正式版？（无需重复解压）\n\n" +
                        LauncherPolicy.PreserveAssetsNotice;
                    DialogResult choice = MessageBox.Show(msg, DialogTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1);
                    if (choice == DialogResult.Yes) {
                        return StartTargetAndExit(decision.TargetExecutable, decision.WorkingDirectory, decision.ForwardArguments);
                    }
                    return 0;
                }

                case LauncherDecisionKind.BlockedTransient: {
                    string msg =
                        "请先将压缩包完整解压到普通文件夹（例如桌面或 D:\\MyFinderDeviceBattery），再双击运行「MyFinder Device Battery.exe」。\n\n" +
                        "在压缩软件中直接双击预览只释放单个文件，缺少读取引擎与依赖文件，且退出压缩软件后会被清理。\n\n" +
                        LauncherPolicy.PreserveAssetsNotice;
                    MessageBox.Show(msg, DialogTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 2;
                }

                case LauncherDecisionKind.IncompletePayload:
                default: {
                    string msg =
                        "当前目录缺少必要程序文件，可能尚未完整解压压缩包：\n" +
                        (decision.MissingSummary ?? LauncherPolicy.AppExecutableRelative) + "\n\n" +
                        "请将完整发行压缩包解压到同一目录后再运行「MyFinder Device Battery.exe」。\n\n" +
                        LauncherPolicy.PreserveAssetsNotice;
                    MessageBox.Show(msg, DialogTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 3;
                }
            }
        }

        static int StartTargetAndExit(string executablePath, string workingDirectory, string arguments) {
            try {
                var startInfo = new ProcessStartInfo {
                    FileName = executablePath,
                    Arguments = arguments ?? "",
                    WorkingDirectory = String.IsNullOrWhiteSpace(workingDirectory) ? Path.GetDirectoryName(executablePath) : workingDirectory,
                    UseShellExecute = false
                };
                using (Process process = Process.Start(startInfo)) {
                    if (process == null) {
                        MessageBox.Show("无法启动主程序：" + executablePath, DialogTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return 4;
                    }
                }
                // 交接后立即退出，0 常驻启动器进程。
                return 0;
            } catch (Exception ex) {
                MessageBox.Show(
                    "启动主程序失败（" + ex.GetType().Name + "）：\n" + ex.Message + "\n\n请确认安全软件未拦截 " + executablePath + "。",
                    DialogTitle,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return 4;
            }
        }

        static string SafeGetTempPath() {
            try { return Path.GetTempPath(); }
            catch (Exception ex) { Debug.WriteLine("SafeGetTempPath: " + ex.GetType().Name); return null; }
        }

        static string SafeGetLocalAppData() {
            try { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); }
            catch (Exception ex) { Debug.WriteLine("SafeGetLocalAppData: " + ex.GetType().Name); return null; }
        }
    }
}
