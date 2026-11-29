using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class SkinPluginEntry {
        internal string FileName;
        internal string DisplayName;
        internal bool IsUserCustom;
    }

    // Zero-coupling companion process launcher & IPC bridge for plugins/transparent-skin-widget.
    // Never links plugin assemblies in-process; communicates only via CLI launch + Win32 named messages.
    internal static class SkinPluginLauncher {
        const int HWND_BROADCAST = 0xFFFF;
        const string SingleInstanceMutexName = @"Local\MyFinderSkinWidget_SingleInstance";

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        static readonly uint RescueMsg = RegisterWindowMessage("MyFinderSkinWidget_Rescue");
        static readonly uint ExitMsg = RegisterWindowMessage("MyFinderSkinWidget_Exit");

        static readonly Regex SkinNameRegex = new Regex("\"name\"\\s*:\\s*\"([^\"\\\\]{1,48})\"", RegexOptions.Compiled);
        static readonly Regex SelectedSkinRegex = new Regex("\"SkinName\"\\s*:\\s*\"([^\"\\\\]{1,80})\"", RegexOptions.Compiled);
        static readonly Regex SafeSkinFileRegex = new Regex(@"^[\w\-][\w\-\. ]{0,74}\.json\z", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex ReservedDeviceRegex = new Regex(@"^(con|prn|aux|nul|com[1-9]|lpt[1-9])\z", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Deterministic test seams (null in production)
        internal static Func<string> ExecutableOverride;
        internal static Func<bool> RunningStateOverride;
        internal static Func<string> UserSkinsDirectoryOverride;
        internal static Func<string> SettingsPathOverride;
        internal static Action<string, string> LaunchActionOverride;
        internal static Action RescueActionOverride;
        internal static Action ExitActionOverride;
        internal static Action<string> OpenFolderActionOverride;

        internal static string DefaultUserRoot {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyFinderSkinWidget"); }
        }

        internal static string UserSkinsDirectory {
            get { return UserSkinsDirectoryOverride != null ? UserSkinsDirectoryOverride() : Path.Combine(DefaultUserRoot, "skins"); }
        }

        internal static string PluginSettingsPath {
            get { return SettingsPathOverride != null ? SettingsPathOverride() : Path.Combine(DefaultUserRoot, "settings.json"); }
        }

        static bool IsRunningElevated() {
            try {
                using (var id = WindowsIdentity.GetCurrent()) {
                    return id != null && new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "elevated_check_error:" + ex.GetType().Name);
                return true;
            }
        }

        internal static string FindExecutable(string baseDirectory = null) {
            if (ExecutableOverride != null) return ExecutableOverride();
            string baseDir = String.IsNullOrWhiteSpace(baseDirectory) ? AppDomain.CurrentDomain.BaseDirectory : baseDirectory;
            var candidates = new List<string>();
            try {
                string fullBase = Path.GetFullPath(baseDir).TrimEnd('\\', '/');
                candidates.Add(Path.Combine(fullBase, @"plugins\transparent-skin-widget\MyFinderSkinWidget.exe"));
                candidates.Add(Path.Combine(fullBase, @"plugins\transparent-skin-widget\dist\MyFinderSkinWidget.exe"));
                // Support standard layout where AtkMouseBattery.exe resides in <root>\outputs\
                if (String.Equals(Path.GetFileName(fullBase), "outputs", StringComparison.OrdinalIgnoreCase)) {
                    string parent = Path.GetDirectoryName(fullBase);
                    if (!String.IsNullOrEmpty(parent)) {
                        candidates.Add(Path.Combine(parent, @"plugins\transparent-skin-widget\MyFinderSkinWidget.exe"));
                        candidates.Add(Path.Combine(parent, @"plugins\transparent-skin-widget\dist\MyFinderSkinWidget.exe"));
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "find_exe_path_error:" + ex.GetType().Name);
            }
            // Never launch from user-writable LocalAppData when main process is elevated (prevents privilege escalation)
            if (!IsRunningElevated()) {
                candidates.Add(Path.Combine(DefaultUserRoot, "MyFinderSkinWidget.exe"));
            }

            for (int i = 0; i < candidates.Count; i++) {
                if (File.Exists(candidates[i])) return candidates[i];
            }
            return null;
        }

        internal static bool IsRunning() {
            if (RunningStateOverride != null) return RunningStateOverride();
            Mutex existing = null;
            try {
                if (Mutex.TryOpenExisting(SingleInstanceMutexName, MutexRights.Synchronize, out existing)) {
                    return true;
                }
                return false;
            } catch (UnauthorizedAccessException) {
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "mutex_probe_error:" + ex.GetType().Name);
                return false;
            } finally {
                if (existing != null) existing.Dispose();
            }
        }

        internal static bool IsSafeSkinFileName(string name) {
            if (String.IsNullOrEmpty(name) || name.Length > 80) return false;
            if (!SafeSkinFileRegex.IsMatch(name) || name.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
            if (String.Equals(name, "skin.schema.json", StringComparison.OrdinalIgnoreCase)) return false;
            string stem = name.Split('.')[0].Trim();
            if (stem.Length == 0 || ReservedDeviceRegex.IsMatch(stem)) return false;
            return true;
        }

        internal static string ReadSelectedSkinName() {
            string path = PluginSettingsPath;
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "glass-minimal.json";
            try {
                string text = File.ReadAllText(path, Encoding.UTF8);
                var m = SelectedSkinRegex.Match(text);
                if (m.Success && IsSafeSkinFileName(m.Groups[1].Value)) {
                    return m.Groups[1].Value;
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "read_settings_error:" + ex.GetType().Name);
            }
            return "glass-minimal.json";
        }

        internal static List<SkinPluginEntry> DiscoverSkins(string executablePath) {
            var list = new List<SkinPluginEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectDirectorySkins(UserSkinsDirectory, true, seen, list);
            if (!String.IsNullOrWhiteSpace(executablePath)) {
                string exeDir = Path.GetDirectoryName(executablePath);
                if (!String.IsNullOrEmpty(exeDir)) {
                    CollectDirectorySkins(Path.Combine(exeDir, "skins"), false, seen, list);
                }
            }
            list.Sort(delegate(SkinPluginEntry a, SkinPluginEntry b) {
                int rankA = BuiltInOrder(a.FileName);
                int rankB = BuiltInOrder(b.FileName);
                if (rankA != rankB) return rankA.CompareTo(rankB);
                return StringComparer.OrdinalIgnoreCase.Compare(a.FileName, b.FileName);
            });
            return list;
        }

        static int BuiltInOrder(string fileName) {
            if (String.Equals(fileName, "glass-minimal.json", StringComparison.OrdinalIgnoreCase)) return 0;
            if (String.Equals(fileName, "neon-hud-rings.json", StringComparison.OrdinalIgnoreCase)) return 1;
            if (String.Equals(fileName, "vertical-bars-card.json", StringComparison.OrdinalIgnoreCase)) return 2;
            if (String.Equals(fileName, "desktop-corner-grid.json", StringComparison.OrdinalIgnoreCase)) return 3;
            return 100;
        }

        static void CollectDirectorySkins(string dir, bool isUser, HashSet<string> seen, List<SkinPluginEntry> list) {
            if (String.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            try {
                string[] files = Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly);
                for (int i = 0; i < files.Length; i++) {
                    string file = Path.GetFileName(files[i]);
                    if (!IsSafeSkinFileName(file) || !seen.Add(file)) continue;
                    string label = ReadFriendlySkinName(files[i], Path.GetFileNameWithoutExtension(file));
                    list.Add(new SkinPluginEntry { FileName = file, DisplayName = label, IsUserCustom = isUser });
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "discover_skins_error:" + ex.GetType().Name);
            }
        }

        static string ReadFriendlySkinName(string path, string fallback) {
            try {
                var fi = new FileInfo(path);
                if (fi.Length > 0 && fi.Length <= 262144) {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(fs, Encoding.UTF8)) {
                        char[] head = new char[512];
                        int n = reader.Read(head, 0, head.Length);
                        string snippet = new string(head, 0, n);
                        var m = SkinNameRegex.Match(snippet);
                        if (m.Success && !String.IsNullOrWhiteSpace(m.Groups[1].Value)) {
                            return m.Groups[1].Value.Trim();
                        }
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "read_skin_name_error:" + ex.GetType().Name);
            }
            return fallback;
        }

        internal static bool LaunchOrSwitchSkin(string executablePath, string skinFileName, out string error) {
            error = null;
            if (!String.IsNullOrEmpty(skinFileName) && !IsSafeSkinFileName(skinFileName)) {
                error = "非法皮肤文件名";
                return false;
            }
            string safeSkin = String.IsNullOrEmpty(skinFileName) ? null : skinFileName;
            if (LaunchActionOverride != null) {
                LaunchActionOverride(executablePath, safeSkin);
                return true;
            }
            if (String.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath)) {
                error = "未找到透明皮肤插件程序（MyFinderSkinWidget.exe）";
                return false;
            }
            try {
                var psi = new ProcessStartInfo {
                    FileName = executablePath,
                    Arguments = safeSkin != null ? ("--skin \"" + safeSkin + "\"") : "",
                    WorkingDirectory = Path.GetDirectoryName(executablePath),
                    UseShellExecute = false
                };
                using (Process.Start(psi)) {
                    // Fire-and-forget companion process
                }
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "launch_failed:" + ex.GetType().Name);
                error = "启动插件失败：" + ex.Message;
                return false;
            }
        }

        internal static void SendRescue() {
            if (RescueActionOverride != null) {
                RescueActionOverride();
                return;
            }
            if (RescueMsg != 0) {
                PostMessage(new IntPtr(HWND_BROADCAST), RescueMsg, IntPtr.Zero, IntPtr.Zero);
            }
        }

        internal static void SendExit() {
            if (ExitActionOverride != null) {
                ExitActionOverride();
                return;
            }
            if (ExitMsg != 0) {
                PostMessage(new IntPtr(HWND_BROADCAST), ExitMsg, IntPtr.Zero, IntPtr.Zero);
            }
        }

        internal static string OpenUserSkinsFolder(string executablePath) {
            string dir = UserSkinsDirectory;
            Directory.CreateDirectory(dir);
            if (!String.IsNullOrWhiteSpace(executablePath)) {
                try {
                    string exeDir = Path.GetDirectoryName(executablePath);
                    string srcSchema = Path.Combine(Path.Combine(exeDir ?? "", "skins"), "skin.schema.json");
                    string dstSchema = Path.Combine(dir, "skin.schema.json");
                    if (File.Exists(srcSchema) && !File.Exists(dstSchema)) {
                        File.Copy(srcSchema, dstSchema, false);
                    }
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("skin_plugin", "copy_schema_error:" + ex.GetType().Name);
                }
            }
            if (OpenFolderActionOverride != null) {
                OpenFolderActionOverride(dir);
                return dir;
            }
            try {
                string explorerExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                using (Process.Start(new ProcessStartInfo { FileName = explorerExe, Arguments = "\"" + dir + "\"", UseShellExecute = false })) {
                    // Explorer opened
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "open_folder_error:" + ex.GetType().Name);
            }
            return dir;
        }
    }
}
