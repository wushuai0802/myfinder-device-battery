using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using AtkBattery;
using Microsoft.Win32.SafeHandles;

namespace AtkBatteryTray {
    internal sealed class SkinPluginEntry {
        internal string FileName;
        internal string FullPath;
        internal string DisplayName;
        internal string Category;
        internal string Tag;
        internal string Description;
        internal string MinTier = "free";
        internal bool IsUserCustom;
    }

    internal sealed class SkinPluginOptions {
        internal string SkinName = SkinPluginLauncher.DefaultSkinFileName;
        internal bool ClickThrough;
        internal bool TopMost;
        internal int OpacityPercent = 100;
        internal readonly HashSet<string> EnabledCompanions = new HashSet<string>(StringComparer.Ordinal);
    }

    internal sealed class CompanionWidgetInfo {
        internal string Id;
        internal string Name;
        internal string Summary;
        // Ascending tiers that unlock a richer look; every form also has a free look.
        internal string[] UpgradeTiers;

        internal static List<CompanionWidgetInfo> All() {
            return new List<CompanionWidgetInfo> {
                new CompanionWidgetInfo { Id = "flip-clock-vu", UpgradeTiers = new[] { "supporter", "coffee", "founder" },
                    Name = Localization.T("plugins.companion.clock", "翻页时钟 · 双针电量表"),
                    Summary = Localization.T("plugins.companion.clock_desc", "免费：陶瓷极简数字钟与主外设电量条；支持者：徕卡银黑宽版翻页钟；咖啡：胡桃木宽版翻页钟；曜金：黑曜石宽版翻页钟") },
                new CompanionWidgetInfo { Id = "figurine-pedestal", UpgradeTiers = new[] { "supporter", "coffee", "founder" },
                    Name = Localization.T("plugins.companion.figurine", "晶透装备展匣"),
                    Summary = Localization.T("plugins.companion.figurine_desc", "免费：博朗暖白瓷展匣；支持者：钛金属拟物展匣；咖啡：胡桃木拟物展匣；曜金：黑曜石声学展匣，氛围光随音量呼吸。开启「优先显示设备真机图」后陈列真机大图") },
                new CompanionWidgetInfo { Id = "acoustic-console", UpgradeTiers = new[] { "supporter", "coffee", "founder" },
                    Name = Localization.T("plugins.companion.console", "声学微控台"),
                    Summary = Localization.T("plugins.companion.console_desc", "免费：系统声音与麦克风双静音键；支持者：阳极银五腔微控台（推子 / 1% 滚轮 / 切源）；咖啡：胡桃木五腔微控台；曜金：黑曜石五腔微控台") },
                new CompanionWidgetInfo { Id = "pixel-companion", UpgradeTiers = new[] { "supporter", "coffee", "founder" },
                    Name = Localization.T("plugins.companion.pixel", "像素能量伙伴"),
                    Summary = Localization.T("plugins.companion.pixel_desc", "免费：史莱姆 / 熊猫 / 螃蟹 3 角色点击切换；支持者：新增小恐龙；咖啡：新增小猫；曜金：全量 6 角色（新增小龙）") }
            };
        }

        internal static bool IsKnown(string id) {
            return id == "flip-clock-vu" || id == "figurine-pedestal" || id == "acoustic-console" || id == "pixel-companion";
        }
    }

    // Clock-driven policy; never touches WinForms, processes, or disk.
    internal sealed class SkinPluginWatchdog {
        internal const double DefaultStartupGraceSeconds = 10.0;
        readonly Queue<DateTime> restarts=new Queue<DateTime>();
        DateTime? healthySince,nextAttempt,startupGraceUntil;
        bool armed,stopped;
        int backoff;
        internal bool CircuitOpen {get;private set;}
        internal int RestartCount {get{return restarts.Count;}}
        internal string Status {get;private set;}
        internal void ManualReset() {
            restarts.Clear();healthySince=null;nextAttempt=null;startupGraceUntil=null;backoff=0;
            armed=true;stopped=false;CircuitOpen=false;Status=Localization.T("plugins.watchdog.reset","看门狗已复位，正在等待插件运行");
        }
        internal void NoteLaunch(DateTime launchUtc,double graceSeconds=DefaultStartupGraceSeconds) {
            armed=true;stopped=false;nextAttempt=null;
            if(graceSeconds>0&&!Double.IsNaN(graceSeconds)&&!Double.IsInfinity(graceSeconds)) {
                double bounded=Math.Min(60.0,graceSeconds);
                startupGraceUntil=(DateTime.MaxValue-launchUtc).TotalSeconds>=bounded?launchUtc.AddSeconds(bounded):DateTime.MaxValue;
                Status=Localization.T("plugins.watchdog.starting","桌面插件正在启动…");
            } else {
                startupGraceUntil=null;
            }
        }
        internal void Stop(string reason) {
            stopped=true;armed=false;healthySince=null;nextAttempt=null;startupGraceUntil=null;
            Status=reason=="user_exit"?Localization.T("plugins.watchdog.user_exit","用户已退出桌面插件，自动重启已暂停"):Localization.T("plugins.watchdog.host_exit","宿主已停止桌面插件，自动重启已暂停");
        }
        // The plugin of the previous main app was still closing when autostart looked, so nothing was launched yet.
        internal void ArmAfterHostRestart() {
            if(!stopped)armed=true;
        }
        internal bool Observe(DateTime now,bool running,string reason) {
            if(reason=="user_exit"||reason=="host_exit"){Stop(reason);return false;}
            while(restarts.Count>0&&now-restarts.Peek()>=TimeSpan.FromMinutes(10))restarts.Dequeue();
            if(stopped){
                if(!running)return false;
                stopped=false;
            }
            if(running) {
                armed=true;nextAttempt=null;startupGraceUntil=null;
                if(!healthySince.HasValue||(healthySince.Value-now).TotalSeconds>5)healthySince=now;
                if(now-healthySince.Value>=TimeSpan.FromSeconds(120)){restarts.Clear();backoff=0;CircuitOpen=false;}
                Status=Localization.T("plugins.watchdog.running","桌面插件运行正常");return false;
            }
            healthySince=null;
            if(!armed||CircuitOpen)return false;
            if(startupGraceUntil.HasValue) {
                double remaining=(startupGraceUntil.Value-now).TotalSeconds;
                if(remaining>0&&remaining<=60.0) {
                    Status=Localization.T("plugins.watchdog.starting","桌面插件正在启动…");
                    return false;
                }
                startupGraceUntil=null;
            }
            if(restarts.Count>=3) {
                CircuitOpen=true;nextAttempt=null;Status=Localization.T("plugins.watchdog.circuit_open","桌面插件 10 分钟内已自动重启 3 次，已停止自动重启；请点击恢复并重启");return false;
            }
            int delay=backoff==0?3:backoff==1?10:30;
            if(!nextAttempt.HasValue||(nextAttempt.Value-now).TotalSeconds>delay+5) {
                nextAttempt=(DateTime.MaxValue-now).TotalSeconds>=delay?now.AddSeconds(delay):DateTime.MaxValue;
                Status=Localization.Format("plugins.watchdog.backoff","桌面插件意外退出，{0} 秒后自动重启",delay);return false;
            }
            if(now<nextAttempt.Value)return false;
            restarts.Enqueue(now);backoff=Math.Min(2,backoff+1);nextAttempt=null;
            Status=Localization.Format("plugins.watchdog.restarting","正在自动重启桌面插件（{0}/3）",restarts.Count);return true;
        }
    }

    // Zero-coupling companion process launcher & IPC bridge for plugins/transparent-skin-widget.
    // Never links plugin assemblies in-process; communicates only via CLI launch, atomic settings.json, and Win32 named messages.
    internal static class SkinPluginLauncher {
        internal static readonly SkinPluginWatchdog Watchdog=new SkinPluginWatchdog();
        internal static DateTime? LastLaunchUtc;
        internal static DateTime HostStartUtc=DateTime.UtcNow;
        [DataContract]
        sealed class ExitState {
            [DataMember(Name="reason")] public string Reason;
            [DataMember(Name="pid")] public int Pid;
            [DataMember(Name="utc")] public string Utc;
            [DataMember(Name="hostPid")] public int HostPid;
        }
        // Set when this main app asked the plugin to close, which makes the next host_exit its own whatever it says.
        static bool exitRequested;
        internal static string ReadExitReason() {
            bool otherHost;
            return ReadExitReason(out otherHost);
        }
        // otherHost: the plugin followed another main app instance out, which must not hold back this one.
        internal static string ReadExitReason(out bool otherHost) {
            otherHost=false;
            try {
                string exitPath=ExitStatePath;
                byte[] raw;
                if(!ReadBoundedLocalBytes(exitPath,4096,out raw))return null;
                int start=raw.Length>=3&&raw[0]==0xEF&&raw[1]==0xBB&&raw[2]==0xBF?3:0;
                using(var ms=new MemoryStream(raw,start,raw.Length-start,false)) {
                    var state=(ExitState)new DataContractJsonSerializer(typeof(ExitState)).ReadObject(ms);
                    DateTime utc;
                    if(state!=null&&state.Pid>0&&DateTime.TryParse(state.Utc,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.RoundtripKind,out utc)) {
                        DateTime stateUtc=utc.ToUniversalTime();
                        DateTime minValidUtc=LastLaunchUtc.HasValue?LastLaunchUtc.Value.AddSeconds(-2):HostStartUtc.AddSeconds(-2);
                        if(stateUtc<minValidUtc)return null;
                        if(stateUtc<=DateTime.UtcNow.AddMinutes(1)&&(state.Reason=="user_exit"||state.Reason=="host_exit")) {
                            int self;
                            using(var me=Process.GetCurrentProcess())self=me.Id;
                            otherHost=state.Reason=="host_exit"&&state.HostPid>0&&state.HostPid!=self&&!exitRequested;
                            return otherHost?null:state.Reason;
                        }
                    }
                }
            } catch(Exception ex){SafeDiagnostic.Transition("skin_plugin","exit_state:"+ex.GetType().Name);}
            return null;
        }
        internal static string ExitStatePath {get{return Path.Combine(DefaultUserRoot,"exit-state.json");}}
        internal static void PollWatchdog(DateTime now) {
            bool running=IsRunning();
            bool otherHost=false;
            string reason=running?null:ReadExitReason(out otherHost);
            if(otherHost&&!LastLaunchUtc.HasValue&&DeviceSettings.Current!=null&&DeviceSettings.Current.SkinPluginAutoStart)Watchdog.ArmAfterHostRestart();
            if(!Watchdog.Observe(now,running,reason))return;
            string error;string exe=FindExecutable();
            if(!LaunchOrSwitchSkin(exe,ReadSelectedSkinName(),out error,true))SafeDiagnostic.Transition("skin_plugin","watchdog_launch_failed:"+error);
        }
        internal const string DefaultSkinFileName = "bento-glass.json";

