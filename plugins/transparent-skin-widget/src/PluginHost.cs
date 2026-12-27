using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.AccessControl;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace MyFinderSkinWidget {
    [DataContract]
    internal sealed class PluginExitState {
        [DataMember(Name="reason")] public string Reason;
        [DataMember(Name="pid")] public int Pid;
        [DataMember(Name="utc")] public string Utc;
        // The main app this plugin belonged to, so a restarted main app does not take the old one's goodbye for its own.
        [DataMember(Name="hostPid",EmitDefaultValue=false)] public int HostPid;
        internal static int LaunchingHostPid() {
            int pid;
            return Int32.TryParse(Environment.GetEnvironmentVariable("MYFINDER_HOST_PID"),out pid)&&pid>0?pid:0;
        }
        internal static string DataRoot {
            get {
                string custom=Environment.GetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR");
                if(!String.IsNullOrWhiteSpace(custom)) {
                    string trimmed=custom.Trim();
                    if(trimmed.IndexOfAny(Path.GetInvalidPathChars())<0) {
                        try {
                            if(System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"\A[A-Za-z]:[\\/]")) {
                                string full=Path.GetFullPath(trimmed);
                                if(!SkinSecurity.IsLeafReparsePoint(full))return full;
                            }
                        } catch(Exception ex){Debug.WriteLine("skin_data_root: "+ex);}
                    }
                }
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MyFinderSkinWidget");
            }
        }
        internal static string PathName {get{return Path.Combine(DataRoot,"exit-state.json");}}
        internal static void Clear() {
            try {if(File.Exists(PathName))File.Delete(PathName);}
            catch(Exception ex){Debug.WriteLine("exit_state_clear: "+ex);}
        }
        internal static void Write(string reason) {
            Write(reason,LaunchingHostPid());
        }
        internal static void Write(string reason,int hostPid) {
            try {
                if(reason!="user_exit"&&reason!="host_exit")throw new ArgumentException("reason");
                Directory.CreateDirectory(DataRoot);
                string temp=PathName+".tmp";
                using(var stream=new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None)) {
                    var value=new PluginExitState {Reason=reason,Pid=Process.GetCurrentProcess().Id,Utc=DateTime.UtcNow.ToString("o"),HostPid=Math.Max(0,hostPid)};
                    new DataContractJsonSerializer(typeof(PluginExitState)).WriteObject(stream,value);stream.Flush(true);
                }
                if(File.Exists(PathName))File.Replace(temp,PathName,null);else File.Move(temp,PathName);
            } catch(Exception ex){Debug.WriteLine("exit_state_write: "+ex);}
        }
    }

    [DataContract]
    internal sealed class PluginSettings {
        [DataMember(Order = 1)] public int Schema = 1;
        [DataMember(Order = 2)] public string SkinName = "bento-glass.json";
        [DataMember(Order = 3)] public double AnchorXRatio = 0.92;
        [DataMember(Order = 4)] public double AnchorYRatio = 0.08;
        [DataMember(Order = 5)] public string MonitorDeviceName = "";
        [DataMember(Order = 6)] public bool ClickThrough;
        [DataMember(Order = 7)] public bool TopMost;
        [DataMember(Order = 8)] public int OpacityPercent = 100;
        [DataMember(Order = 9)] public List<CompanionSettings> Companions = CompanionSettings.NormalizeList(null);
        [DataMember(Order = 10)] public string ThemeOverride = PluginThemeResolver.Auto;

        [OnDeserializing]
        void OnDeserializing(StreamingContext context) {
            Schema = 1;
            SkinName = "bento-glass.json";
            AnchorXRatio = 0.92;
            AnchorYRatio = 0.08;
            MonitorDeviceName = "";
            OpacityPercent = 100;
            ThemeOverride = PluginThemeResolver.Auto;
        }

        internal void Normalize() {
            Schema = 1;
            if (!SkinSecurity.IsSafeRelativeAssetPath(SkinName) || !SkinName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) {
                SkinName = "bento-glass.json";
            }
            if (Double.IsNaN(AnchorXRatio) || Double.IsInfinity(AnchorXRatio)) AnchorXRatio = 0.92;
            if (Double.IsNaN(AnchorYRatio) || Double.IsInfinity(AnchorYRatio)) AnchorYRatio = 0.08;
            AnchorXRatio = Math.Max(0.0, Math.Min(1.0, AnchorXRatio));
            AnchorYRatio = Math.Max(0.0, Math.Min(1.0, AnchorYRatio));
            MonitorDeviceName = SkinSecurity.SanitizeUntrustedText(MonitorDeviceName ?? "", 64);
            OpacityPercent = Math.Max(25, Math.Min(100, OpacityPercent));
            Companions = CompanionSettings.NormalizeList(Companions);
            ThemeOverride = PluginThemeResolver.NormalizeOverride(ThemeOverride);
        }

        // Adopts external enable/disable switches in place: open windows keep referencing these entries.
        internal bool AdoptCompanionSwitches(PluginSettings source) {
            bool changed = false;
            for (int i = 0; i < Companions.Count; i++) {
                bool next = CompanionSettings.Find(source.Companions, Companions[i].Id).Enabled;
                changed |= Companions[i].Enabled != next;
                Companions[i].Enabled = next;
            }
            return changed;
        }

        internal static string DefaultUserSkinsDir {
            get {
                return Path.Combine(
                    PluginExitState.DataRoot,
                    "skins");
            }
        }

        internal static string DefaultPath {
            get {
                return Path.Combine(
                    PluginExitState.DataRoot,
                    "settings.json");
            }
        }

        internal static PluginSettings Load(string path) {
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) return new PluginSettings();
            for (int attempt = 0; attempt < 3; attempt++) {
                try {
                    byte[] raw;
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                        if (fs.Length <= 0 || fs.Length > 32768) return new PluginSettings();
                        raw = new byte[(int)fs.Length];
                        int off = 0;
                        while (off < raw.Length) {
                            int r = fs.Read(raw, off, raw.Length - off);
                            if (r <= 0) break;
                            off += r;
                        }
                        if (off != raw.Length) {
                            if (attempt < 2) { Thread.Sleep(20); continue; }
                            return new PluginSettings();
                        }
                    }
                    int start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                    var ser = new DataContractJsonSerializer(typeof(PluginSettings));
                    using (var ms = new MemoryStream(raw, start, raw.Length - start, false)) {
                        var parsed = ser.ReadObject(ms) as PluginSettings;
                        if (parsed == null) return new PluginSettings();
                        parsed.Normalize();
                        return parsed;
                    }
                } catch (IOException ex) {
                    if (attempt < 2) { Thread.Sleep(20); continue; }
                    Debug.WriteLine("PluginSettings.Load: " + ex.Message);
                    return new PluginSettings();
                } catch (UnauthorizedAccessException ex) {
                    if (attempt < 2) { Thread.Sleep(20); continue; }
                    Debug.WriteLine("PluginSettings.Load: " + ex.Message);
                    return new PluginSettings();
                } catch (Exception ex) {
                    Debug.WriteLine("PluginSettings.Load: " + ex.Message);
                    return new PluginSettings();
                }
            }
            return new PluginSettings();
        }

        internal const string SettingsWriteMutexName = @"Local\MyFinderSkinWidget_SettingsWrite";

        internal static void SaveAtomic(string path, PluginSettings settings) {
            if (String.IsNullOrWhiteSpace(path) || settings == null) return;
            settings.Normalize();
            string dir = Path.GetDirectoryName(path);
            if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp." + Process.GetCurrentProcess().Id + "." + Guid.NewGuid().ToString("N").Substring(0, 6);
            var ser = new DataContractJsonSerializer(typeof(PluginSettings));
            Mutex writeLock = null;
            bool acquired = false;
            try {
                try {
                    writeLock = new Mutex(false, SettingsWriteMutexName);
                    try {
                        acquired = writeLock.WaitOne(1500);
                    } catch (AbandonedMutexException) {
                        acquired = true;
                    }
                } catch (Exception ex) {
                    Debug.WriteLine("PluginSettings.SaveAtomic mutex: " + ex.Message);
                }
                using (var ms = new MemoryStream()) {
                    ser.WriteObject(ms, settings);
                    File.WriteAllBytes(tmp, ms.ToArray());
                }
                for (int attempt = 0; attempt < 3; attempt++) {
                    try {
                        if (File.Exists(path)) {
                            try {
                                File.Replace(tmp, path, null, true);
                                return;
                            } catch (IOException) {
                                File.Copy(tmp, path, true);
                                File.Delete(tmp);
                                return;
                            }
                        }
                        File.Move(tmp, path);
                        return;
                    } catch (IOException) {
                        if (attempt == 2) throw;
                        Thread.Sleep(25);
                    } catch (UnauthorizedAccessException) {
                        if (attempt == 2) throw;
                        Thread.Sleep(25);
                    }
                }
            } finally {
                if (File.Exists(tmp)) {
                    try { File.Delete(tmp); } catch (IOException) { /* best-effort cleanup */ }
                }
                if (acquired && writeLock != null) {
                    try { writeLock.ReleaseMutex(); } catch (ApplicationException) { /* not owned */ }
                }
                if (writeLock != null) writeLock.Dispose();
            }
        }
    }

    internal sealed class SkinPluginContext : ApplicationContext {
        internal const string ReloadEventName = @"Local\MyFinderSkinWidget_Cmd_Reload";
        internal const string RescueEventName = @"Local\MyFinderSkinWidget_Cmd_Rescue";
        internal const string ExitEventName = @"Local\MyFinderSkinWidget_Cmd_Exit";

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DestroyIcon(IntPtr hIcon);

        readonly string builtInSkinsDir;
        readonly string userSkinsDir;
        readonly string settingsPath;
        static readonly object ErrorLogGate = new object();
        static readonly TimeSpan ErrorRedactTimeout = TimeSpan.FromMilliseconds(200);

        static bool IsBidiOrLineSeparator(char c) {
            return c == '\u061C' || c == '\u200E' || c == '\u200F' || c == '\u2028' || c == '\u2029' ||
                (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069');
        }

        internal static string SanitizeErrorText(string raw, int maxLen = 280) {
            if (String.IsNullOrEmpty(raw) || maxLen <= 0) return "";
            string value = raw;
            try {
                const string start = @"(?<![A-Za-z0-9_-])", end = @"(?![A-Za-z0-9_-])";
                const string credential = @"[A-Za-z0-9._~+/\-]+=*";
                value = Regex.Replace(value, @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|$)", "[redacted-token]", RegexOptions.CultureInvariant, ErrorRedactTimeout);
                value = Regex.Replace(value, start + @"((?i:Authorization)\s*[:=：]\s*)(?:(?i:Bearer|Basic|Token)\s+)?" + credential + end, "$1[redacted-token]", RegexOptions.CultureInvariant, ErrorRedactTimeout);
                value = Regex.Replace(value, start + @"(?i:Bearer)(?:(?:\s+|%20|\+)+|\s*[:=：]\s*)" + credential + end, "[redacted-token]", RegexOptions.CultureInvariant, ErrorRedactTimeout);
                value = Regex.Replace(value, @"(?i)(Authorization%3A(?:%20|\+)*(?:(?:Bearer|Basic|Token)(?:%20|\+)+)?|token%3D)[A-Za-z0-9._~%\-]+", "[redacted-token]", RegexOptions.CultureInvariant, ErrorRedactTimeout);
                value = Regex.Replace(value, @"(?i)(?<![A-Za-z0-9_-])((?:Set-Cookie|Cookie|X-Api-Key)\s*[:=：]\s*)[^\r\n]+", "$1[redacted-token]", RegexOptions.CultureInvariant, ErrorRedactTimeout);
                value = Regex.Replace(value, @"(?i)((?:^|[?&;\s])(?:X-Amz-(?:Signature|Credential|Security-Token)|X-Goog-Signature|sig|Signature|Key-Pair-Id|token|access_token|password|auth)=)[^&\s""'#]+", "$1[redacted-token]", RegexOptions.CultureInvariant, ErrorRedactTimeout);
                value = Regex.Replace(value, start + @"(?:(?i:MF-SUP1|MF-LEASE1)\.[A-Za-z0-9._-]+|(?i:MFQQ|MF2F)(?:-|%2D)[A-Za-z0-9]+(?:(?:-|%2D)[A-Za-z0-9]+)*|gh[pousr]_[A-Za-z0-9_-]+|github_pat_[A-Za-z0-9_-]+|sk-[A-Za-z0-9_-]{6,})" + end, "[redacted-token]", RegexOptions.CultureInvariant, ErrorRedactTimeout);
                value = Regex.Replace(value, @"(?i)(?:(?<![A-Za-z0-9_])[a-z]:[\\/]|\\\\|(?:hid|usb|bthenum|bthledevice)[\\#])[^\r\n""'|]*", "[path]", RegexOptions.CultureInvariant, ErrorRedactTimeout);
            } catch (RegexMatchTimeoutException) {
                return "[redacted]";
            }
            var sb = new StringBuilder(Math.Min(value.Length, maxLen));
            for (int i = 0; i < value.Length && sb.Length < maxLen; i++) {
                char c = value[i];
                if (c == '\r' || c == '\n' || c == '\t') { sb.Append(' '); continue; }
                if (Char.IsControl(c) || IsBidiOrLineSeparator(c)) continue;
                if (Char.IsHighSurrogate(c)) {
                    if (i + 1 < value.Length && Char.IsLowSurrogate(value[i + 1])) {
                        if (sb.Length + 2 > maxLen) break;
                        sb.Append(c);
                        sb.Append(value[++i]);
                    }
                    continue;
                }
                if (Char.IsLowSurrogate(c)) continue;
                sb.Append(c);
            }
            return sb.ToString();
        }

        internal static void LogPluginError(string stage, Exception ex) {
            try {
                string safeStage = SanitizeErrorText(String.IsNullOrWhiteSpace(stage) ? "unknown" : stage, 64);
                string msg = SanitizeErrorText(ex != null ? (ex.GetType().Name + ": " + ex.Message) : "unknown", 280);
                Debug.WriteLine("SkinPlugin [" + safeStage + "] " + msg);
                string dir = Environment.GetEnvironmentVariable("MYFINDER_DATA_DIR");
                if (String.IsNullOrWhiteSpace(dir)) dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyFinderDeviceBattery");
                if (SkinSecurity.IsLeafReparsePoint(dir)) return;
                Directory.CreateDirectory(dir);
                if (SkinSecurity.IsLeafReparsePoint(dir)) return;
                string path = Path.Combine(dir, "skin-plugin-errors.log");
                if (SkinSecurity.IsLeafReparsePoint(path)) return;
                string line = DateTime.UtcNow.ToString("o") + " [" + safeStage + "] " + msg + Environment.NewLine;
                lock (ErrorLogGate) {
                    if (SkinSecurity.IsLeafReparsePoint(path)) return;
                    if (File.Exists(path) && new FileInfo(path).Length > 65536) {
                        File.WriteAllText(path, line, Encoding.UTF8);
                    } else {
                        File.AppendAllText(path, line, Encoding.UTF8);
                    }
                }
            } catch (Exception logEx) {
                Debug.WriteLine("LogPluginError: " + logEx.GetType().Name);
            }
        }
        readonly PluginSettings settings;
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly LayeredSkinWindow window;
        readonly AirPopWindow airPopWindow;
        readonly CompanionHost companions;
        readonly LocalApiClient apiClient;
        readonly System.Windows.Forms.Timer reloadDebounceTimer = new System.Windows.Forms.Timer { Interval = 220 };
        readonly System.Windows.Forms.Timer settingsDebounceTimer = new System.Windows.Forms.Timer { Interval = 180 };
        // One shot at the moment the current ticket runs out; stopped whenever there is nothing to expire.
        readonly System.Windows.Forms.Timer ticketExpiryTimer = new System.Windows.Forms.Timer();
        FileSystemWatcher builtInSkinWatcher;
        FileSystemWatcher userSkinWatcher;
        FileSystemWatcher settingsWatcher;
        EventWaitHandle reloadCmdEvent;
        EventWaitHandle rescueCmdEvent;
        EventWaitHandle exitCmdEvent;
        ManualResetEvent stopCmdWaiter;
        Thread commandWaiterThread;
        NotifyIcon trayIcon;
        Icon ownedTrayIcon;
        IntPtr ownedIconHandle = IntPtr.Zero;

        LoadedSkin activeSkin;
        ApiSnapshot latestSnapshot;
        readonly Dictionary<string, Bitmap> devicePhotoCache = new Dictionary<string, Bitmap>(StringComparer.Ordinal);
        readonly LinkedList<string> devicePhotoLru = new LinkedList<string>();
        readonly HashSet<string> devicePhotoFetching = new HashSet<string>(StringComparer.Ordinal);
        readonly Dictionary<string, DateTime> devicePhotoNegativeUtc = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        // The image revision each cached, failed or running fetch belongs to.
        readonly Dictionary<string, int> devicePhotoRevision = new Dictionary<string, int>(StringComparer.Ordinal);
        const int MaxDevicePhotoCache = 32;
        ApiConnectionState connectionState = ApiConnectionState.WaitingForApi;
        string statusHint = PluginText.T("正在检测 MyFinder 本机接口…");
        string reloadError = "";
        Action releaseSingleInstanceAction;
        bool exitRequested;
        bool disposed;

        internal SkinPluginContext(string skinsDirectory, string userSkinsDirectory, string settingsFilePath, string sessionFilePath, string overrideSkinName, bool resetOnStart, Action releaseSingleInstance = null) {
            PluginExitState.Clear();
            releaseSingleInstanceAction = releaseSingleInstance;
            builtInSkinsDir = Path.GetFullPath(skinsDirectory);
            userSkinsDir = String.IsNullOrWhiteSpace(userSkinsDirectory) ? null : Path.GetFullPath(userSkinsDirectory);
            settingsPath = settingsFilePath;
            settings = PluginSettings.Load(settingsPath);
            if (!String.IsNullOrWhiteSpace(overrideSkinName) && SkinSecurity.IsSafeRelativeAssetPath(overrideSkinName)) {
                settings.SkinName = overrideSkinName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? overrideSkinName : overrideSkinName + ".json";
                SaveSettingsSafe();
            }
            if (resetOnStart) {
                settings.ClickThrough = false;
                settings.AnchorXRatio = 0.5;
                settings.AnchorYRatio = 0.2;
                settings.MonitorDeviceName = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.DeviceName : "";
                SaveSettingsSafe();
            }

            BuildContextMenu();
            window = new LayeredSkinWindow(menu, settings.ClickThrough, settings.TopMost, settings.AnchorXRatio, settings.AnchorYRatio, settings.MonitorDeviceName, settings.OpacityPercent);
            window.AppearanceSource = ResolveAppearance;
            airPopWindow = new AirPopWindow { AppearanceSource = ResolveAppearance };
            companions = new CompanionHost(menu, delegate { return apiClient; }, MarshalToUiThread, ResolveAppearance);
            PluginContextMenu.DarkSource = delegate { return ResolveAppearance().Dark; };
            PluginContextMenu.ThemeKeySource = delegate { return ResolveAppearance().Theme; };
            companions.ConfigChanged += SaveSettingsSafe;
            window.PositionCommitted += OnPositionCommitted;
            window.RescueRequested += OnRescueRequested;
            window.ReloadRequested += OnExternalReloadRequested;
            window.ExitRequested += delegate { RequestExit("host_exit"); };
            window.TaskbarRecreated += RecreateTrayIcon;
            window.SessionUnlocked += delegate { if (apiClient != null) apiClient.TriggerReconnect(); };
            window.FormClosed += OnWindowFormClosed;

            reloadDebounceTimer.Tick += delegate {
                reloadDebounceTimer.Stop();
                ReloadActiveSkin();
            };
            settingsDebounceTimer.Tick += delegate {
                settingsDebounceTimer.Stop();
                SyncExternalSettingsIfChanged();
            };

            ticketExpiryTimer.Tick += delegate {
                ticketExpiryTimer.Stop();
                PushViewState();
            };

            LoadInitialSkin();
            StartSkinWatchers();
            StartSettingsWatcher();
            RecreateTrayIcon();

            PushViewState();
            window.Show();
            companions.ApplySettings(settings);
            StartCommandListener();

            string appData=Environment.GetEnvironmentVariable("MYFINDER_DATA_DIR");
            if(String.IsNullOrWhiteSpace(sessionFilePath)&&!String.IsNullOrWhiteSpace(appData))sessionFilePath=Path.Combine(appData,"api-session.json");
            apiClient = new LocalApiClient(sessionFilePath);
            apiClient.SnapshotReceived += OnSnapshotReceived;
            apiClient.MicroEventReceived += OnMicroEventReceived;
            apiClient.StateChanged += OnConnectionStateChanged;
            apiClient.MainSettingsChanged += delegate { MarshalToUiThread(SyncAppearance); };
            apiClient.Start();
        }

        internal PluginAppearance ResolveAppearance() {
            return PluginThemeResolver.Resolve(settings, latestSnapshot, connectionState);
        }

        void SyncAppearance() {
            window.SyncAppearance();
            airPopWindow.SyncAppearance();
            companions.SyncAppearance();
        }

        internal void SetThemeOverride(string value) {
            settings.ThemeOverride = PluginThemeResolver.NormalizeOverride(value);
            SaveSettingsSafe();
            SyncAppearance();
        }

        void StartCommandListener() {
            try {
                stopCmdWaiter = new ManualResetEvent(false);
                reloadCmdEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ReloadEventName);
                rescueCmdEvent = new EventWaitHandle(false, EventResetMode.AutoReset, RescueEventName);
                exitCmdEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
                try {
                    exitCmdEvent.Reset();
                } catch (Exception resetEx) {
                    LogPluginError("exit_event_reset", resetEx);
                }
                commandWaiterThread = new Thread(CommandWaiterLoop) {
                    IsBackground = true,
                    Name = "SkinPluginIpcWaiter"
                };
                commandWaiterThread.Start();
            } catch (Exception ex) {
                Debug.WriteLine("StartCommandListener: " + ex.Message);
            }
        }

        void CommandWaiterLoop() {
            var handles = new WaitHandle[] { stopCmdWaiter, reloadCmdEvent, rescueCmdEvent, exitCmdEvent };
            while (!disposed) {
                int idx;
                try {
                    idx = WaitHandle.WaitAny(handles);
                } catch (ObjectDisposedException) {
                    return;
                } catch (AbandonedMutexException) {
                    continue;
                } catch (Exception ex) {
                    Debug.WriteLine("CommandWaiterLoop: " + ex.Message);
                    return;
                }
                if (idx == 0 || disposed) return;
                if (idx == 1) MarshalToUiThread(OnExternalReloadRequested);
                else if (idx == 2) MarshalToUiThread(OnRescueRequested);
                else if (idx == 3) {
                    MarshalToUiThread(delegate { RequestExit("host_exit"); });
                    return;
                }
            }
        }

        bool MarshalToUiThread(Action action) {
            var target = window;
            if (disposed || action == null || target == null || target.IsDisposed || target.Disposing || !target.IsHandleCreated) return false;
            try {
                target.BeginInvoke((MethodInvoker)delegate {
                    if (disposed || target.IsDisposed || target.Disposing) return;
                    action();
                });
                return true;
            } catch (ObjectDisposedException) {
                return false;
            } catch (InvalidOperationException) {
                return false;
            }
        }

        void StartSettingsWatcher() {
            try {
                if (String.IsNullOrWhiteSpace(settingsPath)) return;
                string dir = Path.GetDirectoryName(settingsPath);
                string file = Path.GetFileName(settingsPath);
                if (String.IsNullOrEmpty(dir) || String.IsNullOrEmpty(file)) return;
                Directory.CreateDirectory(dir);
                var fsw = new FileSystemWatcher(dir, file) {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size
                };
                fsw.Changed += OnSettingsFileChanged;
                fsw.Created += OnSettingsFileChanged;
                fsw.Renamed += OnSettingsFileRenamed;
                fsw.Error += delegate(object s, ErrorEventArgs ev) {
                    LogPluginError("settings_fsw_error", ev != null ? ev.GetException() : null);
                };
                fsw.EnableRaisingEvents = true;
                settingsWatcher = fsw;
            } catch (Exception ex) {
                Debug.WriteLine("StartSettingsWatcher: " + ex.Message);
            }
        }

        void OnSettingsFileChanged(object sender, FileSystemEventArgs e) { ScheduleSettingsSyncOnUiThread(); }
        void OnSettingsFileRenamed(object sender, RenamedEventArgs e) { ScheduleSettingsSyncOnUiThread(); }

        void ScheduleSettingsSyncOnUiThread() {
            MarshalToUiThread(delegate {
                settingsDebounceTimer.Stop();
                settingsDebounceTimer.Start();
            });
        }

        void SyncExternalSettingsIfChanged() {
            var refreshed = PluginSettings.Load(settingsPath);
            if (settings.AdoptCompanionSwitches(refreshed)) companions.ApplySettings(settings);
            if (settings.ThemeOverride != refreshed.ThemeOverride) {
                settings.ThemeOverride = refreshed.ThemeOverride;
                SyncAppearance();
            }
            bool changed = !String.Equals(settings.SkinName, refreshed.SkinName, StringComparison.OrdinalIgnoreCase)
                || settings.ClickThrough != refreshed.ClickThrough
                || settings.TopMost != refreshed.TopMost
                || settings.OpacityPercent != refreshed.OpacityPercent;
            if (!changed) return;
            settings.SkinName = refreshed.SkinName;
            settings.ClickThrough = refreshed.ClickThrough;
            settings.TopMost = refreshed.TopMost;
            settings.OpacityPercent = refreshed.OpacityPercent;
            ApplyWindowOptions();
            ReloadActiveSkin();
        }

        void ApplyWindowOptions() {
            window.ApplyWindowOptions(settings.ClickThrough, settings.TopMost, settings.OpacityPercent);
            companions.ApplySettings(settings);
        }

        void OnExternalReloadRequested() {
            var refreshed = PluginSettings.Load(settingsPath);
            settings.AdoptCompanionSwitches(refreshed);
            settings.ThemeOverride = refreshed.ThemeOverride;
            settings.SkinName = refreshed.SkinName;
            settings.ClickThrough = refreshed.ClickThrough;
            settings.TopMost = refreshed.TopMost;
            settings.OpacityPercent = refreshed.OpacityPercent;
            ApplyWindowOptions();
            ReloadActiveSkin();
        }

        void LoadInitialSkin() {
            string target = ResolveSkinPath(settings.SkinName);
            if (!File.Exists(target)) {
                string[] available = DiscoverSkins();
                if (available.Length > 0) {
                    settings.SkinName = available[0];
                    target = ResolveSkinPath(settings.SkinName);
                }
            }
            ReloadActiveSkin();
        }

        // Skins that were merged into another one. The old name keeps working wherever it was saved.
        internal static readonly Dictionary<string, string> LegacySkinAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { "ice-neumorph.json", "ink-crystal.json" },
            { "daylight-glass.json", "pro-telemetry-dock.json" }
        };

        // A file that really exists under the old name always wins, in the user's folder first and then in the package.
        internal static string CanonicalSkinName(string name, string userDir, string builtInDir) {
            string target;
            if (String.IsNullOrEmpty(name) || !LegacySkinAliases.TryGetValue(name, out target)) return name;
            foreach (string dir in new[] { userDir, builtInDir }) {
                if (String.IsNullOrEmpty(dir)) continue;
                string path = Path.Combine(dir, name);
                if (!SkinSecurity.IsLeafReparsePoint(path) && File.Exists(path)) return name;
            }
            return target;
        }

        string ResolveSkinPath(string skinFileName) {
            bool isBuiltIn;
            return ResolveSkinPath(skinFileName, out isBuiltIn);
        }

        string ResolveSkinPath(string skinFileName, out bool isBuiltIn) {
            string name = CanonicalSkinName(skinFileName ?? "glass-minimal.json", userSkinsDir, builtInSkinsDir);
            if (!String.IsNullOrEmpty(userSkinsDir) && !String.Equals(userSkinsDir, builtInSkinsDir, StringComparison.OrdinalIgnoreCase)) {
                string userPath = Path.Combine(userSkinsDir, name);
                if (!SkinSecurity.IsLeafReparsePoint(userPath) && File.Exists(userPath)) {
                    isBuiltIn = false;
                    return userPath;
                }
            }
            isBuiltIn = true;
            return Path.Combine(builtInSkinsDir, name);
        }

        string[] DiscoverSkins() {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var names = new List<string>();
            CollectSkinFiles(builtInSkinsDir, seen, names, Int32.MaxValue);
            if (!String.IsNullOrEmpty(userSkinsDir) && !String.Equals(userSkinsDir, builtInSkinsDir, StringComparison.OrdinalIgnoreCase)) {
                string tier = "free";
                int tierRank = 0, rem = 0; string badge = "", memberNo = "";
                if (connectionState == ApiConnectionState.Connected) {
                    SkinEntitlementGate.HasValidMemoryTicket(latestSnapshot, DateTime.UtcNow, out tier, out tierRank, out rem, out badge, out memberNo);
                }
                int customLimit = tierRank >= 2 ? Int32.MaxValue : (tierRank == 1 ? 3 : 1);
                CollectSkinFiles(userSkinsDir, seen, names, customLimit);
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names.ToArray();
        }

        [DataContract]
        sealed class SkinNameDto {
            [DataMember(Name = "name")] public string Name;
        }

        // The skin's own display name for menus; a tidied file name is only the fallback for unnamed or unreadable files.
        internal static string SkinDisplayName(string path) {
            string name = "";
            try {
                byte[] raw;
                string error;
                if (SkinSecurity.TryReadBoundedRegularFile(path, SkinSecurity.MaxJsonBytes, out raw, out error) && raw.Length > 0) {
                    int start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                    using (var ms = new MemoryStream(raw, start, raw.Length - start, false)) {
                        var parsed = new DataContractJsonSerializer(typeof(SkinNameDto)).ReadObject(ms) as SkinNameDto;
                        if (parsed != null) name = SkinSecurity.SanitizeUntrustedText(parsed.Name, 48);
                    }
                }
            } catch (Exception ex) {
                Debug.WriteLine("skin_display_name: " + ex.GetType().Name);
            }
            if (name.Length > 0) return PluginText.T(name);
            string stem = Path.GetFileNameWithoutExtension(path) ?? "";
            if (stem.StartsWith("supporter-", StringComparison.OrdinalIgnoreCase)) stem = stem.Substring(10);
            stem = SkinSecurity.SanitizeUntrustedText(stem.Replace('-', ' ').Replace('_', ' '), 48);
            return stem.Length > 0 ? stem : PluginText.T("未命名皮肤");
        }

        static void CollectSkinFiles(string dir, HashSet<string> seen, List<string> names, int limit) {
            if (limit <= 0 || String.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            string[] files = Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            int added = 0;
            for (int i = 0; i < files.Length && added < limit; i++) {
                string name = Path.GetFileName(files[i]);
                if (String.Equals(name, "skin.schema.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (!SkinSecurity.IsLeafReparsePoint(files[i]) && seen.Add(name)) {
                    names.Add(name);
                    added++;
                }
            }
        }

        void ReloadActiveSkin() {
            bool isBuiltIn;
            // Written to disk with the next ordinary save.
            settings.SkinName = CanonicalSkinName(settings.SkinName, userSkinsDir, builtInSkinsDir);
            string path = ResolveSkinPath(settings.SkinName, out isBuiltIn);
            LoadedSkin next;
            string err;
            if (SkinLoader.TryLoadFromFile(path, out next, out err)) {
                next.IsBuiltIn = isBuiltIn;
                var prev = activeSkin;
                activeSkin = next;
                reloadError = "";
                if (prev != null) prev.Dispose();
            } else {
                reloadError = err ?? PluginText.T("皮肤加载失败");
            }
            UpdateTrayTooltip();
            PushViewState();
        }

        void StartSkinWatchers() {
            builtInSkinWatcher = CreateDirectoryWatcher(builtInSkinsDir);
            if (!String.IsNullOrEmpty(userSkinsDir) && !String.Equals(userSkinsDir, builtInSkinsDir, StringComparison.OrdinalIgnoreCase)) {
                try { Directory.CreateDirectory(userSkinsDir); } catch (Exception ex) { Debug.WriteLine("Create userSkinsDir: " + ex.Message); }
                userSkinWatcher = CreateDirectoryWatcher(userSkinsDir);
            }
        }

        FileSystemWatcher CreateDirectoryWatcher(string dir) {
            try {
                if (String.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
                var fsw = new FileSystemWatcher(dir) {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size
                };
                fsw.Changed += OnSkinDirChanged;
                fsw.Created += OnSkinDirChanged;
                fsw.Renamed += OnSkinDirRenamed;
                fsw.Error += delegate(object s, ErrorEventArgs ev) {
                    LogPluginError("skin_fsw_error", ev != null ? ev.GetException() : null);
                    ScheduleReloadOnUiThread();
                };
                fsw.EnableRaisingEvents = true;
                return fsw;
            } catch (Exception ex) {
                Debug.WriteLine("CreateDirectoryWatcher: " + ex.Message);
                return null;
            }
        }

        void OnSkinDirChanged(object sender, FileSystemEventArgs e) { ScheduleReloadOnUiThread(); }
        void OnSkinDirRenamed(object sender, RenamedEventArgs e) { ScheduleReloadOnUiThread(); }

        void ScheduleReloadOnUiThread() {
            MarshalToUiThread(delegate {
                reloadDebounceTimer.Stop();
                reloadDebounceTimer.Start();
            });
        }

        void OnSnapshotReceived(ApiSnapshot snap) {
            MarshalToUiThread(delegate {
                // Queued before its connection ended: the ticket and permissions it carries no longer apply.
                if (snap == null || (apiClient != null && snap.SessionGeneration != apiClient.SessionGeneration)) return;
                bool languageChanged = PluginText.Apply(snap.VisualPreferences);
                latestSnapshot = snap;
                connectionState = ApiConnectionState.Connected;
                statusHint = PluginText.T("已连接");
                SyncDevicePhotoCache(snap);
                if (languageChanged && airPopWindow != null) airPopWindow.RefreshLanguage();
                UpdateTrayTooltip();
                PushViewState();
            });
        }

        void ClearDevicePhotoCache() {
            foreach (var kv in devicePhotoCache) {
                if (kv.Value != null) kv.Value.Dispose();
            }
            devicePhotoCache.Clear();
            devicePhotoLru.Clear();
            devicePhotoNegativeUtc.Clear();
            devicePhotoRevision.Clear();
        }

        void DropDevicePhoto(string id) {
            Bitmap old;
            if (devicePhotoCache.TryGetValue(id, out old) && old != null) old.Dispose();
            devicePhotoCache.Remove(id);
            devicePhotoLru.Remove(id);
            devicePhotoNegativeUtc.Remove(id);
        }

        static ApiDeviceSnapshot FindDevice(ApiSnapshot snap, string id) {
            if (snap == null || snap.Devices == null || String.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < snap.Devices.Count; i++) {
                if (snap.Devices[i] != null && String.Equals(snap.Devices[i].Id, id, StringComparison.Ordinal)) return snap.Devices[i];
            }
            return null;
        }

        // Asked again when a fetch finishes: the user may have withdrawn the permission or picked another picture meanwhile.
        bool IsDevicePhotoStillWanted(string id, int revision, long generation) {
            if (connectionState != ApiConnectionState.Connected || latestSnapshot == null || latestSnapshot.SessionGeneration != generation) return false;
            if (latestSnapshot.VisualPreferences == null || !latestSnapshot.VisualPreferences.ShowDevicePhotos) return false;
            var dev = FindDevice(latestSnapshot, id);
            return dev != null && (dev.ImageRevision ?? -1) == revision;
        }

        void SyncDevicePhotoCache(ApiSnapshot snap) {
            bool want = snap != null && snap.VisualPreferences != null && snap.VisualPreferences.ShowDevicePhotos && snap.Devices != null;
            if (!want) {
                if (devicePhotoCache.Count > 0 || devicePhotoNegativeUtc.Count > 0) ClearDevicePhotoCache();
                return;
            }
            DateTime nowUtc = DateTime.UtcNow;
            for (int i = 0; i < snap.Devices.Count; i++) {
                var dev = snap.Devices[i];
                if (dev == null || String.IsNullOrEmpty(dev.Id)) continue;
                string id = dev.Id;
                // -1 stands for a main app that does not report revisions; the cache then behaves as it always has.
                int revision = dev.ImageRevision ?? -1;
                int known;
                if (devicePhotoRevision.TryGetValue(id, out known) && known != revision) DropDevicePhoto(id);
                devicePhotoRevision[id] = revision;
                if (revision == 0) continue;
                long generation = snap.SessionGeneration;
                if (devicePhotoCache.ContainsKey(id)) {
                    devicePhotoLru.Remove(id);
                    devicePhotoLru.AddLast(id);
                    continue;
                }
                DateTime negAt;
                if (devicePhotoNegativeUtc.TryGetValue(id, out negAt) && (nowUtc - negAt).TotalSeconds < 30.0) continue;
                if (!devicePhotoFetching.Add(id)) continue;
                var client = apiClient;
                if (client == null) { devicePhotoFetching.Remove(id); continue; }
                ThreadPool.QueueUserWorkItem(delegate {
                    Bitmap decoded = null;
                    try {
                        byte[] png = client.TryFetchDevicePhoto(id);
                        if (png != null && png.Length >= 8) {
                            using (var ms = new MemoryStream(png, false))
                            using (var tmp = Image.FromStream(ms, false, true)) {
                                if (tmp.Width > 0 && tmp.Width <= 256 && tmp.Height > 0 && tmp.Height <= 256) {
                                    decoded = new Bitmap(tmp.Width, tmp.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                                    using (var gg = Graphics.FromImage(decoded)) {
                                        gg.Clear(Color.Transparent);
                                        gg.DrawImage(tmp, 0, 0, tmp.Width, tmp.Height);
                                    }
                                }
                            }
                        }
                    } catch (Exception ex) {
                        Debug.WriteLine("DevicePhotoDecode: " + ex.GetType().Name);
                        if (decoded != null) { decoded.Dispose(); decoded = null; }
                    }
                    Bitmap ready = decoded;
                    bool queued = MarshalToUiThread(delegate {
                        devicePhotoFetching.Remove(id);
                        if (disposed || !IsDevicePhotoStillWanted(id, revision, generation)) {
                            if (ready != null) ready.Dispose();
                            if (!disposed && connectionState == ApiConnectionState.Connected) SyncDevicePhotoCache(latestSnapshot);
                            return;
                        }
                        if (ready == null) {
                            devicePhotoNegativeUtc[id] = DateTime.UtcNow;
                            return;
                        }
                        devicePhotoNegativeUtc.Remove(id);
                        Bitmap old;
                        if (devicePhotoCache.TryGetValue(id, out old) && old != null) old.Dispose();
                        devicePhotoCache[id] = ready;
                        devicePhotoLru.Remove(id);
                        devicePhotoLru.AddLast(id);
                        while (devicePhotoLru.Count > MaxDevicePhotoCache) {
                            string evict = devicePhotoLru.First.Value;
                            devicePhotoLru.RemoveFirst();
                            Bitmap eb;
                            if (devicePhotoCache.TryGetValue(evict, out eb) && eb != null) eb.Dispose();
                            devicePhotoCache.Remove(evict);
                        }
                        PushViewState();
                    });
                    if (!queued) {
                        if (ready != null) ready.Dispose();
                    }
                });
            }
        }

        void OnMicroEventReceived(ApiMicroEvent ev) {
            if (ev == null) return;
            MarshalToUiThread(delegate {
                if (window != null && !window.IsDisposed && !window.Disposing) {
                    window.ApplyMicroEvent(ev);
                }
                if (airPopWindow != null && !airPopWindow.IsDisposed && AirPopStateMachine.ShouldTriggerForMicroEvent(ev.Type)) {
                    bool microEnabled = latestSnapshot == null || latestSnapshot.VisualPreferences == null || (latestSnapshot.VisualPreferences.EnableMicroAnimations && !latestSnapshot.VisualPreferences.ReducedMotion);
                    if (microEnabled) {
                        var payload = BuildAirPopPayload(ev);
                        if (payload != null) {
                            Screen scr = ResolveAirPopScreen();
                            Rectangle[] avoid = (window != null && window.Visible && !window.Bounds.IsEmpty) ? new[] { window.Bounds } : null;
                            airPopWindow.ShowForPayload(payload, scr, avoid, AirPopEdge.RightBottom);
                        }
                    }
                }
            });
        }

        AirPopPayload BuildAirPopPayload(ApiMicroEvent ev) {
            if (ev == null) return null;
            ApiDeviceSnapshot matchedDev = FindDevice(latestSnapshot, ev.DeviceId);
            Bitmap photo = null;
            Bitmap cachedPhoto;
            bool photosAllowed = latestSnapshot != null && latestSnapshot.VisualPreferences != null && latestSnapshot.VisualPreferences.ShowDevicePhotos;
            if (photosAllowed && !String.IsNullOrEmpty(ev.DeviceId) && devicePhotoCache.TryGetValue(ev.DeviceId, out cachedPhoto) && cachedPhoto != null) {
                try { photo = new Bitmap(cachedPhoto); } catch (Exception ex) { Debug.WriteLine("AirPopClonePhoto: " + ex.GetType().Name); photo = null; }
            }
            string tier = "free";
            int tierRank = 0;
            int trialRem = 0;
            string trialBadge = "";
            string memberNo = "";
            if (connectionState == ApiConnectionState.Connected) {
                SkinEntitlementGate.HasValidMemoryTicket(latestSnapshot, DateTime.UtcNow, out tier, out tierRank, out trialRem, out trialBadge, out memberNo);
            }
            return new AirPopPayload {
                EventType = ev.Type,
                DeviceId = ev.DeviceId,
                DeviceName = !String.IsNullOrWhiteSpace(ev.Name) ? ev.Name : (matchedDev != null ? matchedDev.Name : PluginText.T("无线外设")),
                DeviceKind = !String.IsNullOrWhiteSpace(ev.Kind) ? ev.Kind : (matchedDev != null ? matchedDev.Kind : "device"),
                Percent = ev.Percent.HasValue ? ev.Percent : (matchedDev != null ? matchedDev.Percent : (int?)null),
                Charging = ev.Charging || (matchedDev != null && matchedDev.Charging),
                Buds = matchedDev != null ? matchedDev.Buds : null,
                DevicePhoto = photo,
                EntitlementTier = tier,
                TrialRemainingSeconds = trialRem,
                TrialBadgeText = trialBadge,
                MemberNo = memberNo
            };
        }

        Screen ResolveAirPopScreen() {
            var screens = Screen.AllScreens;
            if (screens != null && !String.IsNullOrEmpty(settings.MonitorDeviceName)) {
                for (int i = 0; i < screens.Length; i++) {
                    if (String.Equals(screens[i].DeviceName, settings.MonitorDeviceName, StringComparison.OrdinalIgnoreCase)) return screens[i];
                }
            }
            return Screen.PrimaryScreen;
        }

        void OnConnectionStateChanged(ApiConnectionState state, string hint) {
            MarshalToUiThread(delegate {
                // The snapshot that made the connection good has already been applied together with this state.
                if (state == ApiConnectionState.Connected) return;
                // A ticket is only good on the connection that verified it.
                if (latestSnapshot != null) latestSnapshot.SupporterSession = null;
                connectionState = state;
                statusHint = hint ?? "";
                UpdateTrayTooltip();
                PushViewState();
            });
        }

        void OnPositionCommitted(double rx, double ry, string mon) {
            settings.AnchorXRatio = rx;
            settings.AnchorYRatio = ry;
            settings.MonitorDeviceName = mon ?? "";
            SaveSettingsSafe();
        }

        void OnRescueRequested() {
            settings.ClickThrough = false;
            settings.AnchorXRatio = 0.5;
            settings.AnchorYRatio = 0.2;
            settings.MonitorDeviceName = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.DeviceName : "";
            SaveSettingsSafe();
            window.ResetPositionAndUnlock();
            companions.ApplySettings(settings);
            UpdateTrayTooltip();
        }

        void PushViewState() {
            DateTime nowUtc = DateTime.UtcNow;
            if (window != null && !window.IsDisposed) {
                window.ApplyViewState(activeSkin, latestSnapshot, connectionState, statusHint, reloadError, nowUtc, devicePhotoCache);
            }
            if (airPopWindow != null && !airPopWindow.IsDisposed) {
                string tier = "free";
                int tierRank = 0, trialRem = 0;
                string trialBadge = "", memberNo = "";
                if (connectionState == ApiConnectionState.Connected) {
                    SkinEntitlementGate.HasValidMemoryTicket(latestSnapshot, nowUtc, out tier, out tierRank, out trialRem, out trialBadge, out memberNo);
                }
                airPopWindow.RefreshEntitlement(tier, trialRem, trialBadge, memberNo, nowUtc);
            }
            companions.UpdateState(latestSnapshot, connectionState);
            ArmTicketExpiry(nowUtc);
        }

        void ArmTicketExpiry(DateTime nowUtc) {
            ticketExpiryTimer.Stop();
            int? left = connectionState == ApiConnectionState.Connected ? SkinEntitlementGate.MillisecondsToExpiry(latestSnapshot, nowUtc) : null;
            if (!left.HasValue || disposed || exitRequested) return;
            ticketExpiryTimer.Interval = left.Value;
            ticketExpiryTimer.Start();
        }

        void SaveSettingsSafe() {
            try {
                PluginSettings.SaveAtomic(settingsPath, settings);
            } catch (Exception ex) {
                LogPluginError("settings_save", ex);
            }
        }

        internal static void DisposeMenuItems(ToolStripItemCollection items) {
            if (items == null) return;
            while (items.Count > 0) {
                var item = items[items.Count - 1];
                var drop = item as ToolStripDropDownItem;
                if (drop != null && drop.HasDropDown) {
                    DisposeMenuItems(drop.DropDownItems);
                }
                if (item != null) item.Dispose();
                if (items.Count > 0 && Object.ReferenceEquals(items[items.Count - 1], item)) {
                    items.RemoveAt(items.Count - 1);
                }
            }
        }

        void BuildContextMenu() {
            PluginContextMenu.Apply(menu);
            menu.Opening += delegate {
                DisposeMenuItems(menu.Items);

                var skinsSub = new ToolStripMenuItem(PluginText.T("切换透明皮肤"));
                string[] allSkins = DiscoverSkins();
                for (int i = 0; i < allSkins.Length; i++) {
                    string file = allSkins[i];
                    var item = new ToolStripMenuItem(SkinDisplayName(ResolveSkinPath(file)).Replace("&", "&&")) {
                        Checked = String.Equals(file, settings.SkinName, StringComparison.OrdinalIgnoreCase)
                    };
                    item.Click += delegate {
                        settings.SkinName = file;
                        SaveSettingsSafe();
                        ReloadActiveSkin();
                    };
                    skinsSub.DropDownItems.Add(item);
                }
                if (allSkins.Length == 0) {
                    skinsSub.DropDownItems.Add(new ToolStripMenuItem(PluginText.T("（skins 目录暂无皮肤）")) { Enabled = false });
                }
                menu.Items.Add(skinsSub);

                var companionSub = new ToolStripMenuItem(PluginText.T("桌面伴生摆件"));
                for (int i = 0; i < settings.Companions.Count; i++) {
                    CompanionSettings companion = settings.Companions[i];
                    var item = new ToolStripMenuItem(CompanionIds.Label(companion.Id)) { Checked = companion.Enabled };
                    item.Click += delegate {
                        companion.Enabled = !companion.Enabled;
                        SaveSettingsSafe();
                        companions.ApplySettings(settings);
                    };
                    companionSub.DropDownItems.Add(item);
                }
                menu.Items.Add(companionSub);
                menu.Items.Add(BuildAppearanceMenu());

                var reloadItem = new ToolStripMenuItem(PluginText.T("重新加载皮肤"));
                reloadItem.Click += delegate { ReloadActiveSkin(); };
                menu.Items.Add(reloadItem);

                var openDirItem = new ToolStripMenuItem(PluginText.T("打开自定义皮肤目录"));
                openDirItem.Click += delegate {
                    try {
                        string dirToOpen = !String.IsNullOrEmpty(userSkinsDir) ? userSkinsDir : builtInSkinsDir;
                        Directory.CreateDirectory(dirToOpen);
                        string builtInSchema = Path.Combine(builtInSkinsDir, "skin.schema.json");
                        string destSchema = Path.Combine(dirToOpen, "skin.schema.json");
                        if (File.Exists(builtInSchema) && !File.Exists(destSchema)) File.Copy(builtInSchema, destSchema, false);
                        string explorerExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                        Process.Start(new ProcessStartInfo { FileName = explorerExe, Arguments = "\"" + dirToOpen + "\"", UseShellExecute = false });
                    } catch (Exception ex) {
                        Debug.WriteLine("Open skins dir: " + ex.Message);
                    }
                };
                menu.Items.Add(openDirItem);

                menu.Items.Add(new ToolStripSeparator());

                var ctItem = new ToolStripMenuItem(PluginText.T("锁定位置（鼠标穿透）")) { Checked = settings.ClickThrough };
                ctItem.Click += delegate {
                    settings.ClickThrough = !settings.ClickThrough;
                    SaveSettingsSafe();
                    ApplyWindowOptions();
                    UpdateTrayTooltip();
                };
                menu.Items.Add(ctItem);

                var topItem = new ToolStripMenuItem(PluginText.T("总在最前")) { Checked = settings.TopMost };
                topItem.Click += delegate {
                    settings.TopMost = !settings.TopMost;
                    SaveSettingsSafe();
                    ApplyWindowOptions();
                };
                menu.Items.Add(topItem);

                var resetItem = new ToolStripMenuItem(PluginText.T("归位并解锁"));
                resetItem.Click += delegate { OnRescueRequested(); };
                menu.Items.Add(resetItem);

                menu.Items.Add(new ToolStripSeparator());

                var reconnectItem = new ToolStripMenuItem(PluginText.T("重连 MyFinder 本机接口"));
                reconnectItem.Click += delegate { if (apiClient != null) apiClient.TriggerReconnect(); };
                menu.Items.Add(reconnectItem);

                var helpItem = new ToolStripMenuItem(PluginText.T("如何开启本机只读开放接口…"));
                helpItem.Click += delegate {
                    MessageBox.Show(
                        PluginText.T("本插件通过 MyFinder 主程序的本机只读开放接口（127.0.0.1 SSE）获取实时电量，不触碰外设驱动。\n\n")
                        + PluginText.T("开启步骤：\n")
                        + PluginText.T("1. 打开 MyFinder Device Battery「控制中心 → 设置」\n")
                        + PluginText.T("2. 开启「本机只读开放接口（JSON-RPC 2.0）」\n")
                        + PluginText.T("3. 本插件会在 1–3 秒内自动连接并刷新皮肤。\n\n")
                        + PluginText.T("鼠标穿透时，按住 Ctrl + 左 Alt 悬停在皮肤上可临时拖动，或右键本托盘图标解锁。"),
                        PluginText.T("MyFinder 透明皮肤插件"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                };
                menu.Items.Add(helpItem);

                menu.Items.Add(new ToolStripSeparator());
                var exitItem = new ToolStripMenuItem(PluginText.T("退出透明皮肤插件"));
                exitItem.Click += delegate { RequestExit("user_exit"); };
                menu.Items.Add(exitItem);
                PluginContextMenu.SyncMenuTheme(menu);
            };
        }

        ToolStripMenuItem BuildAppearanceMenu() {
            var sub = new ToolStripMenuItem(PluginText.T("外观与不透明度"));
            string[] values = { PluginThemeResolver.Auto, PluginThemeResolver.Light, PluginThemeResolver.Dark };
            string[] labels = { PluginText.T("跟随主程序/系统（默认）"), PluginText.T("始终浅色外观"), PluginText.T("始终深色外观") };
            for (int i = 0; i < values.Length; i++) {
                string value = values[i];
                var item = new ToolStripMenuItem(labels[i]) { Checked = settings.ThemeOverride == value };
                item.Click += delegate { SetThemeOverride(value); };
                sub.DropDownItems.Add(item);
            }
            sub.DropDownItems.Add(new ToolStripSeparator());
            foreach (int step in new[] { 100, 85, 70, 55 }) {
                int percent = step;
                var item = new ToolStripMenuItem(PluginText.T("不透明度 ") + percent + "%") { Checked = settings.OpacityPercent == percent };
                item.Click += delegate {
                    settings.OpacityPercent = percent;
                    SaveSettingsSafe();
                    ApplyWindowOptions();
                };
                sub.DropDownItems.Add(item);
            }
            return sub;
        }

        void RecreateTrayIcon() {
            if (disposed) return;
            DisposeTrayIcon();
            ownedTrayIcon = CreatePluginTrayIcon(out ownedIconHandle);
            trayIcon = new NotifyIcon {
                Icon = ownedTrayIcon,
                ContextMenuStrip = menu,
                Visible = true
            };
            trayIcon.DoubleClick += delegate { OnRescueRequested(); };
            UpdateTrayTooltip();
        }

        void UpdateTrayTooltip() {
            if (trayIcon == null) return;
            string skinLabel = activeSkin != null && activeSkin.Document != null ? PluginText.T(activeSkin.Document.Name) : settings.SkinName;
            string stateLabel = connectionState == ApiConnectionState.Connected ? PluginText.T("已连接")
                : connectionState == ApiConnectionState.WaitingForApi ? PluginText.T("等待本机接口")
                : connectionState == ApiConnectionState.Unauthorized ? PluginText.T("令牌失效")
                : PluginText.T("离线重连中");
            string text = PluginText.T("MyFinder 皮肤 · ") + skinLabel + " (" + stateLabel + ")";
            if (!String.IsNullOrEmpty(reloadError)) text = PluginText.T("MyFinder 皮肤错误 · ") + skinLabel;
            if (text.Length > 63) text = text.Substring(0, 62) + "…";
            trayIcon.Text = text;
        }

        static Icon CreatePluginTrayIcon(out IntPtr handle) {
            using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var bg = new SolidBrush(Color.FromArgb(235, 16, 24, 38))) g.FillEllipse(bg, 2, 2, 28, 28);
                using (var ring = new Pen(Color.FromArgb(255, 56, 189, 248), 3f)) g.DrawArc(ring, 5, 5, 22, 22, -90, 270);
                using (var dot = new SolidBrush(Color.FromArgb(255, 34, 197, 94))) g.FillEllipse(dot, 12, 12, 8, 8);
                handle = bmp.GetHicon();
                return Icon.FromHandle(handle);
            }
        }

        void DisposeTrayIcon() {
            if (trayIcon != null) {
                trayIcon.Visible = false;
                trayIcon.Dispose();
                trayIcon = null;
            }
            if (ownedTrayIcon != null) {
                ownedTrayIcon.Dispose();
                ownedTrayIcon = null;
            }
            if (ownedIconHandle != IntPtr.Zero) {
                DestroyIcon(ownedIconHandle);
                ownedIconHandle = IntPtr.Zero;
            }
        }

        internal void ReleaseSingleInstance() {
            var release = Interlocked.Exchange(ref releaseSingleInstanceAction, null);
            if (release == null) return;
            try {
                release();
            } catch (Exception ex) {
                LogPluginError("mutex_release", ex);
            }
        }

        void OnWindowFormClosed(object sender, FormClosedEventArgs e) {
            if (disposed || exitRequested) return;
            // Unexpected window destruction must exit the process without writing user_exit/host_exit
            // so the host watchdog can detect and restart cleanly instead of seeing an invisible zombie.
            ReleaseSingleInstance();
            ExitThread();
        }

        internal void RequestExit(string reason) {
            exitRequested = true;
            ticketExpiryTimer.Stop();
            int hostPid = apiClient != null ? apiClient.LastHostPid : 0;
            PluginExitState.Write(reason, hostPid > 0 ? hostPid : PluginExitState.LaunchingHostPid());
            // Release the single-instance mutex before blocking Dispose() joins (~1.7s) so host
            // restart/--takeover or quick stop->relaunch never collides with a dying instance.
            ReleaseSingleInstance();
            if (window != null && !window.IsDisposed) {
                window.AllowClose();
                try { window.Hide(); } catch (Exception ex) { LogPluginError("window_hide", ex); }
            }
            companions.Dispose();
            ExitThread();
        }

        protected override void Dispose(bool disposing) {
            if (disposed) return;
            disposed = true;
            if (disposing) {
                ReleaseSingleInstance();
                if (stopCmdWaiter != null) {
                    try { stopCmdWaiter.Set(); } catch (ObjectDisposedException ex) { Debug.WriteLine("stopCmdWaiter.Set: " + ex.Message); }
                }
                if (commandWaiterThread != null && commandWaiterThread.IsAlive) {
                    try { commandWaiterThread.Join(500); } catch (Exception ex) { Debug.WriteLine("commandWaiterThread.Join: " + ex.Message); }
                    commandWaiterThread = null;
                }
                if (stopCmdWaiter != null) { stopCmdWaiter.Dispose(); stopCmdWaiter = null; }
                if (reloadCmdEvent != null) { reloadCmdEvent.Dispose(); reloadCmdEvent = null; }
                if (rescueCmdEvent != null) { rescueCmdEvent.Dispose(); rescueCmdEvent = null; }
                if (exitCmdEvent != null) { exitCmdEvent.Dispose(); exitCmdEvent = null; }
                reloadDebounceTimer.Stop();
                reloadDebounceTimer.Dispose();
                settingsDebounceTimer.Stop();
                settingsDebounceTimer.Dispose();
                ticketExpiryTimer.Dispose();
                PluginContextMenu.DarkSource = null;
            PluginContextMenu.ThemeKeySource = null;
                if (settingsWatcher != null) {
                    settingsWatcher.EnableRaisingEvents = false;
                    settingsWatcher.Dispose();
                    settingsWatcher = null;
                }
                if (builtInSkinWatcher != null) {
                    builtInSkinWatcher.EnableRaisingEvents = false;
                    builtInSkinWatcher.Dispose();
                    builtInSkinWatcher = null;
                }
                if (userSkinWatcher != null) {
                    userSkinWatcher.EnableRaisingEvents = false;
                    userSkinWatcher.Dispose();
                    userSkinWatcher = null;
                }
                if (apiClient != null) apiClient.Dispose();
                ClearDevicePhotoCache();
                DisposeTrayIcon();
                companions.Dispose();
                if (airPopWindow != null && !airPopWindow.IsDisposed) {
                    airPopWindow.AllowClose();
                    airPopWindow.Close();
                    airPopWindow.Dispose();
                }
                if (window != null && !window.IsDisposed) {
                    window.FormClosed -= OnWindowFormClosed;
                    window.AllowClose();
                    window.Close();
                    window.Dispose();
                }
                if (activeSkin != null) {
                    activeSkin.Dispose();
                    activeSkin = null;
                }
                DisposeMenuItems(menu.Items);
                menu.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal static class Program {
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        static void SignalRunningInstance(string eventName, uint windowMessage) {
            EventWaitHandle ev = null;
            try {
                if (EventWaitHandle.TryOpenExisting(eventName, EventWaitHandleRights.Modify, out ev)) {
                    if (ev.Set()) return;
                }
            } catch (Exception ex) {
                Debug.WriteLine("SignalRunningInstance event: " + ex.Message);
            } finally {
                if (ev != null) ev.Dispose();
            }
            if (windowMessage == 0) return;
            uint selfPid;
            using (var selfProc = Process.GetCurrentProcess()) {
                selfPid = (uint)selfProc.Id;
            }
            var pids = new HashSet<uint>();
            Process[] procs = null;
            try {
                procs = Process.GetProcessesByName("MyFinderSkinWidget");
                for (int i = 0; i < procs.Length; i++) {
                    try {
                        uint pid = (uint)procs[i].Id;
                        if (pid != selfPid) pids.Add(pid);
                    } catch (Exception ex) {
                        Debug.WriteLine("SignalRunningInstance pid: " + ex.Message);
                    }
                }
            } catch (Exception ex) {
                Debug.WriteLine("SignalRunningInstance procs: " + ex.Message);
            } finally {
                if (procs != null) {
                    for (int i = 0; i < procs.Length; i++) {
                        try { procs[i].Dispose(); } catch (Exception ex) { Debug.WriteLine("SignalRunningInstance dispose: " + ex.Message); }
                    }
                }
            }
            if (pids.Count == 0) return;
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam) {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pids.Contains(pid)) PostMessage(hWnd, windowMessage, IntPtr.Zero, IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
        }

        [STAThread]
        static int Main(string[] args) {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) {
                SkinPluginContext.LogPluginError("ui_thread", e != null ? e.Exception : null);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) {
                SkinPluginContext.LogPluginError("domain_unhandled", e != null ? (e.ExceptionObject as Exception) : null);
            };
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string skinsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "skins");
            bool customSkinsDirSpecified = false;
            string skinName = null;
            string sessionPath = null;
            string previewDir = null;
            bool resetOnStart = false;
            bool exitRunning = false;

            for (int i = 0; i < args.Length; i++) {
                string a = args[i];
                if (a == "--reset") resetOnStart = true;
                else if (a == "--exit") exitRunning = true;
                else if (a == "--skins-dir" && i + 1 < args.Length) { skinsDir = args[++i]; customSkinsDirSpecified = true; }
                else if (a == "--skin" && i + 1 < args.Length) skinName = args[++i];
                else if (a == "--session" && i + 1 < args.Length) sessionPath = args[++i];
                else if (a == "--preview" && i + 1 < args.Length) previewDir = args[++i];
            }

            if (exitRunning) {
                SignalRunningInstance(SkinPluginContext.ExitEventName, LayeredSkinWindow.ExitMessageId);
                return 0;
            }

            if (!String.IsNullOrEmpty(previewDir)) {
                return RenderPreviewSheet(skinsDir, previewDir);
            }

            bool createdNew;
            Mutex mutex = new Mutex(true, @"Local\MyFinderSkinWidget_SingleInstance", out createdNew);
            Action releaseSingleInstance = delegate {
                var owned = Interlocked.Exchange(ref mutex, null);
                if (owned == null) return;
                if (createdNew) {
                    try { owned.ReleaseMutex(); } catch (ApplicationException) { /* not owned on caller thread */ }
                }
                try { owned.Dispose(); } catch (ObjectDisposedException) { /* already disposed */ }
            };
            try {
                if (!createdNew) {
                    if (!String.IsNullOrWhiteSpace(skinName) && SkinSecurity.IsSafeRelativeAssetPath(skinName)) {
                        string normalized = skinName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? skinName : skinName + ".json";
                        try {
                            var cur = PluginSettings.Load(PluginSettings.DefaultPath);
                            cur.SkinName = normalized;
                            PluginSettings.SaveAtomic(PluginSettings.DefaultPath, cur);
                        } catch (Exception ex) {
                            SkinPluginContext.LogPluginError("second_instance_save", ex);
                        }
                        SignalRunningInstance(SkinPluginContext.ReloadEventName, LayeredSkinWindow.ReloadMessageId);
                        return 0;
                    }
                    // Second launch rescues an existing click-through or off-screen instance!
                    SignalRunningInstance(SkinPluginContext.RescueEventName, LayeredSkinWindow.RescueMessageId);
                    return 0;
                }
                string userSkinsDir = customSkinsDirSpecified ? null : PluginSettings.DefaultUserSkinsDir;
                using (var ctx = new SkinPluginContext(skinsDir, userSkinsDir, PluginSettings.DefaultPath, sessionPath, skinName, resetOnStart, releaseSingleInstance)) {
                    Application.Run(ctx);
                }
            } finally {
                releaseSingleInstance();
            }
            return 0;
        }

        internal static int RenderPreviewSheet(string skinsDir, string outDir) {
            Directory.CreateDirectory(outDir);
            var sampleSnap = new ApiSnapshot {
                Schema = 1,
                AppVersion = "1.4.1-beta.8",
                DeviceCount = 4,
                Devices = new List<ApiDeviceSnapshot> {
                    new ApiDeviceSnapshot { Id = "m1", Name = "ATK A9 Air+", Kind = "mouse", Transport = "2.4 GHz", Capability = "battery", Percent = 94, Fresh = true, Online = true },
                    new ApiDeviceSnapshot { Id = "h1", Name = "ROG Delta II", Kind = "headset", Transport = "2.4 GHz", Capability = "battery", Percent = 58, Fresh = true, Charging = true, Online = true },
                    new ApiDeviceSnapshot { Id = "k1", Name = "VGN Neon75 Air", Kind = "keyboard", Transport = "2.4 GHz", Capability = "battery", Percent = 14, Fresh = true, Low = true, Online = true },
                    new ApiDeviceSnapshot { Id = "g1", Name = "Xbox Controller", Kind = "gamepad", Transport = "Bluetooth", Capability = "battery", Percent = 76, Fresh = true, Online = true }
                }
            };

            string[] preferredCards = {
                "bento-glass.json", "pro-telemetry-dock.json", "nothing-matrix.json",
                "analog-rack.json", "cyber-telemetry.json", "mond-minimal.json"
            };
            var cardSkins = new List<LoadedSkin>();
            for (int i = 0; i < preferredCards.Length; i++) {
                string fp = Path.Combine(skinsDir, preferredCards[i]);
                LoadedSkin sk;
                string err;
                if (File.Exists(fp) && SkinLoader.TryLoadFromFile(fp, out sk, out err)) cardSkins.Add(sk);
            }

            string[] files = Directory.Exists(skinsDir) ? Directory.GetFiles(skinsDir, "*.json", SearchOption.TopDirectoryOnly) : new string[0];
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            var loadedSkins = new List<LoadedSkin>();
            for (int i = 0; i < files.Length; i++) {
                string fn = Path.GetFileName(files[i]);
                if (String.Equals(fn, "skin.schema.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (Array.IndexOf(preferredCards, fn.ToLowerInvariant()) >= 0) continue;
                LoadedSkin sk;
                string err;
                if (SkinLoader.TryLoadFromFile(files[i], out sk, out err)) loadedSkins.Add(sk);
                else Console.Error.WriteLine("PREVIEW LOAD FAIL " + files[i] + ": " + err);
            }
            if (cardSkins.Count == 0 && loadedSkins.Count == 0) return 1;

            try {
                // 1. Render 2x3 high-DPI gallery of the 6 flagship desktop card skins over tailored wallpapers
                if (cardSkins.Count > 0) {
                    using (var gallery = new Bitmap(1620, 980, PixelFormat.Format32bppArgb))
                    using (var gg = Graphics.FromImage(gallery)) {
                        gg.Clear(Color.FromArgb(14, 18, 26));
                        gg.SmoothingMode = SmoothingMode.AntiAlias;
                        gg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                        int cellW = 516;
                        int cellH = 460;
                        using (var titleFont = new Font("Segoe UI", 16f, FontStyle.Bold, GraphicsUnit.Pixel))
                        using (var subFont = new Font("Segoe UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel))
                        for (int idx = 0; idx < cardSkins.Count && idx < 6; idx++) {
                            int col = idx % 3;
                            int row = idx / 3;
                            int x = 22 + col * (cellW + 14);
                            int y = 24 + row * (cellH + 16);
                            var cell = new Rectangle(x, y, cellW, cellH);
                            bool lightBackdrop = idx == 1;
                            if (idx == 0) {
                                using (var br = new LinearGradientBrush(cell, Color.FromArgb(24, 46, 82), Color.FromArgb(10, 15, 28), 135f)) gg.FillRectangle(br, cell);
                            } else if (idx == 1) {
                                using (var br = new LinearGradientBrush(cell, Color.FromArgb(220, 233, 246), Color.FromArgb(241, 245, 249), 135f)) gg.FillRectangle(br, cell);
                            } else if (idx == 2) {
                                using (var br = new LinearGradientBrush(cell, Color.FromArgb(22, 24, 30), Color.FromArgb(12, 14, 18), 135f)) gg.FillRectangle(br, cell);
                            } else if (idx == 3) {
                                using (var br = new LinearGradientBrush(cell, Color.FromArgb(58, 50, 42), Color.FromArgb(36, 31, 27), 135f)) gg.FillRectangle(br, cell);
                            } else if (idx == 4) {
                                using (var br = new LinearGradientBrush(cell, Color.FromArgb(18, 18, 42), Color.FromArgb(5, 24, 38), 135f)) gg.FillRectangle(br, cell);
                            } else {
                                using (var br = new LinearGradientBrush(cell, Color.FromArgb(36, 72, 114), Color.FromArgb(148, 108, 92), 145f)) gg.FillRectangle(br, cell);
                            }
                            var sk = cardSkins[idx];
                            Color txtCol = lightBackdrop ? Color.FromArgb(20, 28, 44) : Color.White;
                            Color subCol = lightBackdrop ? Color.FromArgb(71, 85, 105) : Color.FromArgb(186, 204, 224);
                            using (var tb = new SolidBrush(txtCol)) gg.DrawString((idx + 1) + ". " + sk.Document.Name + " (" + Path.GetFileName(sk.SourcePath) + ")", titleFont, tb, x + 16, y + 14);
                            using (var sb = new SolidBrush(subCol)) gg.DrawString(sk.Document.Tag ?? "", subFont, sb, x + 16, y + 36);

                            Size lsz = SkinRenderer.ComputeLogicalSize(sk.Document, sampleSnap, ApiConnectionState.Connected);
                            float scale = Math.Min(1.35f, Math.Min((cellW - 36f) / Math.Max(1f, lsz.Width), (cellH - 82f) / Math.Max(1f, lsz.Height)));
                            using (var bmp = DibLayeredSurface.RenderToBitmap(lsz, scale, delegate(Graphics sg, SizeF sz) {
                                SkinRenderer.Paint(sg, sz, sk, sampleSnap, ApiConnectionState.Connected, "", true, false, "", null, null, null, new PluginAppearance(!lightBackdrop, false));
                            })) {
                                int ox = x + (cellW - bmp.Width) / 2;
                                int oy = y + 60 + Math.Max(0, (cellH - 72 - bmp.Height) / 2);
                                gg.DrawImageUnscaled(bmp, ox, oy);
                            }
                        }
                        gallery.Save(Path.Combine(outDir, "phase2-v11-6cards-showcase.png"), ImageFormat.Png);
                    }
                }

                // 2. Keep classic compact multi-wallpaper showcase sheet as well
                var sheetSkins = loadedSkins.Count > 0 ? loadedSkins : cardSkins;
                using (var sheet = new Bitmap(1260, 740, PixelFormat.Format32bppArgb))
                using (var g = Graphics.FromImage(sheet)) {
                    g.Clear(Color.FromArgb(16, 20, 26));
                    int[] bandX = { 16, 428, 840 };
                    string[] bandNames = { "Light Daylight Wallpaper", "Dark Midnight Wallpaper", "Vivid Gradient Wallpaper" };
                    using (var hdrFont = new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var subFont = new Font("Segoe UI", 11f, FontStyle.Regular, GraphicsUnit.Pixel))
                    for (int col = 0; col < 3; col++) {
                        var rect = new Rectangle(bandX[col], 18, 400, 704);
                        if (col == 0) {
                            using (var br = new LinearGradientBrush(rect, Color.FromArgb(242, 247, 255), Color.FromArgb(212, 226, 246), 90f)) g.FillRectangle(br, rect);
                        } else if (col == 1) {
                            using (var br = new LinearGradientBrush(rect, Color.FromArgb(14, 18, 28), Color.FromArgb(28, 38, 56), 90f)) g.FillRectangle(br, rect);
                        } else {
                            using (var br = new LinearGradientBrush(rect, Color.FromArgb(46, 112, 220), Color.FromArgb(224, 88, 132), 45f)) g.FillRectangle(br, rect);
                        }
                        Color titleCol = col == 0 ? Color.FromArgb(24, 30, 42) : Color.White;
                        using (var tb = new SolidBrush(titleCol)) g.DrawString(bandNames[col], hdrFont, tb, rect.X + 12, rect.Y + 10);

                        int y = rect.Y + 40;
                        for (int s = 0; s < sheetSkins.Count && s < 4; s++) {
                            var sk = sheetSkins[s];
                            using (var lb = new SolidBrush(titleCol)) g.DrawString(sk.Document.Name + " (" + Path.GetFileName(sk.SourcePath) + ")", subFont, lb, rect.X + 12, y);
                            Size lsz = SkinRenderer.ComputeLogicalSize(sk.Document, sampleSnap, ApiConnectionState.Connected);
                            float scale = Math.Min(1.0f, (rect.Width - 24f) / Math.Max(1f, lsz.Width));
                            using (var bmp = DibLayeredSurface.RenderToBitmap(lsz, scale, delegate(Graphics sg, SizeF sz) {
                                SkinRenderer.Paint(sg, sz, sk, sampleSnap, ApiConnectionState.Connected, "", true, s == 0 && col == 2, "", null, null, null, new PluginAppearance(col != 0, false));
                            })) {
                                g.DrawImageUnscaled(bmp, rect.X + 12, y + 18);
                                y += bmp.Height + 34;
                            }
                        }
                    }
                    string outFile = Path.Combine(outDir, "phase2-skins-wallpapers-showcase.png");
                    sheet.Save(outFile, ImageFormat.Png);
                }
                return 0;
            } finally {
                for (int i = 0; i < cardSkins.Count; i++) cardSkins[i].Dispose();
                for (int i = 0; i < loadedSkins.Count; i++) loadedSkins[i].Dispose();
            }
        }
    }
}
