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
        internal bool IsUserCustom;
    }

    internal sealed class SkinPluginOptions {
        internal string SkinName = SkinPluginLauncher.DefaultSkinFileName;
        internal bool ClickThrough;
        internal bool TopMost;
        internal int OpacityPercent = 100;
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
            armed=true;stopped=false;CircuitOpen=false;Status="看门狗已复位，正在等待插件运行";
        }
        internal void NoteLaunch(DateTime launchUtc,double graceSeconds=DefaultStartupGraceSeconds) {
            armed=true;stopped=false;nextAttempt=null;
            if(graceSeconds>0&&!Double.IsNaN(graceSeconds)&&!Double.IsInfinity(graceSeconds)) {
                double bounded=Math.Min(60.0,graceSeconds);
                startupGraceUntil=(DateTime.MaxValue-launchUtc).TotalSeconds>=bounded?launchUtc.AddSeconds(bounded):DateTime.MaxValue;
                Status="桌面插件正在启动…";
            } else {
                startupGraceUntil=null;
            }
        }
        internal void Stop(string reason) {
            stopped=true;armed=false;healthySince=null;nextAttempt=null;startupGraceUntil=null;
            Status=reason=="user_exit"?"用户已退出桌面插件，自动重启已暂停":"宿主已停止桌面插件，自动重启已暂停";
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
                Status="桌面插件运行正常";return false;
            }
            healthySince=null;
            if(!armed||CircuitOpen)return false;
            if(startupGraceUntil.HasValue) {
                double remaining=(startupGraceUntil.Value-now).TotalSeconds;
                if(remaining>0&&remaining<=60.0) {
                    Status="桌面插件正在启动…";
                    return false;
                }
                startupGraceUntil=null;
            }
            if(restarts.Count>=3) {
                CircuitOpen=true;nextAttempt=null;Status="桌面插件 10 分钟内已自动重启 3 次，已停止自动重启；请点击恢复并重启";return false;
            }
            int delay=backoff==0?3:backoff==1?10:30;
            if(!nextAttempt.HasValue||(nextAttempt.Value-now).TotalSeconds>delay+5) {
                nextAttempt=(DateTime.MaxValue-now).TotalSeconds>=delay?now.AddSeconds(delay):DateTime.MaxValue;
                Status="桌面插件意外退出，"+delay+" 秒后自动重启";return false;
            }
            if(now<nextAttempt.Value)return false;
            restarts.Enqueue(now);backoff=Math.Min(2,backoff+1);nextAttempt=null;
            Status="正在自动重启桌面插件（"+restarts.Count+"/3）";return true;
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
        }
        internal static string ExitStatePath {get{return Path.Combine(DefaultUserRoot,"exit-state.json");}}
        internal static string ReadExitReason() {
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
                        if(stateUtc<=DateTime.UtcNow.AddMinutes(1)&&(state.Reason=="user_exit"||state.Reason=="host_exit"))return state.Reason;
                    }
                }
            } catch(Exception ex){SafeDiagnostic.Transition("skin_plugin","exit_state:"+ex.GetType().Name);}
            return null;
        }
        internal static void PollWatchdog(DateTime now) {
            bool running=IsRunning();
            if(!Watchdog.Observe(now,running,running?null:ReadExitReason()))return;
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
        sealed class SkinMetadataDto {
            [DataMember(Name = "name")] public string Name;
            [DataMember(Name = "category")] public string Category;
            [DataMember(Name = "tag")] public string Tag;
            [DataMember(Name = "description")] public string Description;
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
                if (len == 0) return true;
                if (len >= sb.Capacity) {
                    if (attempt == 0 && len <= 4096) { cap = (int)len + 1; continue; }
                    return false;
                }
                string finalPath = sb.ToString(0, (int)len);
                if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return true;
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
                error = "未配置插件设置文件路径";
                return false;
            }
            if (!IsLocalAbsolutePath(path)) {
                error = "拒绝写入非本地绝对路径设置文件";
                return false;
            }
            if (HasReparsePointInPath(path)) {
                error = "拒绝写入符号链接设置文件";
                return false;
            }
            dto.Normalize();
            string tmp = path + ".tmp." + Process.GetCurrentProcess().Id + "." + Guid.NewGuid().ToString("N").Substring(0, 6);
            try {
                string dir = Path.GetDirectoryName(path);
                if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (HasReparsePointInPath(path) || HasReparsePointInPath(tmp)) {
                    error = "拒绝写入符号链接设置文件";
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
                        error = "拒绝写入符号链接设置文件";
                        return false;
                    }
                    fs.Write(payload, 0, payload.Length);
                    fs.Flush(true);
                }
                IOException lastIo = null;
                bool replaced = false;
                for (int attempt = 0; attempt < 3; attempt++) {
                    if (HasReparsePointInPath(path)) {
                        error = "拒绝写入符号链接设置文件";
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
                error = "写入插件设置失败：" + ex.Message;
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
            var dto = ReadSettingsDto();
            return new SkinPluginOptions {
                SkinName = dto.SkinName,
                ClickThrough = dto.ClickThrough,
                TopMost = dto.TopMost,
                OpacityPercent = dto.OpacityPercent
            };
        }

        internal static string ReadOptionsSignature() {
            var opts = ReadOptions();
            return (opts.SkinName ?? DefaultSkinFileName) + ":" + (opts.ClickThrough ? "1" : "0") + ":" + (opts.TopMost ? "1" : "0") + ":" + opts.OpacityPercent;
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
                    error = "无法获取插件设置写入锁";
                    return false;
                }
                if (!acquired) {
                    SafeDiagnostic.Transition("skin_plugin", "settings_lock_timeout");
                    error = "插件设置正在被其他进程写入，请稍后重试";
                    return false;
                }
                var dto = ReadSettingsDto();
                var opts = new SkinPluginOptions {
                    SkinName = dto.SkinName,
                    ClickThrough = dto.ClickThrough,
                    TopMost = dto.TopMost,
                    OpacityPercent = dto.OpacityPercent
                };
                if (mutate != null) mutate(opts);
                dto.SkinName = IsSafeSkinFileName(opts.SkinName) ? opts.SkinName : dto.SkinName;
                dto.ClickThrough = opts.ClickThrough;
                dto.TopMost = opts.TopMost;
                dto.OpacityPercent = Math.Max(25, Math.Min(100, opts.OpacityPercent));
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
            return String.Equals(fileName, "supporter-amber-glass.json", StringComparison.OrdinalIgnoreCase)
                || String.Equals(fileName, "supporter-aurora-pulse.json", StringComparison.OrdinalIgnoreCase)
                || String.Equals(fileName, "supporter-sakura-bloom.json", StringComparison.OrdinalIgnoreCase)
                || String.Equals(fileName, "supporter-starlit-ink.json", StringComparison.OrdinalIgnoreCase)
                || String.Equals(fileName, "supporter-obsidian-carbon.json", StringComparison.OrdinalIgnoreCase)
                || String.Equals(fileName, "supporter-cyber-hud.json", StringComparison.OrdinalIgnoreCase);
        }

        static int BuiltInOrder(string fileName) {
            if (String.Equals(fileName, "bento-glass.json", StringComparison.OrdinalIgnoreCase)) return 0;
            if (String.Equals(fileName, "daylight-glass.json", StringComparison.OrdinalIgnoreCase)) return 1;
            if (String.Equals(fileName, "nothing-matrix.json", StringComparison.OrdinalIgnoreCase)) return 2;
            if (String.Equals(fileName, "analog-rack.json", StringComparison.OrdinalIgnoreCase)) return 3;
            if (String.Equals(fileName, "cyber-telemetry.json", StringComparison.OrdinalIgnoreCase)) return 4;
            if (String.Equals(fileName, "mond-minimal.json", StringComparison.OrdinalIgnoreCase)) return 5;
            if (String.Equals(fileName, "glass-minimal.json", StringComparison.OrdinalIgnoreCase)) return 6;
            if (String.Equals(fileName, "neon-hud-rings.json", StringComparison.OrdinalIgnoreCase)) return 7;
            if (String.Equals(fileName, "vertical-bars-card.json", StringComparison.OrdinalIgnoreCase)) return 8;
            if (String.Equals(fileName, "desktop-corner-grid.json", StringComparison.OrdinalIgnoreCase)) return 9;
            if (String.Equals(fileName, "pro-telemetry-dock.json", StringComparison.OrdinalIgnoreCase)) return 10;
            if (String.Equals(fileName, "tws-earbuds-studio.json", StringComparison.OrdinalIgnoreCase)) return 11;
            if (String.Equals(fileName, "obsidian-ultra-slim.json", StringComparison.OrdinalIgnoreCase)) return 12;
            if (String.Equals(fileName, "supporter-amber-glass.json", StringComparison.OrdinalIgnoreCase)) return 13;
            if (String.Equals(fileName, "supporter-aurora-pulse.json", StringComparison.OrdinalIgnoreCase)) return 14;
            if (String.Equals(fileName, "supporter-sakura-bloom.json", StringComparison.OrdinalIgnoreCase)) return 15;
            if (String.Equals(fileName, "supporter-starlit-ink.json", StringComparison.OrdinalIgnoreCase)) return 16;
            if (String.Equals(fileName, "supporter-obsidian-carbon.json", StringComparison.OrdinalIgnoreCase)) return 17;
            if (String.Equals(fileName, "supporter-cyber-hud.json", StringComparison.OrdinalIgnoreCase)) return 18;
            return 100;
        }

        static string DefaultCategoryFor(string fileName) {
            int rank = BuiltInOrder(fileName);
            if ((rank >= 0 && rank <= 5) || rank == 10 || rank == 11 || rank >= 13) return "card";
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
                Tag = isUser ? "自定义皮肤" : "",
                Description = "",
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
                error = "非法皮肤文件名";
                return false;
            }
            string safeSkin = String.IsNullOrEmpty(skinFileName) ? null : skinFileName;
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
                    error = persistErr ?? "写入皮肤配置失败";
                    return false;
                }
                SendReload();
                return true;
            }
            if (String.IsNullOrWhiteSpace(executablePath)) {
                error = "未找到透明皮肤插件程序（MyFinderSkinWidget.exe）";
                return false;
            }
            if (!IsLocalAbsolutePath(executablePath) || HasReparsePointInPath(executablePath)) {
                error = "拒绝启动非本地绝对路径或符号链接插件程序";
                return false;
            }
            if (!File.Exists(executablePath)) {
                error = "未找到透明皮肤插件程序（MyFinderSkinWidget.exe）";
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
}