        const string SingleInstanceMutexName = @"Local\MyFinderSkinWidget_SingleInstance";
        internal const string SettingsWriteMutexName = @"Local\MyFinderSkinWidget_SettingsWrite";
        internal const string ReloadEventName = @"Local\MyFinderSkinWidget_Cmd_Reload";
        internal const string RescueEventName = @"Local\MyFinderSkinWidget_Cmd_Rescue";
        internal const string ExitEventName = @"Local\MyFinderSkinWidget_Cmd_Exit";

        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        const uint FileNameNormalized = 0x0;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

        static readonly uint ReloadMsg = RegisterWindowMessage("MyFinderSkinWidget_Reload");
        static readonly uint RescueMsg = RegisterWindowMessage("MyFinderSkinWidget_Rescue");
        static readonly uint ExitMsg = RegisterWindowMessage("MyFinderSkinWidget_Exit");

        static readonly Regex SafeSkinFileRegex = new Regex(@"^[\w\-][\w\-\. ]{0,74}\.json\z", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex ReservedDeviceRegex = new Regex(@"^(con|prn|aux|nul|com[1-9]|lpt[1-9])\z", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex LocalDrivePathRegex = new Regex(@"\A[A-Za-z]:[\\/]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // Deterministic test seams (null in production)
        internal static Func<string> ExecutableOverride;
        internal static Func<bool> RunningStateOverride;
        internal static Func<string> UserSkinsDirectoryOverride;
        internal static Func<string> SettingsPathOverride;
        internal static Action<string, string> LaunchActionOverride;
        internal static Action ReloadActionOverride;
        internal static Action RescueActionOverride;
        internal static Action ExitActionOverride;
        internal static Action<string> OpenFolderActionOverride;
        internal static Func<string, bool> ReparsePointOverride;

        internal static bool IsLocalAbsolutePath(string path) {
            if (String.IsNullOrWhiteSpace(path)) return false;
            string trimmed = path.Trim();
            return !trimmed.StartsWith(@"\\", StringComparison.Ordinal) && LocalDrivePathRegex.IsMatch(trimmed);
        }

        [DataContract]
        sealed class PluginSettingsDto {
            [DataMember(Order = 1)] public int Schema = 1;
            [DataMember(Order = 2)] public string SkinName = DefaultSkinFileName;
            [DataMember(Order = 3)] public double AnchorXRatio = 0.92;
            [DataMember(Order = 4)] public double AnchorYRatio = 0.08;
            [DataMember(Order = 5)] public string MonitorDeviceName = "";
            [DataMember(Order = 6)] public bool ClickThrough;
            [DataMember(Order = 7)] public bool TopMost;
            [DataMember(Order = 8)] public int OpacityPercent = 100;
            [DataMember(Order = 9, EmitDefaultValue = false)] public List<CompanionDto> Companions;
            // Chosen in the plugin's own menu; carried through untouched.
            [DataMember(Order = 10, EmitDefaultValue = false)] public string ThemeOverride;

            internal SkinPluginOptions ToOptions() {
                var opts = new SkinPluginOptions { SkinName = SkinName, ClickThrough = ClickThrough, TopMost = TopMost, OpacityPercent = OpacityPercent };
                if (Companions != null) {
                    foreach (var item in Companions) if (item != null && item.Enabled && CompanionWidgetInfo.IsKnown(item.Id)) opts.EnabledCompanions.Add(item.Id);
                }
                return opts;
            }

            // Only the switch is owned here; position and character belong to the plugin and are carried through untouched.
            internal void ApplyCompanions(HashSet<string> enabled) {
                if (Companions == null) Companions = new List<CompanionDto>();
                Companions.RemoveAll(delegate(CompanionDto item) { return item == null; });
                foreach (var item in Companions) item.Enabled = enabled.Contains(item.Id ?? "");
                foreach (string id in enabled) {
                    if (CompanionWidgetInfo.IsKnown(id) && !Companions.Exists(delegate(CompanionDto item) { return item.Id == id; })) Companions.Add(new CompanionDto { Id = id, Enabled = true });
                }
            }

            [OnDeserializing]
            void OnDeserializing(StreamingContext context) {
                Schema = 1;
                SkinName = DefaultSkinFileName;
                AnchorXRatio = 0.92;
                AnchorYRatio = 0.08;
                MonitorDeviceName = "";
                OpacityPercent = 100;
            }

            internal void Normalize() {
                Schema = 1;
                if (!IsSafeSkinFileName(SkinName)) SkinName = DefaultSkinFileName;
                if (Double.IsNaN(AnchorXRatio) || Double.IsInfinity(AnchorXRatio)) AnchorXRatio = 0.92;
                if (Double.IsNaN(AnchorYRatio) || Double.IsInfinity(AnchorYRatio)) AnchorYRatio = 0.08;
                AnchorXRatio = Math.Max(0.0, Math.Min(1.0, AnchorXRatio));
                AnchorYRatio = Math.Max(0.0, Math.Min(1.0, AnchorYRatio));
                if (MonitorDeviceName == null) MonitorDeviceName = "";
                if (MonitorDeviceName.Length > 64) MonitorDeviceName = MonitorDeviceName.Substring(0, 64);
                OpacityPercent = Math.Max(25, Math.Min(100, OpacityPercent));
            }
        }

        [DataContract]
        sealed class CompanionDto {
            [DataMember(Order = 1)] public string Id;
            [DataMember(Order = 2)] public bool Enabled;
            [DataMember(Order = 3)] public double AnchorXRatio = -1;
            [DataMember(Order = 4)] public double AnchorYRatio = -1;
            [DataMember(Order = 5)] public string MonitorDeviceName = "";
            [DataMember(Order = 6)] public int Character;

            [OnDeserializing]
            void OnDeserializing(StreamingContext context) {
                AnchorXRatio = -1;
                AnchorYRatio = -1;
            }
        }

        [DataContract]
        sealed class SkinMetadataDto {
            [DataMember(Name = "name")] public string Name;
            [DataMember(Name = "category")] public string Category;
            [DataMember(Name = "tag")] public string Tag;
            [DataMember(Name = "description")] public string Description;
            [DataMember(Name = "minTier")] public string MinTier;
            [DataMember(Name = "tier")] public string Tier;
        }

        internal static string DefaultUserRoot {
            get {
                string custom = Environment.GetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR");
                if (!String.IsNullOrWhiteSpace(custom)) {
                    string trimmed = custom.Trim();
                    if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) < 0 && IsLocalAbsolutePath(trimmed)) {
                        try {
                            return Path.GetFullPath(trimmed);
                        } catch (Exception ex) { SafeDiagnostic.Transition("skin_plugin", "invalid_data_dir:" + ex.GetType().Name); }
                    }
                }
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyFinderSkinWidget");
            }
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
                string candidate = candidates[i];
                if (IsLocalAbsolutePath(candidate) && !HasReparsePointInPath(candidate) && File.Exists(candidate)) {
                    return candidate;
                }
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

        internal static bool HasReparsePointInPath(string path) {
            if (String.IsNullOrWhiteSpace(path)) return true;
            if (ReparsePointOverride != null && ReparsePointOverride(path)) return true;
            string full;
            try {
                full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "path_normalize_error:" + ex.GetType().Name);
                return true;
            }
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            string root = (Path.GetPathRoot(full) ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var segments = new List<string>();
            string current = full;
            while (!String.IsNullOrEmpty(current) && !String.Equals(current, root, StringComparison.OrdinalIgnoreCase)) {
                segments.Add(current);
                string parent = Path.GetDirectoryName(current);
                if (String.IsNullOrEmpty(parent) || String.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
                current = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            for (int i = segments.Count - 1; i >= 0; i--) {
                string part = segments[i];
                try {
                    FileAttributes attrs = File.GetAttributes(part);
                    if ((attrs & FileAttributes.ReparsePoint) != 0 && !AtkBattery.AdaptationEvidence.IsCloudPlaceholderReparsePoint(part)) return true;
                } catch (FileNotFoundException) {
                    continue;
                } catch (DirectoryNotFoundException) {
                    continue;
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("skin_plugin", "attrs_error:" + ex.GetType().Name);
                    return true;
                }
            }
            return false;
        }

        internal static bool TryVerifyOpenedLocalHandle(SafeFileHandle handle) {
            if (handle == null || handle.IsInvalid || handle.IsClosed) return false;
            int cap = 512;
            for (int attempt = 0; attempt < 2; attempt++) {
                var sb = new StringBuilder(cap);
                uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, FileNameNormalized);
                if (len == 0) return false;
                if (len >= sb.Capacity) {
                    if (attempt == 0 && len <= 4096) { cap = (int)len + 1; continue; }
                    return false;
                }
                string finalPath = sb.ToString(0, (int)len);
                if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return false;
                if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal)) finalPath = finalPath.Substring(4);
                if (!IsLocalAbsolutePath(finalPath)) return false;
                return !HasReparsePointInPath(finalPath);
            }
            return false;
        }

        static bool ReadBoundedLocalBytes(string path, int maxBytes, out byte[] bytes) {
            bytes = null;
            if (maxBytes <= 0 || !IsLocalAbsolutePath(path) || HasReparsePointInPath(path) || !File.Exists(path)) return false;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                if (!TryVerifyOpenedLocalHandle(fs.SafeFileHandle)) return false;
                if (fs.CanSeek && (fs.Length <= 0 || fs.Length > maxBytes)) return false;
                byte[] buf = new byte[maxBytes + 1];
                int total = 0;
                int read;
                while (total < buf.Length && (read = fs.Read(buf, total, buf.Length - total)) > 0) {
                    total += read;
                }
                if (total <= 0 || total > maxBytes) return false;
                bytes = new byte[total];
                Buffer.BlockCopy(buf, 0, bytes, 0, total);
                return true;
            }
        }

        static PluginSettingsDto ReadSettingsDto() {
            string path = PluginSettingsPath;
            try {
                byte[] raw;
                if (!ReadBoundedLocalBytes(path, 32768, out raw)) return new PluginSettingsDto();
                int start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                var ser = new DataContractJsonSerializer(typeof(PluginSettingsDto));
                using (var ms = new MemoryStream(raw, start, raw.Length - start, false)) {
                    var dto = ser.ReadObject(ms) as PluginSettingsDto;
                    if (dto == null) return new PluginSettingsDto();
                    dto.Normalize();
                    return dto;
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "read_settings_error:" + ex.GetType().Name);
                return new PluginSettingsDto();
            }
        }

        static bool SaveSettingsDto(PluginSettingsDto dto, out string error) {
            error = null;
            string path = PluginSettingsPath;
            if (String.IsNullOrWhiteSpace(path)) {
                error = Localization.T("plugins.err.settings_path_missing", "未配置插件设置文件路径");
                return false;
            }
            if (!IsLocalAbsolutePath(path)) {
                error = Localization.T("plugins.err.settings_non_local", "拒绝写入非本地绝对路径设置文件");
                return false;
            }
            if (HasReparsePointInPath(path)) {
                error = Localization.T("plugins.err.settings_symlink", "拒绝写入符号链接设置文件");
                return false;
            }
            dto.Normalize();
            string tmp = path + ".tmp." + Process.GetCurrentProcess().Id + "." + Guid.NewGuid().ToString("N").Substring(0, 6);
            try {
                string dir = Path.GetDirectoryName(path);
                if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (HasReparsePointInPath(path) || HasReparsePointInPath(tmp)) {
                    error = Localization.T("plugins.err.settings_symlink", "拒绝写入符号链接设置文件");
                    return false;
                }
                var ser = new DataContractJsonSerializer(typeof(PluginSettingsDto));
                byte[] payload;
                using (var ms = new MemoryStream()) {
                    ser.WriteObject(ms, dto);
                    payload = ms.ToArray();
                }
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    if (!TryVerifyOpenedLocalHandle(fs.SafeFileHandle)) {
                        error = Localization.T("plugins.err.settings_symlink", "拒绝写入符号链接设置文件");
                        return false;
                    }
                    fs.Write(payload, 0, payload.Length);
                    fs.Flush(true);
                }
                IOException lastIo = null;
                bool replaced = false;
                for (int attempt = 0; attempt < 3; attempt++) {
                    if (HasReparsePointInPath(path)) {
                        error = Localization.T("plugins.err.settings_symlink", "拒绝写入符号链接设置文件");
                        return false;
                    }
                    try {
                        AtkBattery.AtomicText.ReplaceFile(tmp, path);
                        replaced = true;
                        break;
                    } catch (IOException ioEx) {
                        lastIo = ioEx;
                        if (attempt < 2) Thread.Sleep(25);
                    }
                }
                if (!replaced) {
                    throw lastIo ?? new IOException("Atomic replace failed.");
                }
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "save_settings_error:" + ex.GetType().Name);
                error = Localization.Format("plugins.err.settings_write_failed", "写入插件设置失败：{0}", ex.Message);
                return false;
            } finally {
                try {
                    if (!HasReparsePointInPath(tmp) && File.Exists(tmp)) File.Delete(tmp);
                } catch (Exception cleanupEx) {
                    SafeDiagnostic.Transition("skin_plugin", "save_settings_cleanup_error:" + cleanupEx.GetType().Name);
                }
            }
        }

        internal static SkinPluginOptions ReadOptions() {
            var opts = ReadSettingsDto().ToOptions();
            opts.SkinName = CanonicalSkinName(opts.SkinName);
            return opts;
        }

        // Skins that were merged into another one; the plugin keeps the same table.
        internal static readonly Dictionary<string, string> LegacySkinAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { "ice-neumorph.json", "ink-crystal.json" },
            { "daylight-glass.json", "pro-telemetry-dock.json" }
        };

        // A file that really exists under the old name wins, in the user's folder first and then in the package.
        internal static string CanonicalSkinName(string name) {
            string target;
            if (String.IsNullOrEmpty(name) || !LegacySkinAliases.TryGetValue(name, out target)) return name;
            string exe = FindExecutable();
            foreach (string dir in new[] { UserSkinsDirectory, exe != null ? Path.Combine(Path.GetDirectoryName(exe) ?? "", "skins") : null }) {
                if (!IsLocalAbsolutePath(dir)) continue;
                string path = Path.Combine(dir, name);
                if (!HasReparsePointInPath(path) && File.Exists(path)) return name;
            }
            return target;
        }

        internal static string ReadOptionsSignature() {
            var opts = ReadOptions();
            return (opts.SkinName ?? DefaultSkinFileName) + ":" + (opts.ClickThrough ? "1" : "0") + ":" + (opts.TopMost ? "1" : "0") + ":" + opts.OpacityPercent
                + ":" + String.Join(",", new List<string>(opts.EnabledCompanions).ToArray());
        }

        internal static string ReadSelectedSkinName() {
            return ReadOptions().SkinName;
        }

        internal static bool UpdateOptions(Action<SkinPluginOptions> mutate, out string error) {
            error = null;
            Mutex writeLock = null;
            bool acquired = false;
            try {
                try {
                    writeLock = new Mutex(false, SettingsWriteMutexName);
                    try {
                        // Every caller runs on the UI thread (click/launch handlers). Keep the wait short so a busy
                        // settings file cannot freeze the window; the existing retry notice covers the rest.
                        acquired = writeLock.WaitOne(300);
                    } catch (AbandonedMutexException) {
                        acquired = true;
                    }
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("skin_plugin", "settings_lock_error:" + ex.GetType().Name);
                    error = Localization.T("plugins.err.lock_unavailable", "无法获取插件设置写入锁");
                    return false;
                }
                if (!acquired) {
                    SafeDiagnostic.Transition("skin_plugin", "settings_lock_timeout");
                    error = Localization.T("plugins.err.lock_busy", "插件设置正在被其他进程写入，请稍后重试");
                    return false;
                }
                var dto = ReadSettingsDto();
                var opts = dto.ToOptions();
                if (mutate != null) mutate(opts);
                dto.SkinName = IsSafeSkinFileName(opts.SkinName) ? opts.SkinName : dto.SkinName;
                dto.ClickThrough = opts.ClickThrough;
                dto.TopMost = opts.TopMost;
                dto.OpacityPercent = Math.Max(25, Math.Min(100, opts.OpacityPercent));
                dto.ApplyCompanions(opts.EnabledCompanions);
                return SaveSettingsDto(dto, out error);
            } finally {
                if (acquired && writeLock != null) {
                    try {
                        writeLock.ReleaseMutex();
                    } catch (Exception ex) {
                        SafeDiagnostic.Transition("skin_plugin", "settings_unlock_error:" + ex.GetType().Name);
                    }
                }
                if (writeLock != null) writeLock.Dispose();
            }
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

        internal static bool IsSupporterCollectorSkin(string fileName) {
            if (String.IsNullOrWhiteSpace(fileName)) return false;
            return fileName.Trim().StartsWith("supporter-", StringComparison.OrdinalIgnoreCase);
        }

        internal static string DefaultMinTierFor(string fileName) {
            if (String.IsNullOrWhiteSpace(fileName)) return "free";
            string fn = fileName.Trim();
            if (String.Equals(fn, "supporter-champagne-acoustic.json", StringComparison.OrdinalIgnoreCase)
                || String.Equals(fn, "supporter-holo-prism.json", StringComparison.OrdinalIgnoreCase)) {
                return "founder";
            }
            if (String.Equals(fn, "supporter-split-flap.json", StringComparison.OrdinalIgnoreCase)
                || String.Equals(fn, "supporter-neo-brutal.json", StringComparison.OrdinalIgnoreCase)) {
                return "coffee";
            }
            if (IsSupporterCollectorSkin(fn)) return "supporter";
            return "free";
        }

        static int BuiltInOrder(string fileName) {
            if (String.Equals(fileName, "bento-glass.json", StringComparison.OrdinalIgnoreCase)) return 0;
            if (String.Equals(fileName, "ink-crystal.json", StringComparison.OrdinalIgnoreCase)) return 1;
            if (String.Equals(fileName, "braun-ceramic.json", StringComparison.OrdinalIgnoreCase)) return 2;
            if (String.Equals(fileName, "ice-neumorph.json", StringComparison.OrdinalIgnoreCase)) return 3;
            if (String.Equals(fileName, "daylight-glass.json", StringComparison.OrdinalIgnoreCase)) return 4;
            if (String.Equals(fileName, "nothing-matrix.json", StringComparison.OrdinalIgnoreCase)) return 5;
            if (String.Equals(fileName, "analog-rack.json", StringComparison.OrdinalIgnoreCase)) return 6;
            if (String.Equals(fileName, "cyber-telemetry.json", StringComparison.OrdinalIgnoreCase)) return 7;
            if (String.Equals(fileName, "mond-minimal.json", StringComparison.OrdinalIgnoreCase)) return 8;
            if (String.Equals(fileName, "pro-telemetry-dock.json", StringComparison.OrdinalIgnoreCase)) return 9;
            if (String.Equals(fileName, "tws-earbuds-studio.json", StringComparison.OrdinalIgnoreCase)) return 10;
            if (String.Equals(fileName, "glass-minimal.json", StringComparison.OrdinalIgnoreCase)) return 11;
            if (String.Equals(fileName, "neon-hud-rings.json", StringComparison.OrdinalIgnoreCase)) return 12;
            if (String.Equals(fileName, "vertical-bars-card.json", StringComparison.OrdinalIgnoreCase)) return 13;
            if (String.Equals(fileName, "desktop-corner-grid.json", StringComparison.OrdinalIgnoreCase)) return 14;
            if (String.Equals(fileName, "obsidian-ultra-slim.json", StringComparison.OrdinalIgnoreCase)) return 15;
            if (String.Equals(fileName, "supporter-obsidian-carbon.json", StringComparison.OrdinalIgnoreCase)) return 16;
            if (String.Equals(fileName, "supporter-aurora-pulse.json", StringComparison.OrdinalIgnoreCase)) return 17;
            if (String.Equals(fileName, "supporter-champagne-acoustic.json", StringComparison.OrdinalIgnoreCase)) return 18;
            if (String.Equals(fileName, "supporter-holo-prism.json", StringComparison.OrdinalIgnoreCase)) return 19;
            if (String.Equals(fileName, "supporter-split-flap.json", StringComparison.OrdinalIgnoreCase)) return 20;
            if (String.Equals(fileName, "supporter-neo-brutal.json", StringComparison.OrdinalIgnoreCase)) return 21;
            if (String.Equals(fileName, "supporter-amber-glass.json", StringComparison.OrdinalIgnoreCase)) return 22;
            if (String.Equals(fileName, "supporter-sakura-bloom.json", StringComparison.OrdinalIgnoreCase)) return 23;
            if (String.Equals(fileName, "supporter-starlit-ink.json", StringComparison.OrdinalIgnoreCase)) return 24;
            if (String.Equals(fileName, "supporter-cyber-hud.json", StringComparison.OrdinalIgnoreCase)) return 25;
            return 100;
        }

        static string DefaultCategoryFor(string fileName) {
            int rank = BuiltInOrder(fileName);
            if ((rank >= 0 && rank <= 10) || rank >= 16) return "card";
            return "compact";
        }

        internal static string SanitizeSingleLine(string text, int maxLen) {
            if (maxLen <= 0 || String.IsNullOrWhiteSpace(text)) return "";
            string trimmed = text.Trim();
            var sb = new StringBuilder(Math.Min(trimmed.Length, maxLen));
            for (int i = 0; i < trimmed.Length; i++) {
                char c = trimmed[i];
                if (c == '\u200e' || c == '\u200f' || c == '\u061c' || (c >= '\u202a' && c <= '\u202e') || (c >= '\u2066' && c <= '\u2069')) {
                    continue;
                }
                if (c == '\r' || c == '\n' || c == '\t' || c == '\u2028' || c == '\u2029' || Char.IsControl(c)) {
                    if (sb.Length > 0 && sb[sb.Length - 1] != ' ') {
                        if (sb.Length >= maxLen) break;
                        sb.Append(' ');
                    }
                    continue;
                }
                if (Char.IsHighSurrogate(c)) {
                    if (i + 1 < trimmed.Length && Char.IsLowSurrogate(trimmed[i + 1])) {
                        if (sb.Length + 2 > maxLen) break;
                        sb.Append(c);
                        sb.Append(trimmed[i + 1]);
                        i++;
                    }
                    continue;
                }
                if (Char.IsLowSurrogate(c)) continue;
                if (sb.Length >= maxLen) break;
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        static void CollectDirectorySkins(string dir, bool isUser, HashSet<string> seen, List<SkinPluginEntry> list) {
            if (!IsLocalAbsolutePath(dir) || HasReparsePointInPath(dir) || !Directory.Exists(dir)) return;
            try {
                string[] files = Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly);
                for (int i = 0; i < files.Length; i++) {
                    string file = Path.GetFileName(files[i]);
                    if (!IsSafeSkinFileName(file) || HasReparsePointInPath(files[i]) || !seen.Add(file)) continue;
                    var entry = ReadSkinMetadata(files[i], file, isUser);
                    list.Add(entry);
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "discover_skins_error:" + ex.GetType().Name);
            }
        }

        static SkinPluginEntry ReadSkinMetadata(string path, string fileName, bool isUser) {
            string fallbackName = Path.GetFileNameWithoutExtension(fileName);
            var entry = new SkinPluginEntry {
                FileName = fileName,
                FullPath = path,
                DisplayName = fallbackName,
                Category = DefaultCategoryFor(fileName),
                Tag = isUser ? Localization.T("plugins.tag.custom_skin", "自定义皮肤") : "",
                Description = "",
                MinTier = isUser ? "free" : DefaultMinTierFor(fileName),
                IsUserCustom = isUser
            };
            try {
                byte[] raw;
                if (ReadBoundedLocalBytes(path, 262144, out raw)) {
                    int start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                    var ser = new DataContractJsonSerializer(typeof(SkinMetadataDto));
                    using (var ms = new MemoryStream(raw, start, raw.Length - start, false)) {
                        var meta = ser.ReadObject(ms) as SkinMetadataDto;
                        if (meta != null) {
                            string nm = SanitizeSingleLine(meta.Name, 36);
                            if (nm.Length > 0) entry.DisplayName = nm;
                            string cat = SanitizeSingleLine(meta.Category, 16).ToLowerInvariant();
                            if (cat == "card" || cat == "compact") entry.Category = cat;
                            string tag = SanitizeSingleLine(meta.Tag, 24);
                            if (tag.Length > 0) entry.Tag = tag;
                            string desc = SanitizeSingleLine(meta.Description, 90);
                            if (desc.Length > 0) entry.Description = desc;
                            if (!isUser) {
                                string rawMin = !String.IsNullOrWhiteSpace(meta.MinTier) ? meta.MinTier : meta.Tier;
                                string normTier = LocalApiServer.NormalizeSupporterTier(rawMin);
                                if (LocalApiServer.TierRank(normTier) > LocalApiServer.TierRank(entry.MinTier)) {
                                    entry.MinTier = normTier;
                                }
                            }
                        }
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "read_skin_meta_error:" + ex.GetType().Name);
            }
            return entry;
        }

        internal static bool LaunchOrSwitchSkin(string executablePath, string skinFileName, out string error, bool automaticRestart = false) {
            error = null;
            if (!String.IsNullOrEmpty(skinFileName) && !IsSafeSkinFileName(skinFileName)) {
                error = Localization.T("plugins.err.bad_skin_name", "非法皮肤文件名");
                return false;
            }
            string safeSkin = String.IsNullOrEmpty(skinFileName) ? null : CanonicalSkinName(skinFileName);
            exitRequested = false;
            if (LaunchActionOverride != null) {
                if (safeSkin != null) {
                    string persistErr;
                    UpdateOptions(delegate(SkinPluginOptions o) { o.SkinName = safeSkin; }, out persistErr);
                }
                DateTime launchedAt = DateTime.UtcNow;
                LastLaunchUtc = launchedAt;
                if(!automaticRestart)Watchdog.ManualReset();
                Watchdog.NoteLaunch(launchedAt);
                LaunchActionOverride(executablePath, safeSkin);
                return true;
            }
            if (safeSkin != null && IsRunning()) {
                string persistErr;
                if (!UpdateOptions(delegate(SkinPluginOptions o) { o.SkinName = safeSkin; }, out persistErr)) {
                    error = persistErr ?? Localization.T("plugins.err.skin_config_write_failed", "写入皮肤配置失败");
                    return false;
                }
                SendReload();
                return true;
            }
            if (String.IsNullOrWhiteSpace(executablePath)) {
                error = Localization.T("plugins.err.exe_missing", "未找到透明皮肤插件程序（MyFinderSkinWidget.exe）");
                return false;
            }
            if (!IsLocalAbsolutePath(executablePath) || HasReparsePointInPath(executablePath)) {
                error = Localization.T("plugins.err.exe_non_local", "拒绝启动非本地绝对路径或符号链接插件程序");
                return false;
            }
            if (!File.Exists(executablePath)) {
                error = Localization.T("plugins.err.exe_missing", "未找到透明皮肤插件程序（MyFinderSkinWidget.exe）");
                return false;
            }
            if (safeSkin != null) {
                string persistErr;
                UpdateOptions(delegate(SkinPluginOptions o) { o.SkinName = safeSkin; }, out persistErr);
            }
            try {
                string exitPath = ExitStatePath;
                if (IsLocalAbsolutePath(exitPath) && !HasReparsePointInPath(exitPath) && File.Exists(exitPath)) File.Delete(exitPath);
                DateTime launchedAt = DateTime.UtcNow;
                LastLaunchUtc = launchedAt;
                if(!automaticRestart)Watchdog.ManualReset();
                Watchdog.NoteLaunch(launchedAt);
                var psi = new ProcessStartInfo {
                    FileName = executablePath,
                    Arguments = safeSkin != null ? ("--skin \"" + safeSkin + "\"") : "",
                    WorkingDirectory = Path.GetDirectoryName(executablePath),
                    UseShellExecute = false
                };
                psi.EnvironmentVariables["MYFINDER_SKIN_DATA_DIR"] = DefaultUserRoot;
                using (var self = Process.GetCurrentProcess()) {
                    psi.EnvironmentVariables["MYFINDER_HOST_PID"] = self.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                using (Process.Start(psi)) {
                    // Fire-and-forget companion process
                }
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "launch_failed:" + ex.GetType().Name);
                error = Localization.Format("plugins.err.launch_failed", "启动插件失败：{0}", ex.Message);
                return false;
            }
        }

        // Persists the switch, then reloads a running plugin or starts it when a form is being enabled.
        internal static bool SetCompanionEnabled(string executablePath, string id, bool enabled, out string error) {
            if (!CompanionWidgetInfo.IsKnown(id)) {
                error = Localization.T("plugins.err.unknown_companion", "未知的桌面伴生摆件");
                return false;
            }
            if (!UpdateOptions(delegate(SkinPluginOptions o) {
                if (enabled) o.EnabledCompanions.Add(id); else o.EnabledCompanions.Remove(id);
            }, out error)) return false;
            if (IsRunning()) {
                SendReload();
                return true;
            }
            return !enabled || LaunchOrSwitchSkin(executablePath, ReadSelectedSkinName(), out error);
        }

        internal static void SendReload() {
            if (ReloadActionOverride != null) {
                ReloadActionOverride();
                return;
            }
            SendPluginCommand(ReloadEventName, ReloadMsg);
        }

        internal static void SendRescue() {
            if (RescueActionOverride != null) {
                RescueActionOverride();
                return;
            }
            SendPluginCommand(RescueEventName, RescueMsg);
        }

        internal static void SendExit() {
            Watchdog.Stop("host_exit");
            exitRequested = true;
            if (ExitActionOverride != null) {
                ExitActionOverride();
                return;
            }
            SendPluginCommand(ExitEventName, ExitMsg);
        }

        static bool TrySignalNamedEvent(string eventName) {
            if (String.IsNullOrEmpty(eventName)) return false;
            EventWaitHandle ev = null;
            try {
                if (EventWaitHandle.TryOpenExisting(eventName, EventWaitHandleRights.Modify, out ev)) {
                    return ev.Set();
                }
                return false;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "signal_event_error:" + ex.GetType().Name);
                return false;
            } finally {
                if (ev != null) ev.Dispose();
            }
        }

        static void PostToPluginWindows(uint messageId) {
            if (messageId == 0) return;
            var pids = new HashSet<uint>();
            Process[] procs = null;
            try {
                procs = Process.GetProcessesByName("MyFinderSkinWidget");
                for (int i = 0; i < procs.Length; i++) {
                    try {
                        pids.Add((uint)procs[i].Id);
                    } catch (Exception ex) {
                        SafeDiagnostic.Transition("skin_plugin", "pid_read_error:" + ex.GetType().Name);
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "enum_proc_error:" + ex.GetType().Name);
            } finally {
                if (procs != null) {
                    for (int i = 0; i < procs.Length; i++) {
                        try { procs[i].Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("skin_plugin", "proc_dispose_error:" + ex.GetType().Name); }
                    }
                }
            }
            if (pids.Count == 0) return;
            try {
                // Direct targeted PostMessage reaches WinForms owned windows (ShowInTaskbar=false ParkingWindow owner)
                // that Win32 HWND_BROADCAST silently skips.
                EnumWindows(delegate(IntPtr hWnd, IntPtr lParam) {
                    uint pid;
                    GetWindowThreadProcessId(hWnd, out pid);
                    if (pids.Contains(pid)) {
                        PostMessage(hWnd, messageId, IntPtr.Zero, IntPtr.Zero);
                    }
                    return true;
                }, IntPtr.Zero);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "post_win_error:" + ex.GetType().Name);
            }
        }

        static void SendPluginCommand(string eventName, uint messageId) {
            if (TrySignalNamedEvent(eventName)) return;
            PostToPluginWindows(messageId);
        }

        internal static string OpenUserSkinsFolder(string executablePath) {
            string dir = UserSkinsDirectory;
            if (!IsLocalAbsolutePath(dir) || HasReparsePointInPath(dir)) return dir;
            Directory.CreateDirectory(dir);
            if (HasReparsePointInPath(dir)) return dir;
            if (!String.IsNullOrWhiteSpace(executablePath)) {
                try {
                    string exeDir = Path.GetDirectoryName(executablePath);
                    string srcSchema = Path.Combine(Path.Combine(exeDir ?? "", "skins"), "skin.schema.json");
                    string dstSchema = Path.Combine(dir, "skin.schema.json");
                    byte[] srcBytes;
                    if (!HasReparsePointInPath(dstSchema) && ReadBoundedLocalBytes(srcSchema, 262144, out srcBytes)) {
                        bool shouldCopy = !File.Exists(dstSchema);
                        if (!shouldCopy) {
                            byte[] existingBytes;
                            if (ReadBoundedLocalBytes(dstSchema, 262144, out existingBytes)) {
                                string existingHead = Encoding.UTF8.GetString(existingBytes);
                                if (existingHead.IndexOf("MyFinder Transparent Skin Widget Schema", StringComparison.Ordinal) >= 0) {
                                    shouldCopy = true;
                                }
                            }
                        }
                        if (shouldCopy && !HasReparsePointInPath(dstSchema)) {
                            string tmpSchema = dstSchema + ".tmp." + Guid.NewGuid().ToString("N").Substring(0, 8);
                            try {
                                using (var fs = new FileStream(tmpSchema, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                                    if (TryVerifyOpenedLocalHandle(fs.SafeFileHandle)) {
                                        fs.Write(srcBytes, 0, srcBytes.Length);
                                        fs.Flush(true);
                                    } else {
                                        shouldCopy = false;
                                    }
                                }
                                if (shouldCopy && !HasReparsePointInPath(dstSchema)) {
                                    AtkBattery.AtomicText.ReplaceFile(tmpSchema, dstSchema);
                                }
                            } finally {
                                try {
                                    if (!HasReparsePointInPath(tmpSchema) && File.Exists(tmpSchema)) File.Delete(tmpSchema);
                                } catch (Exception cleanupEx) {
                                    SafeDiagnostic.Transition("skin_plugin", "copy_schema_cleanup_error:" + cleanupEx.GetType().Name);
                                }
                            }
                        }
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
                string safeArgDir = Path.GetFullPath(dir).TrimEnd('\\', '/');
                if (safeArgDir.Length == 2 && safeArgDir[1] == ':') safeArgDir += "\\.";
                if (safeArgDir.IndexOf('"') < 0) {
                    string explorerExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                    using (Process.Start(new ProcessStartInfo { FileName = explorerExe, Arguments = "\"" + safeArgDir + "\"", UseShellExecute = false })) {
                        // Explorer opened
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "open_folder_error:" + ex.GetType().Name);
            }
            return dir;
        }
    }

    // OpenUI-style declarative Skin Schema v1.3 prompt generator & zero-script clipboard JSON importer.
    internal static class SkinClipboardImporter {
        const int MaxSkinJsonBytes = 256 * 1024;
        const int MaxTemplateElements = 64;
        const int MaxExpandedPrimitives = 256;

        static readonly string[] AllowedModes = { "horizontal", "vertical", "grid", "absolute" };
        static readonly string[] AllowedElementTypes = { "rect", "pill", "text", "bar", "ring", "icon", "image", "line", "brackets", "dots", "haze" };
        static readonly string[] ForbiddenTokens = {
            "<script", "</script", "javascript:", "vbscript:", "eval(", "function(", "new function",
            "http://", "https://", "file://", "data:", "webview", "webgl"
        };
        static readonly Regex HexColorRegex = new Regex(@"^#([0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        static readonly Regex DesignTokenRegex = new Regex(@"^\$[A-Za-z][A-Za-z0-9_-]{0,31}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        static readonly Regex SafeIdCharRegex = new Regex(@"[^a-zA-Z0-9\-_]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        internal static int ResolveCustomSkinSlotLimit(string tier) {
            int rank = LocalApiServer.TierRank(tier);
            if (rank >= 2) return Int32.MaxValue; // coffee / founder: unlimited
            if (rank == 1) return 3;              // supporter: up to 3 custom skins
            return 1;                             // free / trial: 1 custom skin
        }

        internal static int CountCustomSkins(string targetDirectory) {
            if (String.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory)) return 0;
            try {
                string[] files = Directory.GetFiles(targetDirectory, "*.json", SearchOption.TopDirectoryOnly);
                int count = 0;
                for (int i = 0; i < files.Length; i++) {
                    string fn = Path.GetFileName(files[i]);
                    if (SkinPluginLauncher.IsSafeSkinFileName(fn)) count++;
                }
                return count;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "count_custom_skins:" + ex.GetType().Name);
                // Fail closed so directory read errors cannot bypass custom skin slot limits.
                return Int32.MaxValue;
            }
        }

        internal static string BuildAiSkinPrompt(string tier = "free", string preset = "default") {
            int rank = LocalApiServer.TierRank(tier);
            string p = (preset ?? "default").Trim().ToLowerInvariant();
            string tierGuidance;
            string sampleTexture = "noise";
            string sampleEffectLine = "";
            string sampleAccent = "#38BDF8FF";
            string presetNote = "clean translucent glass card";

            if (rank >= 3) {
                tierGuidance = "6. [FOUNDER TIER UNLOCKED] You may use ALL pre-composited textures (\"noise\", \"ceramic\", \"brushedMetal\", \"carbon\", \"splitFlap\", \"acousticMesh\"), dual-rim glass (innerHighlightColor + innerRimColor), multi-stop gradients, and exclusive Founder effects: effect: \"champagneGold\" | \"holoPrism\" | \"acousticWave\", plus prismBorder: true.\n";
                if (p == "founder-gold") { sampleTexture = "acousticMesh"; sampleEffectLine = "    \"effect\": \"champagneGold\",\n"; sampleAccent = "#F5D08AFF"; presetNote = "18K champagne gold acoustic luxury panel"; }
                else if (p == "holo-prism") { sampleTexture = "noise"; sampleEffectLine = "    \"effect\": \"holoPrism\",\n    \"prismBorder\": true,\n"; sampleAccent = "#67E8F9FF"; presetNote = "holographic prism glass matrix"; }
                else if (p == "carbon-pro") { sampleTexture = "carbon"; sampleEffectLine = "    \"effect\": \"champagneGold\",\n"; sampleAccent = "#F5D08AFF"; presetNote = "carbon fiber + 18K champagne gold telemetry"; }
                else if (p == "brushed-hud") { sampleTexture = "brushedMetal"; sampleEffectLine = "    \"effect\": \"hudReticle\",\n"; sampleAccent = "#22D3EEFF"; presetNote = "brushed titanium tactical HUD"; }
                else if (p == "split-flap") { sampleTexture = "splitFlap"; sampleEffectLine = "    \"effect\": \"splitFlapRail\",\n"; sampleAccent = "#FBBF24FF"; presetNote = "airport mechanical split-flap board"; }
            } else if (rank >= 2) {
                tierGuidance = "6. [COFFEE TIER UNLOCKED] You may use dual-rim glass (innerHighlightColor + innerRimColor), multi-stop gradients, and pre-composited textures: \"none\" | \"noise\" | \"ceramic\" | \"brushedMetal\" | \"carbon\" | \"splitFlap\", plus effect: \"prismSweep\" | \"starPetals\" | \"hudReticle\" | \"splitFlapRail\" | \"neoBrutalFrame\".\n";
                if (p == "carbon-pro") { sampleTexture = "carbon"; sampleAccent = "#E5C158FF"; presetNote = "matte carbon fiber cockpit"; }
                else if (p == "brushed-hud") { sampleTexture = "brushedMetal"; sampleEffectLine = "    \"effect\": \"hudReticle\",\n"; sampleAccent = "#22D3EEFF"; presetNote = "brushed metal telemetry HUD"; }
                else if (p == "split-flap") { sampleTexture = "splitFlap"; sampleEffectLine = "    \"effect\": \"splitFlapRail\",\n"; sampleAccent = "#FBBF24FF"; presetNote = "mechanical split-flap board"; }
            } else if (rank == 1) {
                tierGuidance = "6. [SUPPORTER TIER UNLOCKED] You may use dual-rim glass (innerHighlightColor + innerRimColor), multi-stop canvas gradients (background -> backgroundEnd), textures \"none\" | \"noise\" | \"ceramic\", and classic effects \"prismSweep\" | \"starPetals\" | \"hudReticle\".\n";
            } else {
                tierGuidance = "6. [FREE TIER] Use clean static glass with textures \"none\" | \"noise\" | \"ceramic\" (textureOpacity 0..0.25). Advanced metal/carbon/prism effects auto-downgrade on Free tier.\n";
            }

            return "You are designing a declarative, zero-script JSON skin for MyFinder Transparent Skin Widget (Schema v1.3, a superset of Schema v1.2).\n"
                + "STYLE TARGET: " + presetNote + "\n"
                + "STRICT RULES:\n"
                + "1. Return ONLY a single valid JSON object (you may wrap it in ```json ... ```). NO scripts, NO expressions, NO URLs, NO HTML/WebView.\n"
                + "2. Use schema: 1 and schemaVersion: \"1.3\". Define OpenUI semantic color tokens under \"tokens\", override them per appearance in \"lightTokens\" (day) and \"darkTokens\" (night), and reference them via \"$tokenName\". Both appearances must be easy to read: dark text on the light surface, light text on the dark surface.\n"
                + "3. Allowed layout.mode: horizontal | vertical | grid | absolute. maxDevices: 1..8.\n"
                + "4. Allowed element types: rect, pill, text, bar (segments 0..32), ring (ticks 0..60), icon, line, brackets, dots, haze (soft radial glow). A bar or rect may add innerShadow {dx,dy,blur,color} and lip: true; a bar may set barStyle: flat | tube | segments. canvas.borderGradient {angle,width,stops:[{at:0,color},...,{at:100,color}]} draws a specular edge.\n"
                + "5. Colors must be #RRGGBB, #RRGGBBAA, \"transparent\", semantic (\"auto\", \"level\", \"charging\", \"low\"), or \"$token\".\n"
                + tierGuidance
                + "7. Text placeholders: {name}, {shortName}, {percentText}, {chargingIcon}, {transportShort}, {status}, {detailLine}, {budsSummary}, {dpiText}, {onlineCount}, {minPercentText}.\n\n"
                + "TEMPLATE:\n"
                + "```json\n"
                + "{\n"
                + "  \"schema\": 1,\n"
                + "  \"schemaVersion\": \"1.3\",\n"
                + "  \"id\": \"my-custom-glass\",\n"
                + "  \"name\": \"My Custom Glass\",\n"
                + "  \"category\": \"card\",\n"
                + "  \"tag\": \"AI Custom · v1.3\",\n"
                + "  \"author\": \"User\",\n"
                + "  \"description\": \"Custom translucent battery card generated with Schema v1.3\",\n"
                + "  \"tokens\": {\n"
                + "    \"glassHighlight\": \"#FFFFFF3C\",\n"
                + "    \"glassInnerRim\": \"#FFFFFF16\"\n"
                + "  },\n"
                + "  \"lightTokens\": {\n"
                + "    \"surface\": \"#F8FAFCF0\",\n"
                + "    \"surfaceElevated\": \"#E8EEF6F0\",\n"
                + "    \"surfaceSubtle\": \"#FFFFFFA8\",\n"
                + "    \"border\": \"#0F172A24\",\n"
                + "    \"textPrimary\": \"#0F172AFF\",\n"
                + "    \"textMuted\": \"#475569FF\",\n"
                + "    \"accent\": \"#0369A1FF\",\n"
                + "    \"track\": \"#0F172A1A\"\n"
                + "  },\n"
                + "  \"darkTokens\": {\n"
                + "    \"surface\": \"#101828E2\",\n"
                + "    \"surfaceElevated\": \"#1D2939EC\",\n"
                + "    \"surfaceSubtle\": \"#FFFFFF14\",\n"
                + "    \"border\": \"#FFFFFF28\",\n"
                + "    \"textPrimary\": \"#F8FAFCFF\",\n"
                + "    \"textMuted\": \"#94A3B8D8\",\n"
                + "    \"accent\": \"" + sampleAccent + "\",\n"
                + "    \"track\": \"#FFFFFF1E\"\n"
                + "  },\n"
                + "  \"canvas\": {\n"
                + "    \"padding\": 12,\n"
                + "    \"cornerRadius\": 20,\n"
                + "    \"background\": \"$surface\",\n"
                + "    \"backgroundEnd\": \"$surfaceElevated\",\n"
                + "    \"gradientAngle\": 145,\n"
                + "    \"innerHighlightColor\": \"$glassHighlight\",\n"
                + "    \"innerRimColor\": \"$glassInnerRim\",\n"
                + "    \"borderColor\": \"$border\",\n"
                + "    \"borderWidth\": 1.0,\n"
                + "    \"shadowOpacity\": 52,\n"
                + "    \"texture\": \"" + sampleTexture + "\",\n"
                + sampleEffectLine
                + "    \"textureOpacity\": 0.14\n"
                + "  },\n"
                + "  \"layout\": {\n"
                + "    \"mode\": \"vertical\",\n"
                + "    \"itemWidth\": 268,\n"
                + "    \"itemHeight\": 54,\n"
                + "    \"gap\": 8,\n"
                + "    \"headerHeight\": 28,\n"
                + "    \"maxDevices\": 5\n"
                + "  },\n"
                + "  \"elements\": [\n"
                + "    { \"type\": \"text\", \"x\": 14, \"y\": 10, \"width\": 140, \"height\": 20, \"text\": \"MY DESK\", \"fontSize\": 12, \"bold\": true, \"color\": \"$textPrimary\" },\n"
                + "    { \"type\": \"text\", \"anchor\": \"topRight\", \"x\": 14, \"y\": 10, \"width\": 110, \"height\": 20, \"text\": \"{onlineCount} ON · {minPercentText}\", \"fontSize\": 10, \"bold\": true, \"align\": \"right\", \"color\": \"$accent\" }\n"
                + "  ],\n"
                + "  \"deviceTemplate\": [\n"
                + "    { \"type\": \"rect\", \"x\": 0, \"y\": 0, \"width\": 268, \"height\": 54, \"cornerRadius\": 12, \"fill\": \"$surfaceSubtle\", \"stroke\": \"$border\", \"strokeWidth\": 1.0 },\n"
                + "    { \"type\": \"icon\", \"icon\": \"auto\", \"x\": 10, \"y\": 10, \"width\": 18, \"height\": 18, \"color\": \"$textPrimary\" },\n"
                + "    { \"type\": \"text\", \"x\": 34, \"y\": 8, \"width\": 166, \"height\": 18, \"text\": \"{name}\", \"fontSize\": 11.5, \"bold\": true, \"color\": \"$textPrimary\" },\n"
                + "    { \"type\": \"text\", \"x\": 202, \"y\": 8, \"width\": 56, \"height\": 18, \"text\": \"{chargingIcon}{percentText}\", \"fontSize\": 12.5, \"bold\": true, \"align\": \"right\", \"color\": \"$accent\" },\n"
                + "    { \"type\": \"text\", \"x\": 34, \"y\": 26, \"width\": 224, \"height\": 13, \"text\": \"{detailLine}\", \"fontSize\": 9.5, \"color\": \"$textMuted\" },\n"
                + "    { \"type\": \"bar\", \"x\": 10, \"y\": 43, \"width\": 248, \"height\": 5, \"cornerRadius\": 2.5, \"trackColor\": \"$track\", \"fill\": \"$accent\" }\n"
                + "  ]\n"
                + "}\n"
                + "```\n"
                + "Now describe your desired style (theme, colors, layout, density) below and generate the JSON:\n";
        }

        internal const int MaxClipboardChars = 262144;

        internal static string ExtractJsonFromClipboard(string rawText) {
            if (String.IsNullOrWhiteSpace(rawText)) return "";
            if (rawText.Length > MaxClipboardChars) return "";
            string text = rawText.Trim();
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1).Trim();

            // Strip Markdown code fences (```json ... ``` or ``` ... ```) if present.
            int fenceStart = text.IndexOf("```", StringComparison.Ordinal);
            if (fenceStart >= 0) {
                int lineEnd = text.IndexOf('\n', fenceStart + 3);
                if (lineEnd > fenceStart) {
                    int fenceEnd = text.IndexOf("```", lineEnd + 1, StringComparison.Ordinal);
                    if (fenceEnd > lineEnd) {
                        text = text.Substring(lineEnd + 1, fenceEnd - lineEnd - 1).Trim();
                    }
                }
            }

            // Locate the first balanced top-level JSON object { ... } (handles LLM prose before/after JSON).
            int firstBrace = text.IndexOf('{');
            if (firstBrace < 0) return text;
            int depth = 0;
            bool inStr = false;
            bool escaped = false;
            for (int i = firstBrace; i < text.Length; i++) {
                char c = text[i];
                if (inStr) {
                    if (escaped) { escaped = false; continue; }
                    if (c == '\\') { escaped = true; continue; }
                    if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') { inStr = true; continue; }
                if (c == '{') depth++;
                else if (c == '}') {
                    depth--;
                    if (depth == 0) {
                        return text.Substring(firstBrace, i - firstBrace + 1).Trim();
                    }
                }
            }
            return text.Substring(firstBrace).Trim();
        }

        internal static bool ValidateDeclarativeSkinJson(string jsonText, out string safeFileName, out string displayName, out string error) {
            safeFileName = null;
            displayName = null;
            error = null;
            if (String.IsNullOrWhiteSpace(jsonText)) {
                error = Localization.T("plugins.ai.err.empty", "剪贴板为空，请先复制 AI 生成的皮肤 JSON");
                return false;
            }
            if (jsonText.Length > MaxSkinJsonBytes) {
                error = Localization.T("plugins.ai.err.too_large", "皮肤 JSON 超过 256 KiB 安全上限");
                return false;
            }
            byte[] utf8 = Encoding.UTF8.GetBytes(jsonText);
            if (utf8.Length > MaxSkinJsonBytes) {
                error = Localization.T("plugins.ai.err.too_large", "皮肤 JSON 超过 256 KiB 安全上限");
                return false;
            }
            string lower = jsonText.ToLowerInvariant();
            for (int i = 0; i < ForbiddenTokens.Length; i++) {
                if (lower.IndexOf(ForbiddenTokens[i], StringComparison.Ordinal) >= 0) {
                    error = Localization.T("plugins.ai.err.forbidden_content", "皮肤 JSON 包含禁止的脚本、表达式或外部链接，已拦截");
                    return false;
                }
            }

            object parsed;
            try {
                parsed = PackJson.Parse(utf8);
            } catch (Exception) {
                error = Localization.T("plugins.ai.err.parse_failed", "JSON 语法无效，请检查括号与引号是否完整");
                return false;
            }
            var doc = parsed as Dictionary<string, object>;
            if (doc == null) {
                error = Localization.T("plugins.ai.err.not_object", "皮肤 JSON 顶层必须是对象");
                return false;
            }

            bool schemaOk = false;
            object schemaObj;
            if (doc.TryGetValue("schema", out schemaObj)) {
                var num = schemaObj as PackJson.Number;
                if (num != null && num.Text == "1") schemaOk = true;
                else {
                    error = Localization.T("plugins.ai.err.bad_schema", "不支持的皮肤 Schema 版本（仅支持 schema: 1 / schemaVersion: 1.x）");
                    return false;
                }
            }
            object svObj;
            if (doc.TryGetValue("schemaVersion", out svObj) && svObj is string) {
                string sv = ((string)svObj).Trim();
                if (sv == "1" || sv.StartsWith("1.", StringComparison.Ordinal)) schemaOk = true;
                else {
                    error = Localization.T("plugins.ai.err.bad_schema", "不支持的皮肤 Schema 版本（仅支持 schema: 1 / schemaVersion: 1.x）");
                    return false;
                }
            }
            if (!schemaOk) {
                error = Localization.T("plugins.ai.err.bad_schema", "不支持的皮肤 Schema 版本（仅支持 schema: 1 / schemaVersion: 1.x）");
                return false;
            }

            var layoutObj = GetDict(doc, "layout");
            string mode = GetString(layoutObj, "mode", "horizontal").Trim().ToLowerInvariant();
            if (Array.IndexOf(AllowedModes, mode) < 0) {
                error = Localization.T("plugins.ai.err.bad_layout", "皮肤 layout.mode 不在白名单内（horizontal / vertical / grid / absolute）");
                return false;
            }
            int maxDevices = Math.Max(1, Math.Min(8, GetInt(layoutObj, "maxDevices", 4)));

            var elements = GetList(doc, "elements");
            var deviceTemplate = GetList(doc, "deviceTemplate");
            int elCount = elements != null ? elements.Count : 0;
            int tplCount = deviceTemplate != null ? deviceTemplate.Count : 0;
            if (elCount + tplCount == 0 || elCount + tplCount > MaxTemplateElements || elCount + tplCount * maxDevices > MaxExpandedPrimitives) {
                error = Localization.T("plugins.ai.err.element_budget", "皮肤元素数量为空或超出安全预算（模板 <= 64，展开 <= 256）");
                return false;
            }

            string version = GetString(doc, "schemaVersion", "1.0").Trim();
            bool v13 = version != "1" && version != "1.0" && version != "1.1" && version != "1.2";
            if (!ValidateElementArray(elements, v13, out error)) return false;
            if (!ValidateElementArray(deviceTemplate, v13, out error)) return false;

            bool hasTokens = false;
            foreach (string block in new[] { "tokens", "lightTokens", "darkTokens" }) {
                var tokens = GetDict(doc, block);
                if (tokens == null) continue;
                hasTokens = true;
                foreach (var kv in tokens) {
                    string val = kv.Value as string;
                    if (!String.IsNullOrWhiteSpace(val) && !IsValidColorOrToken(val, false)) {
                        error = Localization.T("plugins.ai.err.bad_color", "皮肤包含非法颜色格式（仅允许 #RRGGBB、#RRGGBBAA、transparent、语义色或 $token）");
                        return false;
                    }
                }
            }

            var canvasObj = GetDict(doc, "canvas");
            if (canvasObj != null) {
                string[] colorKeys = { "background", "backgroundEnd", "innerHighlightColor", "innerRimColor", "borderColor" };
                for (int ci = 0; ci < colorKeys.Length; ci++) {
                    string cv = GetString(canvasObj, colorKeys[ci], "");
                    if (!String.IsNullOrWhiteSpace(cv) && !IsValidColorOrToken(cv, hasTokens)) {
                        error = Localization.T("plugins.ai.err.bad_color", "皮肤包含非法颜色格式（仅允许 #RRGGBB、#RRGGBBAA、transparent、语义色或 $token）");
                        return false;
                    }
                }
            }

            var ring = canvasObj != null ? GetDict(canvasObj, "borderGradient") : null;
            if (ring != null) {
                var stops = GetList(ring, "stops");
                bool ok = stops != null && stops.Count >= 2 && stops.Count <= 8;
                for (int si = 0; ok && si < stops.Count; si++) {
                    var stop = stops[si] as Dictionary<string, object>;
                    ok = stop != null && IsValidColorOrToken(GetString(stop, "color", ""), hasTokens);
                }
                if (!ok) {
                    error = Localization.T("plugins.ai.err.bad_color", "皮肤包含非法颜色格式（仅允许 #RRGGBB、#RRGGBBAA、transparent、语义色或 $token）");
                    return false;
                }
            }

            string rawId = GetString(doc, "id", "");
            string rawName = GetString(doc, "name", "");
            displayName = SkinPluginLauncher.SanitizeSingleLine(!String.IsNullOrWhiteSpace(rawName) ? rawName : rawId, 36);
            if (displayName.Length == 0) displayName = "AI Custom Skin";

            string baseId = SafeIdCharRegex.Replace((rawId ?? "").Trim(), "-").Trim('-', '_', '.');
            if (baseId.Length > 48) baseId = baseId.Substring(0, 48).TrimEnd('-', '_', '.');
            if (baseId.Length == 0) baseId = "ai-skin-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            if (baseId.StartsWith("supporter-", StringComparison.OrdinalIgnoreCase)) {
                baseId = "custom-" + baseId.Substring("supporter-".Length);
            }
            // Never allow imported skins to shadow built-in skins by filename/ID.
            if (IsBuiltInSkinId(baseId)) {
                baseId = "custom-" + baseId;
                if (baseId.Length > 48) baseId = baseId.Substring(0, 48).TrimEnd('-', '_', '.');
            }
            string candidate = baseId + ".json";
            if (!SkinPluginLauncher.IsSafeSkinFileName(candidate)) {
                candidate = "ai-skin-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".json";
            }
            safeFileName = candidate;
            return true;
        }

        static bool IsBuiltInSkinId(string id) {
            if (String.IsNullOrWhiteSpace(id)) return false;
            string low = id.Trim().ToLowerInvariant();
            string[] builtIns = {
                "analog-rack", "bento-glass", "braun-ceramic", "cyber-telemetry", "daylight-glass",
                "desktop-corner-grid", "glass-minimal", "ice-neumorph", "ink-crystal", "mond-minimal",
                "neon-hud-rings", "nothing-matrix", "obsidian-ultra-slim", "pro-telemetry-dock",
                "tws-earbuds-studio", "vertical-bars-card",
                "supporter-amber-glass", "supporter-aurora-pulse", "supporter-champagne-acoustic",
                "supporter-cyber-hud", "supporter-holo-prism", "supporter-neo-brutal",
                "supporter-obsidian-carbon", "supporter-sakura-bloom", "supporter-split-flap",
                "supporter-starlit-ink", "skin.schema"
            };
            return Array.IndexOf(builtIns, low) >= 0;
        }

        internal static bool TryImportFromClipboardText(string rawClipboardText, string targetDirectory, out string savedFileName, out string displayName, out string error) {
            return TryImportFromClipboardText(rawClipboardText, targetDirectory, "free", out savedFileName, out displayName, out error);
        }

        internal static bool TryImportFromClipboardText(string rawClipboardText, string targetDirectory, string userTier, out string savedFileName, out string displayName, out string error) {
            savedFileName = null;
            displayName = null;
            error = null;
            if (rawClipboardText != null && rawClipboardText.Length > MaxClipboardChars) {
                error = Localization.T("plugins.ai.err.too_large", "皮肤 JSON 超过 256 KiB 安全上限");
                return false;
            }
            string extracted = ExtractJsonFromClipboard(rawClipboardText);
            string fileName;
            if (!ValidateDeclarativeSkinJson(extracted, out fileName, out displayName, out error)) {
                return false;
            }
            if (String.IsNullOrWhiteSpace(targetDirectory) || !SkinPluginLauncher.IsLocalAbsolutePath(targetDirectory) || SkinPluginLauncher.HasReparsePointInPath(targetDirectory)) {
                error = Localization.T("plugins.folder.symlink_blocked", "自定义皮肤目录包含符号链接，已拒绝打开");
                return false;
            }
            try {
                string fullTargetDir = Path.GetFullPath(targetDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                Directory.CreateDirectory(targetDirectory);
                string finalPath = Path.Combine(targetDirectory, fileName);
                // Avoid silently overwriting an existing custom skin; pick a non-colliding suffix unless quota refuses it.
                if (File.Exists(finalPath)) {
                    string stem = Path.GetFileNameWithoutExtension(fileName);
                    for (int n = 2; n <= 99; n++) {
                        string alt = stem + "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".json";
                        string altPath = Path.Combine(targetDirectory, alt);
                        if (!File.Exists(altPath) && SkinPluginLauncher.IsSafeSkinFileName(alt)) {
                            fileName = alt;
                            finalPath = altPath;
                            break;
                        }
                    }
                }
                int slotLimit = ResolveCustomSkinSlotLimit(userTier);
                if (slotLimit < Int32.MaxValue && !File.Exists(finalPath)) {
                    int existingCount = CountCustomSkins(targetDirectory);
                    if (existingCount >= slotLimit) {
                        error = slotLimit == 1
                            ? Localization.T("plugins.ai.err.slot_limit_free", "免费档位自定义皮肤上限为 1 套（可覆盖同名皮肤，或升级支持者解锁 3 套 / 咖啡档位无限套数）")
                            : Localization.Format("plugins.ai.err.slot_limit_supporter", "当前档位自定义皮肤上限为 {0} 套（可覆盖同名皮肤，或补差升档咖啡/曜金解锁无限套数）", slotLimit);
                        return false;
                    }
                }
                if (SkinPluginLauncher.HasReparsePointInPath(finalPath)) {
                    error = Localization.T("plugins.folder.symlink_blocked", "自定义皮肤目录包含符号链接，已拒绝打开");
                    return false;
                }
                string resolvedFinal = Path.GetFullPath(finalPath);
                if (!resolvedFinal.StartsWith(fullTargetDir, StringComparison.OrdinalIgnoreCase)) {
                    error = Localization.T("plugins.folder.symlink_blocked", "自定义皮肤目录包含符号链接，已拒绝打开");
                    return false;
                }
                string tmp = finalPath + ".tmp." + Guid.NewGuid().ToString("N").Substring(0, 8);
                byte[] bytes = new UTF8Encoding(false).GetBytes(extracted + "\n");
                try {
                    using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                        if (!SkinPluginLauncher.TryVerifyOpenedLocalHandle(fs.SafeFileHandle)) {
                            error = Localization.T("plugins.folder.symlink_blocked", "自定义皮肤目录包含符号链接，已拒绝打开");
                            return false;
                        }
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(true);
                    }
                    AtkBattery.AtomicText.ReplaceFile(tmp, finalPath);
                } finally {
                    try {
                        if (File.Exists(tmp)) File.Delete(tmp);
                    } catch (IOException ex) {
                        SafeDiagnostic.Transition("skin_plugin", "ai_import_tmp_del:" + ex.GetType().Name);
                    }
                }
                savedFileName = fileName;
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("skin_plugin", "ai_import_write:" + ex.GetType().Name);
                error = Localization.Format("plugins.ai.err.save_failed", "保存皮肤文件失败：{0}", SafeDiagnostic.Clean(ex.Message));
                return false;
            }
        }

        static bool ValidateElementArray(List<object> list, bool v13, out string error) {
            error = null;
            if (list == null) return true;
            string[] colorKeys = { "fill", "fillEnd", "stroke", "color", "trackColor", "lowColor", "chargingColor", "haloColor" };
            for (int i = 0; i < list.Count; i++) {
                var el = list[i] as Dictionary<string, object>;
                if (el == null) {
                    error = Localization.T("plugins.ai.err.bad_element", "皮肤包含非法元素定义");
                    return false;
                }
                string type = GetString(el, "type", "").Trim().ToLowerInvariant();
                if (Array.IndexOf(AllowedElementTypes, type) < 0 || (type == "haze" && !v13)) {
                    error = Localization.T("plugins.ai.err.bad_element", "皮肤包含非法元素定义");
                    return false;
                }
                if (type == "image") {
                    string src = GetString(el, "src", "");
                    if (String.IsNullOrWhiteSpace(src) || src.IndexOf("..", StringComparison.Ordinal) >= 0 || src.IndexOf(':') >= 0 || src.StartsWith("/", StringComparison.Ordinal) || src.StartsWith("\\", StringComparison.Ordinal)) {
                        error = Localization.T("plugins.ai.err.bad_image_src", "皮肤 image.src 仅允许皮肤目录内安全相对 PNG 路径");
                        return false;
                    }
                }
                var shade = GetDict(el, "innerShadow");
                string shadeColor = shade != null ? GetString(shade, "color", null) : null;
                if (!String.IsNullOrWhiteSpace(shadeColor) && !IsValidColorOrToken(shadeColor, true)) {
                    error = Localization.T("plugins.ai.err.bad_color", "皮肤包含非法颜色格式（仅允许 #RRGGBB、#RRGGBBAA、transparent、语义色或 $token）");
                    return false;
                }
                for (int c = 0; c < colorKeys.Length; c++) {
                    string col = GetString(el, colorKeys[c], null);
                    if (!String.IsNullOrWhiteSpace(col) && !IsValidColorOrToken(col, true)) {
                        error = Localization.T("plugins.ai.err.bad_color", "皮肤包含非法颜色格式（仅允许 #RRGGBB、#RRGGBBAA、transparent、语义色或 $token）");
                        return false;
                    }
                }
            }
            return true;
        }

        static bool IsValidColorOrToken(string raw, bool allowSemanticAndDesignToken) {
            string s = (raw ?? "").Trim();
            if (String.Equals(s, "transparent", StringComparison.OrdinalIgnoreCase)) return true;
            if (HexColorRegex.IsMatch(s)) return true;
            if (allowSemanticAndDesignToken) {
                string low = s.ToLowerInvariant();
                if (low == "auto" || low == "level" || low == "charging" || low == "low") return true;
                if (DesignTokenRegex.IsMatch(s)) return true;
            }
            return false;
        }

        static Dictionary<string, object> GetDict(Dictionary<string, object> obj, string key) {
            if (obj == null) return null;
            object val;
            return obj.TryGetValue(key, out val) ? val as Dictionary<string, object> : null;
        }

        static List<object> GetList(Dictionary<string, object> obj, string key) {
            if (obj == null) return null;
            object val;
            return obj.TryGetValue(key, out val) ? val as List<object> : null;
        }

        static string GetString(Dictionary<string, object> obj, string key, string fallback) {
            if (obj == null) return fallback;
            object val;
            if (obj.TryGetValue(key, out val) && val is string) return (string)val;
            return fallback;
        }

        static int GetInt(Dictionary<string, object> obj, string key, int fallback) {
            if (obj == null) return fallback;
            object val;
            if (obj.TryGetValue(key, out val)) {
                var num = val as PackJson.Number;
                int n;
                if (num != null && Int32.TryParse(num.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out n)) {
                    return n;
                }
            }
            return fallback;
        }
    }
}
