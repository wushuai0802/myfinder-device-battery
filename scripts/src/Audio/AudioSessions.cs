using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Text;

namespace AtkBattery {
    [DataContract]
    public sealed class AudioAppSession {
        [DataMember(Order = 0)] public string Key;
        [DataMember(Order = 1)] public string DisplayName;
        [DataMember(Order = 2)] public string ExecutablePath;
        [DataMember(Order = 3)] public int VolumePercent;
        [DataMember(Order = 4)] public bool Muted;
        [DataMember(Order = 5)] public bool Active;
        [DataMember(Order = 6)] public int SessionCount = 1;
        [DataMember(Order = 7)] public string EndpointId;
        [DataMember(Order = 8, EmitDefaultValue = false)] public string EndpointName;
        [DataMember(Order = 9, EmitDefaultValue = false)] public string RoutedEndpointId;
        [DataMember(Order = 10, EmitDefaultValue = false)] public uint[] ProcessIds;
    }

    internal sealed class RawAudioSession {
        internal string SessionIdentifier;
        internal Guid GroupingParam;
        internal uint ProcessId;
        internal string RawDisplayName;
        internal string ExecutablePath;
        internal string FileDescription;
        internal int VolumePercent;
        internal bool Muted;
        internal bool Active;
        internal bool IsSystemSounds;
    }

    // Small bounded in-memory LRU icon cache for UI-thread rendering of active app sessions.
    internal static class AppSessionIconCache {
        internal const int MaxEntries = 128;
        internal static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromSeconds(30);
        static readonly object Gate = new object();

        sealed class CacheEntry {
            internal Bitmap Icon;
            internal DateTime CheckedUtc;
            internal LinkedListNode<string> OrderNode;
        }

        static readonly Dictionary<string, CacheEntry> Cache = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        static readonly LinkedList<string> Order = new LinkedList<string>();

        internal static Func<DateTime> ClockOverride;
        internal static Func<string, Bitmap> ExtractOverride;
        internal static Func<string, DriveType?> DriveTypeOverride;

        static DateTime NowUtc() {
            var fn = ClockOverride;
            return fn != null ? fn() : DateTime.UtcNow;
        }

        static bool IsLocalDrivePath(string key) {
            if (String.IsNullOrWhiteSpace(key)) return false;
            if (key.StartsWith(@"\\", StringComparison.Ordinal) || key.StartsWith("//", StringComparison.Ordinal)) {
                return false;
            }
            try {
                string root = Path.GetPathRoot(key);
                if (String.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal) || root.StartsWith("//", StringComparison.Ordinal)) {
                    return false;
                }
                var dtOverride = DriveTypeOverride;
                DriveType dt;
                if (dtOverride != null) {
                    var mocked = dtOverride(root);
                    if (!mocked.HasValue) return false;
                    dt = mocked.Value;
                } else {
                    dt = new DriveInfo(root).DriveType;
                }
                return dt != DriveType.Network && dt != DriveType.Unknown && dt != DriveType.NoRootDirectory;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("audio_session_icon", "drive_check:" + ex.GetType().Name);
                return false;
            }
        }

        internal static int CachedCount {
            get { lock (Gate) { return Cache.Count; } }
        }

        internal static void ClearCache() {
            lock (Gate) {
                foreach (var entry in Cache.Values) {
                    if (entry != null && entry.Icon != null) {
                        entry.Icon.Dispose();
                        entry.Icon = null;
                    }
                }
                Cache.Clear();
                Order.Clear();
            }
        }

        static Bitmap Get16Locked(string key, DateTime now) {
            CacheEntry existing;
            if (Cache.TryGetValue(key, out existing) && existing != null) {
                if (existing.Icon != null) {
                    if (existing.OrderNode != null) {
                        Order.Remove(existing.OrderNode);
                        Order.AddLast(existing.OrderNode);
                    }
                    return existing.Icon;
                }
                if ((now - existing.CheckedUtc) < NegativeCacheTtl && now >= existing.CheckedUtc) {
                    return null;
                }
                if (existing.OrderNode != null) Order.Remove(existing.OrderNode);
                Cache.Remove(key);
            }
            while (Cache.Count >= MaxEntries && Order.First != null) {
                string oldest = Order.First.Value;
                Order.RemoveFirst();
                CacheEntry evicted;
                if (Cache.TryGetValue(oldest, out evicted)) {
                    Cache.Remove(oldest);
                    if (evicted != null && evicted.Icon != null) {
                        evicted.Icon.Dispose();
                        evicted.Icon = null;
                    }
                }
            }
            var extractor = ExtractOverride;
            Bitmap loaded = extractor != null ? extractor(key) : ExtractSafe16(key);
            var node = Order.AddLast(key);
            Cache[key] = new CacheEntry { Icon = loaded, CheckedUtc = now, OrderNode = node };
            return loaded;
        }

        internal static Bitmap Get16(string executablePath) {
            if (String.IsNullOrWhiteSpace(executablePath)) return null;
            string key = executablePath.Trim();
            // Never probe UNC, relative, or mapped network-drive paths on the UI paint thread (SMB timeouts can stall rendering).
            if (!IsLocalDrivePath(key)) {
                return null;
            }
            DateTime now = NowUtc();
            lock (Gate) {
                return Get16Locked(key, now);
            }
        }

        internal static bool TryDraw16(Graphics g, string executablePath, RectangleF dest) {
            if (g == null || dest.Width <= 0f || dest.Height <= 0f || String.IsNullOrWhiteSpace(executablePath)) return false;
            string key = executablePath.Trim();
            if (!IsLocalDrivePath(key)) return false;
            DateTime now = NowUtc();
            lock (Gate) {
                Bitmap icon = Get16Locked(key, now);
                if (icon == null) return false;
                try {
                    g.DrawImage(icon, dest);
                    return true;
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("audio_session_icon", "draw_error:" + ex.GetType().Name);
                    return false;
                }
            }
        }

        static Bitmap ExtractSafe16(string executablePath) {
            try {
                if (!File.Exists(executablePath)) return null;
                using (var icon = Icon.ExtractAssociatedIcon(executablePath)) {
                    if (icon == null) return null;
                    Bitmap bmp = null;
                    try {
                        bmp = new Bitmap(16, 16, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                        using (var g = Graphics.FromImage(bmp)) {
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                            g.Clear(Color.Transparent);
                            g.DrawIcon(icon, new Rectangle(0, 0, 16, 16));
                        }
                        return bmp;
                    } catch {
                        if (bmp != null) bmp.Dispose();
                        throw;
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("audio_session_icon", "extract_error:" + ex.GetType().Name);
                return null;
            }
        }
    }

    // What really happened to every session of one app. A session that ended on its own is not a failure;
    // one that is still there and refused the change always is, even if its siblings accepted it.
    internal sealed class SessionMutationTally {
        internal int Found, Succeeded, Failed, Vanished;
        internal string Error;             // the list itself could not be read, so nothing can be concluded
        internal string LastFailure;
        internal bool Ok { get { return Error == null && Failed == 0; } }
        internal void Record(int hr, bool stillThere) {
            Found++;
            if (hr >= 0) Succeeded++;
            else if (!stillThere || IsVanished(hr)) Vanished++;
            else {
                Failed++;
                LastFailure = "Windows 拒绝修改应用音量 (0x" + hr.ToString("X8") + ")。";
            }
        }
        internal static bool IsVanished(int hr) {
            // AUDCLNT_E_DEVICE_INVALIDATED, AUDCLNT_E_SERVICE_NOT_RUNNING, RPC_E_DISCONNECTED
            return hr == unchecked((int)0x88890004) || hr == unchecked((int)0x88890010) || hr == unchecked((int)0x80010108);
        }
        internal string Describe() {
            if (Error != null) return Error;
            if (Failed == 0) return null;
            return Succeeded == 0 ? LastFailure : PartialText(Succeeded, Failed);
        }
        internal static string PartialText(int succeeded, int failed) {
            return AtkBatteryTray.Localization.Format("audio.session.partial", "该应用有 {0} 个音频会话已更改，另有 {1} 个未能更改。", succeeded, failed);
        }
    }

    public static partial class AudioControl {
        static readonly Guid SessionManager2InterfaceId = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        const uint ProcessQueryLimitedInformation = 0x1000;
        const int AudioSessionStateActive = 1;
        const int AudioSessionStateExpired = 2;

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("shlwapi.dll", BestFitMapping = false, CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = false, ThrowOnUnmappableChar = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, uint cchOutBuf, IntPtr ppvReserved);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint QueryDosDevice(string lpDeviceName, StringBuilder lpTargetPath, int ucchMax);

        static readonly object VolumeMapGate = new object();
        static Dictionary<string, string> CachedVolumeDeviceMap;
        static DateTime CachedVolumeDeviceMapUtc = DateTime.MinValue;

        [ComImport, Guid("BFA971F1-4D5E-40BB-935E-967039BFBEE4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionManager {
            [PreserveSig] int GetAudioSessionControl(ref Guid audioSessionGuid, uint streamFlags, [MarshalAs(UnmanagedType.IUnknown)] out object sessionControl);
            [PreserveSig] int GetSimpleAudioVolume(ref Guid audioSessionGuid, uint streamFlags, [MarshalAs(UnmanagedType.IUnknown)] out object audioVolume);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionManager2 {
            // Inherited IAudioSessionManager slots (exact vtable order)
            [PreserveSig] int GetAudioSessionControl(ref Guid audioSessionGuid, uint streamFlags, [MarshalAs(UnmanagedType.IUnknown)] out object sessionControl);
            [PreserveSig] int GetSimpleAudioVolume(ref Guid audioSessionGuid, uint streamFlags, [MarshalAs(UnmanagedType.IUnknown)] out object audioVolume);
            // IAudioSessionManager2 slots
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
            [PreserveSig] int RegisterSessionNotification(IntPtr sessionNotification);
            [PreserveSig] int UnregisterSessionNotification(IntPtr sessionNotification);
            [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr duckNotification);
            [PreserveSig] int UnregisterDuckNotification(IntPtr duckNotification);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionEnumerator {
            [PreserveSig] int GetCount(out int sessionCount);
            [PreserveSig] int GetSession(int sessionIndex, [MarshalAs(UnmanagedType.IUnknown)] out object sessionControl);
        }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionControl2 {
            // Inherited IAudioSessionControl slots (exact vtable order)
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
            [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
            [PreserveSig] int GetGroupingParam(out Guid groupingParam);
            [PreserveSig] int SetGroupingParam(ref Guid overrideValue, ref Guid eventContext);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
            // IAudioSessionControl2 slots
            [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);
            [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);
            [PreserveSig] int GetProcessId(out uint retVal);
            [PreserveSig] int IsSystemSoundsSession();
            [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ISimpleAudioVolume {
            [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
            [PreserveSig] int GetMasterVolume(out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        public static AudioReading ReadWithSessions() {
            return OnAudioThread(delegate {
                using (var session = new AudioSession()) {
                    var result = ReadCore(session);
                    PopulateActiveSessions(session, result);
                    result.OperationSucceeded = !result.HasOperationalError;
                    return result;
                }
            });
        }

        static bool IsActiveRenderEndpoint(AudioReading reading, string endpointId) {
            if (reading == null || String.IsNullOrWhiteSpace(endpointId)) return false;
            if (!String.IsNullOrEmpty(reading.VolumeEndpointId) && SameId(reading.VolumeEndpointId, endpointId)) return true;
            if (reading.Devices != null) {
                for (int i = 0; i < reading.Devices.Length; i++) {
                    var d = reading.Devices[i];
                    if (d != null && d.Flow == 0 && SameId(d.Id, endpointId)) return true;
                }
            }
            return false;
        }

        static string FindRenderEndpointName(AudioReading reading, string endpointId) {
            if (reading == null || String.IsNullOrWhiteSpace(endpointId)) return "";
            if (reading.Devices != null) {
                for (int i = 0; i < reading.Devices.Length; i++) {
                    var d = reading.Devices[i];
                    if (d != null && d.Flow == 0 && SameId(d.Id, endpointId)) return d.Name ?? "";
                }
            }
            return "";
        }

        public static AudioReading SetAppSessionVolume(string expectedEndpointId, string sessionKey, int percent) {
            if (String.IsNullOrWhiteSpace(expectedEndpointId) || String.IsNullOrWhiteSpace(sessionKey) || percent < 0 || percent > 100) {
                return FailedReading("无效的应用音量参数。");
            }
            return OnAudioThread(delegate {
                using (var session = new AudioSession()) {
                    AudioReading before = ReadCore(session);
                    if (!IsActiveRenderEndpoint(before, expectedEndpointId)) {
                        PopulateActiveSessions(session, before);
                        before.Error = AddError(before.Error, "默认输出设备已改变，未调整应用音量。");
                        before.OperationSucceeded = false;
                        return before;
                    }
                    var tally = ApplySessionMutation(session, expectedEndpointId, sessionKey, percent, null);
                    AudioReading after = ReadCore(session);
                    PopulateActiveSessions(session, after);
                    if (!tally.Ok) {
                        after.Error = AddError(after.Error, tally.Describe() ?? "调整应用音量失败。");
                        after.OperationSucceeded = false;
                    } else if (tally.Succeeded == 0) {
                        after.SessionNotice = "该应用刚停止发声，列表已刷新。";
                        after.OperationSucceeded = !after.HasOperationalError;
                    } else {
                        after.OperationSucceeded = !after.HasOperationalError;
                    }
                    return after;
                }
            });
        }

        public static AudioReading SetAppSessionMute(string expectedEndpointId, string sessionKey, bool mute) {
            if (String.IsNullOrWhiteSpace(expectedEndpointId) || String.IsNullOrWhiteSpace(sessionKey)) {
                return FailedReading("无效的应用静音参数。");
            }
            return OnAudioThread(delegate {
                using (var session = new AudioSession()) {
                    AudioReading before = ReadCore(session);
                    if (!IsActiveRenderEndpoint(before, expectedEndpointId)) {
                        PopulateActiveSessions(session, before);
                        before.Error = AddError(before.Error, "默认输出设备已改变，未更改应用静音状态。");
                        before.OperationSucceeded = false;
                        return before;
                    }
                    var tally = ApplySessionMutation(session, expectedEndpointId, sessionKey, null, mute);
                    AudioReading after = ReadCore(session);
                    PopulateActiveSessions(session, after);
                    if (!tally.Ok) {
                        after.Error = AddError(after.Error, tally.Describe() ?? "更改应用静音失败。");
                        after.OperationSucceeded = false;
                    } else if (tally.Succeeded == 0) {
                        after.SessionNotice = "该应用刚停止发声，列表已刷新。";
                        after.OperationSucceeded = !after.HasOperationalError;
                    } else {
                        after.OperationSucceeded = !after.HasOperationalError;
                    }
                    return after;
                }
            });
        }

        public static AudioReading SetAppSessionOutput(string sourceEndpointId, string sessionKey, string targetEndpointId) {
            if (String.IsNullOrWhiteSpace(sessionKey)) {
                return FailedReading("无效的应用输出路由参数。");
            }
            string normalizedTarget = String.IsNullOrWhiteSpace(targetEndpointId) ? null : targetEndpointId.Trim();
            return OnAudioThread(delegate {
                using (var session = new AudioSession()) {
                    AudioReading before = ReadCore(session);
                    if (normalizedTarget != null && !IsActiveRenderEndpoint(before, normalizedTarget)) {
                        PopulateActiveSessions(session, before);
                        before.Error = AddError(before.Error, "所选音频输出设备已断开或不可用。");
                        before.OperationSucceeded = false;
                        return before;
                    }

                    bool enumerated;
                    var targetPids = CollectMatchingSessionPids(session, before, sourceEndpointId, sessionKey, out enumerated);
                    if (targetPids.Count == 0) {
                        PopulateActiveSessions(session, before);
                        if (!enumerated) {
                            before.Error = AddError(before.Error, "无法枚举音频会话。");
                            before.OperationSucceeded = false;
                            return before;
                        }
                        before.SessionNotice = "该应用当前未发声，无法立即切换输出。";
                        before.OperationSucceeded = !before.HasOperationalError;
                        return before;
                    }

                    int appliedCount = 0;
                    int failedCount = 0;
                    int lastHr = 0;
                    using (var policy = AppAudioPolicy.TryCreate()) {
                        if (policy == null || !policy.Available) {
                            PopulateActiveSessions(session, before);
                            before.Error = AddError(before.Error, "当前 Windows 版本不支持按应用独立路由音频。");
                            before.OperationSucceeded = false;
                            return before;
                        }
                        for (int i = 0; i < targetPids.Count; i++) {
                            int hr;
                            bool ok = normalizedTarget == null
                                ? policy.TryClearPersistedRenderEndpoint(targetPids[i], out hr)
                                : policy.TrySetPersistedRenderEndpoint(targetPids[i], normalizedTarget, out hr);
                            if (ok) {
                                appliedCount++;
                            } else {
                                // A process without audio left on its own; anything else is a real refusal.
                                if (hr != AppAudioPolicy.HrProcessNoAudio) failedCount++;
                                if (hr != 0) lastHr = hr;
                            }
                        }
                    }

                    AudioReading after = ReadCore(session);
                    PopulateActiveSessions(session, after);
                    if (appliedCount == 0) {
                        string reason = lastHr == AppAudioPolicy.HrAccessDenied
                            ? "该应用以管理员权限运行，Windows 拒绝修改其音频输出。"
                            : (lastHr == AppAudioPolicy.HrProcessNoAudio
                                ? "该应用音频会话已结束，未能切换输出。"
                                : ("Windows 拒绝更改应用输出设备 (0x" + lastHr.ToString("X8") + ")。"));
                        after.Error = AddError(after.Error, reason);
                        after.OperationSucceeded = false;
                        return after;
                    }
                    if (failedCount > 0) {
                        after.Error = AddError(after.Error, SessionMutationTally.PartialText(appliedCount, failedCount));
                        after.OperationSucceeded = false;
                        return after;
                    }
                    string targetName = normalizedTarget == null
                        ? "系统默认输出"
                        : FindRenderEndpointName(after, normalizedTarget);
                    if (String.IsNullOrWhiteSpace(targetName)) targetName = "指定输出设备";
                    after.SessionNotice = normalizedTarget == null
                        ? "已恢复该应用跟随系统默认输出。"
                        : ("已将该应用输出切换至 " + targetName + "。");
                    after.OperationSucceeded = !after.HasOperationalError;
                    return after;
                }
            });
        }

        static List<uint> CollectMatchingSessionPids(AudioSession audioSession, AudioReading reading, string preferredEndpointId, string targetKey, out bool enumerated) {
            enumerated = true;
            var pids = new List<uint>();
            var seenPids = new HashSet<uint>();
            var endpointsToScan = new List<string>();
            if (!String.IsNullOrWhiteSpace(preferredEndpointId)) endpointsToScan.Add(preferredEndpointId.Trim());
            if (reading != null && !String.IsNullOrWhiteSpace(reading.VolumeEndpointId) && !endpointsToScan.Exists(delegate(string s) { return SameId(s, reading.VolumeEndpointId); })) {
                endpointsToScan.Add(reading.VolumeEndpointId);
            }
            if (reading != null && reading.Devices != null) {
                for (int i = 0; i < reading.Devices.Length; i++) {
                    var d = reading.Devices[i];
                    if (d != null && d.Flow == 0 && !String.IsNullOrWhiteSpace(d.Id) && !endpointsToScan.Exists(delegate(string s) { return SameId(s, d.Id); })) {
                        endpointsToScan.Add(d.Id);
                    }
                }
            }
            for (int e = 0; e < endpointsToScan.Count; e++) {
                bool listed;
                var raw = EnumerateActiveRawSessions(audioSession, endpointsToScan[e], out listed);
                if (!listed) enumerated = false;
                for (int i = 0; i < raw.Count; i++) {
                    var item = raw[i];
                    if (item == null || item.ProcessId == 0 || !item.Active || item.IsSystemSounds) continue;
                    string key = BuildSessionGroupKey(item.ExecutablePath, item.GroupingParam, item.ProcessId, item.SessionIdentifier);
                    if (String.Equals(key, targetKey, StringComparison.OrdinalIgnoreCase) && seenPids.Add(item.ProcessId)) {
                        pids.Add(item.ProcessId);
                        if (pids.Count >= 32) return pids;
                    }
                }
                if (pids.Count > 0 && e == 0 && !String.IsNullOrWhiteSpace(preferredEndpointId)) {
                    // Found active sessions on the preferred endpoint; still check others only if none found or continue?
                    // Continue scanning all active endpoints so multi-process apps with audio split across devices move cleanly.
                }
            }
            return pids;
        }

        static void PopulateActiveSessions(AudioSession session, AudioReading reading) {
            if (reading == null) return;
            reading.AppSessions = new AudioAppSession[0];
            reading.AppSessionsLoaded = true;
            var endpointOrder = new List<string>();
            if (!String.IsNullOrEmpty(reading.VolumeEndpointId)) endpointOrder.Add(reading.VolumeEndpointId);
            if (reading.Devices != null) {
                for (int i = 0; i < reading.Devices.Length; i++) {
                    var d = reading.Devices[i];
                    if (d != null && d.Flow == 0 && !String.IsNullOrWhiteSpace(d.Id) && !endpointOrder.Exists(delegate(string s) { return SameId(s, d.Id); })) {
                        endpointOrder.Add(d.Id);
                    }
                }
            }
            if (endpointOrder.Count == 0) return;

            var merged = new List<AudioAppSession>();
            var seenKeys = new Dictionary<string, AudioAppSession>(StringComparer.OrdinalIgnoreCase);
            using (var policy = AppAudioPolicy.TryCreate()) {
                for (int e = 0; e < endpointOrder.Count && e < 16; e++) {
                    string epId = endpointOrder[e];
                    string epName = FindRenderEndpointName(reading, epId);
                    bool listed;
                    var raw = EnumerateActiveRawSessions(session, epId, out listed);
                    // An unreadable list must not look like "no app is playing".
                    if (!listed && e == 0 && String.IsNullOrEmpty(reading.SessionNotice))
                        reading.SessionNotice = AtkBatteryTray.Localization.T("audio.session.list_unavailable", "暂时读不到应用音量列表，请稍后刷新。");
                    if (raw.Count == 0) continue;
                    var grouped = AggregateActiveSessions(raw, epId);
                    for (int i = 0; i < grouped.Length; i++) {
                        var g = grouped[i];
                        if (g == null || String.IsNullOrEmpty(g.Key)) continue;
                        g.EndpointName = epName;
                        if (policy != null && policy.Available && g.ProcessIds != null && g.ProcessIds.Length > 0) {
                            string routed;
                            if (policy.TryGetPersistedRenderEndpoint(g.ProcessIds[0], out routed)) {
                                g.RoutedEndpointId = routed;
                            }
                        }
                        AudioAppSession existing;
                        if (!seenKeys.TryGetValue(g.Key, out existing)) {
                            seenKeys[g.Key] = g;
                            merged.Add(g);
                        } else {
                            // Prefer the session currently playing on its explicitly routed endpoint.
                            bool gMatchesRoute = !String.IsNullOrEmpty(g.RoutedEndpointId) && SameId(g.RoutedEndpointId, g.EndpointId);
                            bool existingMatchesRoute = !String.IsNullOrEmpty(existing.RoutedEndpointId) && SameId(existing.RoutedEndpointId, existing.EndpointId);
                            if (gMatchesRoute && !existingMatchesRoute) {
                                int idx = merged.IndexOf(existing);
                                if (idx >= 0) merged[idx] = g;
                                seenKeys[g.Key] = g;
                            }
                        }
                    }
                }
            }
            merged.Sort(delegate(AudioAppSession a, AudioAppSession b) {
                int cmp = StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName ?? "", b.DisplayName ?? "");
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Key ?? "", b.Key ?? "");
            });
            reading.AppSessions = merged.ToArray();
        }

        static List<RawAudioSession> EnumerateActiveRawSessions(AudioSession audioSession, string endpointId, out bool listed) {
            listed = false;
            var list = new List<RawAudioSession>();
            IMMDevice device = null;
            object mgrObj = null;
            IAudioSessionEnumerator enumerator = null;
            try {
                if (audioSession.Enumerator.GetDevice(endpointId, out device) < 0 || device == null) return list;
                Guid iid = SessionManager2InterfaceId;
                if (device.Activate(ref iid, 23, IntPtr.Zero, out mgrObj) < 0 || mgrObj == null) return list;
                var manager = (IAudioSessionManager2)mgrObj;
                if (manager.GetSessionEnumerator(out enumerator) < 0 || enumerator == null) return list;
                int count;
                if (enumerator.GetCount(out count) < 0) return list;
                listed = true;
                if (count <= 0) return list;
                int limit = Math.Min(count, 128);
                for (int i = 0; i < limit; i++) {
                    object ctrlObj = null;
                    try {
                        if (enumerator.GetSession(i, out ctrlObj) < 0 || ctrlObj == null) continue;
                        var ctrl2 = ctrlObj as IAudioSessionControl2;
                        var simpleVol = ctrlObj as ISimpleAudioVolume;
                        if (ctrl2 == null || simpleVol == null) continue;

                        int state;
                        if (ctrl2.GetState(out state) < 0 || state != AudioSessionStateActive) continue;
                        // S_OK (0) means this is the Windows System Sounds session -> skip for clean app-only active list
                        if (ctrl2.IsSystemSoundsSession() == 0) continue;

                        uint pid;
                        if (ctrl2.GetProcessId(out pid) < 0) pid = 0;
                        string rawName;
                        if (ctrl2.GetDisplayName(out rawName) < 0) rawName = null;
                        string rawIconPath;
                        if (ctrl2.GetIconPath(out rawIconPath) < 0) rawIconPath = null;
                        string sessionId;
                        if (ctrl2.GetSessionIdentifier(out sessionId) < 0) sessionId = null;
                        Guid grouping;
                        if (ctrl2.GetGroupingParam(out grouping) < 0) grouping = Guid.Empty;
                        float scalar;
                        if (simpleVol.GetMasterVolume(out scalar) < 0) scalar = 1f;
                        bool muted;
                        if (simpleVol.GetMute(out muted) < 0) muted = false;

                        string exePath = ResolveRuntimeExecutablePath(pid, rawIconPath, sessionId);
                        string fileDesc = ReadFileDescriptionSafe(exePath);

                        list.Add(new RawAudioSession {
                            SessionIdentifier = sessionId,
                            GroupingParam = grouping,
                            ProcessId = pid,
                            RawDisplayName = ResolveIndirectStringSafe(rawName),
                            ExecutablePath = exePath,
                            FileDescription = fileDesc,
                            VolumePercent = ScalarToVolumePercent(scalar),
                            Muted = muted,
                            Active = true,
                            IsSystemSounds = false
                        });
                    } catch (Exception ex) {
                        SafeDiagnostic.Transition("audio_sessions", "enum_item_error:" + ex.GetType().Name);
                    } finally {
                        ReleaseCom(ctrlObj);
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("audio_sessions", "enum_error:" + ex.GetType().Name);
            } finally {
                ReleaseCom(enumerator);
                ReleaseCom(mgrObj);
                ReleaseCom(device);
            }
            return list;
        }

        static SessionMutationTally ApplySessionMutation(AudioSession audioSession, string endpointId, string targetKey, int? percent, bool? mute) {
            var tally = new SessionMutationTally();
            int unreadable = 0;
            IMMDevice device = null;
            object mgrObj = null;
            IAudioSessionEnumerator enumerator = null;
            try {
                if (audioSession.Enumerator.GetDevice(endpointId, out device) < 0 || device == null) {
                    tally.Error = "无法打开当前音频输出设备。";
                    return tally;
                }
                Guid iid = SessionManager2InterfaceId;
                if (device.Activate(ref iid, 23, IntPtr.Zero, out mgrObj) < 0 || mgrObj == null) {
                    tally.Error = "无法访问音频会话管理器。";
                    return tally;
                }
                var manager = (IAudioSessionManager2)mgrObj;
                if (manager.GetSessionEnumerator(out enumerator) < 0 || enumerator == null) {
                    tally.Error = "无法枚举音频会话。";
                    return tally;
                }
                int count;
                if (enumerator.GetCount(out count) < 0) {
                    tally.Error = "无法枚举音频会话。";
                    return tally;
                }
                int limit = Math.Min(count, 128);
                Guid context = ChangeContext;
                for (int i = 0; i < limit; i++) {
                    object ctrlObj = null;
                    bool matched = false;
                    try {
                        int openHr = enumerator.GetSession(i, out ctrlObj);
                        if (openHr < 0 || ctrlObj == null) {
                            if (!SessionMutationTally.IsVanished(openHr)) unreadable++;
                            continue;
                        }
                        var ctrl2 = ctrlObj as IAudioSessionControl2;
                        var simpleVol = ctrlObj as ISimpleAudioVolume;
                        if (ctrl2 == null || simpleVol == null) continue;

                        int state;
                        int stateHr = ctrl2.GetState(out state);
                        if (stateHr < 0 && !SessionMutationTally.IsVanished(stateHr)) unreadable++;
                        if (stateHr < 0 || state != AudioSessionStateActive) continue;
                        if (ctrl2.IsSystemSoundsSession() == 0) continue;

                        uint pid;
                        if (ctrl2.GetProcessId(out pid) < 0) pid = 0;
                        string rawIconPath;
                        if (ctrl2.GetIconPath(out rawIconPath) < 0) rawIconPath = null;
                        string sessionId;
                        if (ctrl2.GetSessionIdentifier(out sessionId) < 0) sessionId = null;
                        Guid grouping;
                        if (ctrl2.GetGroupingParam(out grouping) < 0) grouping = Guid.Empty;
                        string exePath = ResolveRuntimeExecutablePath(pid, rawIconPath, sessionId);

                        string key = BuildSessionGroupKey(exePath, grouping, pid, sessionId);
                        if (!String.Equals(key, targetKey, StringComparison.OrdinalIgnoreCase)) continue;

                        matched = true;
                        int hr = 0;
                        if (percent.HasValue) {
                            float scalar = Math.Max(0f, Math.Min(1f, percent.Value / 100f));
                            hr = simpleVol.SetMasterVolume(scalar, ref context);
                            if (hr >= 0 && percent.Value > 0 && !mute.HasValue) {
                                bool currentlyMuted;
                                if (simpleVol.GetMute(out currentlyMuted) >= 0 && currentlyMuted) {
                                    hr = simpleVol.SetMute(false, ref context);
                                }
                            }
                        }
                        if (hr >= 0 && mute.HasValue) {
                            hr = simpleVol.SetMute(mute.Value, ref context);
                        }
                        tally.Record(hr, hr >= 0 || ctrl2.GetState(out state) >= 0 && state != AudioSessionStateExpired);
                    } catch (Exception ex) {
                        if (matched) tally.Record(System.Runtime.InteropServices.Marshal.GetHRForException(ex), true);
                        else unreadable++;
                        SafeDiagnostic.Transition("audio_sessions", "mutate_item_error:" + ex.GetType().Name);
                    } finally {
                        ReleaseCom(ctrlObj);
                    }
                }
                // The app was not found, but part of the list could not be read: that is not "it stopped playing".
                if (tally.Found == 0 && unreadable > 0) tally.Error = "无法枚举音频会话。";
                return tally;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("audio_sessions", "mutate_error:" + ex.GetType().Name);
                tally.Error = "修改应用音量失败：" + ex.Message;
                return tally;
            } finally {
                ReleaseCom(enumerator);
                ReleaseCom(mgrObj);
                ReleaseCom(device);
            }
        }

        // Pure testable helpers
        internal static int ScalarToVolumePercent(float scalar) {
            if (Single.IsNaN(scalar) || Single.IsNegativeInfinity(scalar) || scalar <= 0f) return 0;
            if (Single.IsPositiveInfinity(scalar) || scalar >= 1f) return 100;
            return Math.Max(0, Math.Min(100, (int)Math.Round(scalar * 100f)));
        }

        internal static bool ShouldRefreshVolumeMap(DateTime nowUtc, DateTime cachedUtc) {
            return nowUtc < cachedUtc || (nowUtc - cachedUtc).TotalSeconds >= 15;
        }

        internal static string BuildSessionGroupKey(string exePath, Guid groupingParam, uint pid, string sessionId) {
            if (!String.IsNullOrWhiteSpace(exePath)) {
                return "exe:" + exePath.Trim().ToLowerInvariant();
            }
            if (groupingParam != Guid.Empty) {
                return "grp:" + groupingParam.ToString("N");
            }
            if (pid > 0) {
                return "pid:" + pid;
            }
            return "sid:" + (sessionId ?? "unknown").Trim().ToLowerInvariant();
        }

        internal static string SanitizeSessionName(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return "";
            var sb = new StringBuilder(Math.Min(raw.Length, 48));
            for (int i = 0; i < raw.Length && sb.Length < 48; i++) {
                char c = raw[i];
                if (Char.IsControl(c)) continue;
                if ((c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069') || c == '\u200E' || c == '\u200F' || c == '\u061C') continue;
                if (Char.IsHighSurrogate(c)) {
                    if (i + 1 < raw.Length && Char.IsLowSurrogate(raw[i + 1])) {
                        if (sb.Length + 2 > 48) break;
                        sb.Append(c);
                        sb.Append(raw[++i]);
                    }
                    continue;
                }
                if (Char.IsLowSurrogate(c)) continue;
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        internal static string ResolveFriendlySessionName(string rawDisplayName, string fileDescription, string executablePath, uint pid) {
            string cleanDisplay = SanitizeSessionName(rawDisplayName);
            if (cleanDisplay.Length > 0 && !cleanDisplay.StartsWith("@", StringComparison.Ordinal)) {
                return cleanDisplay;
            }
            string cleanDesc = SanitizeSessionName(fileDescription);
            if (cleanDesc.Length > 0) {
                return cleanDesc;
            }
            if (!String.IsNullOrWhiteSpace(executablePath)) {
                try {
                    string stem = SanitizeSessionName(Path.GetFileNameWithoutExtension(executablePath));
                    if (stem.Length > 0) return stem;
                } catch (ArgumentException ex) {
                    SafeDiagnostic.Transition("audio_sessions", "exe_stem_error:" + ex.GetType().Name);
                }
            }
            return pid > 0 ? ("应用 #" + pid) : "未知应用";
        }

        internal static string ExtractExePathFromIconPath(string rawIconPath) {
            if (String.IsNullOrWhiteSpace(rawIconPath)) return "";
            string s = rawIconPath.Trim();
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"') {
                s = s.Substring(1, s.Length - 2).Trim();
            }
            if (s.StartsWith("@", StringComparison.Ordinal)) return "";
            int comma = s.LastIndexOf(',');
            if (comma > 0) {
                string suffix = s.Substring(comma + 1).Trim();
                bool numericIndex = suffix.Length > 0;
                for (int i = 0; i < suffix.Length; i++) {
                    char c = suffix[i];
                    if (i == 0 && (c == '-' || c == '+') && suffix.Length > 1) continue;
                    if (!Char.IsDigit(c)) { numericIndex = false; break; }
                }
                if (numericIndex) s = s.Substring(0, comma).Trim();
            }
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"') {
                s = s.Substring(1, s.Length - 2).Trim();
            }
            if (s.IndexOf('%') >= 0) {
                try { s = Environment.ExpandEnvironmentVariables(s).Trim(); }
                catch (ArgumentException ex) { SafeDiagnostic.Transition("audio_sessions", "icon_env_error:" + ex.GetType().Name); }
            }
            if (s.StartsWith(@"\\", StringComparison.Ordinal) || s.StartsWith("//", StringComparison.Ordinal)) return "";
            if (s.Length < 7 || !Char.IsLetter(s[0]) || s[1] != ':' || (s[2] != '\\' && s[2] != '/')) return "";
            if (!s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "";
            return s.Replace('/', '\\');
        }

        internal static string ExtractExePathFromSessionIdentifier(string sessionId, IDictionary<string, string> volumeMap) {
            if (String.IsNullOrWhiteSpace(sessionId)) return "";
            int pipe = sessionId.IndexOf('|');
            string body = pipe >= 0 ? sessionId.Substring(pipe + 1) : sessionId;
            int marker = body.LastIndexOf("%b", StringComparison.OrdinalIgnoreCase);
            if (marker >= 0) body = body.Substring(0, marker);
            body = body.Trim().Trim('"');
            if (body.Length == 0 || body == "#") return "";
            if (body.Length >= 7 && Char.IsLetter(body[0]) && body[1] == ':' && (body[2] == '\\' || body[2] == '/') && body.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) {
                return body.Replace('/', '\\');
            }
            if (body.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) && body.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) {
                int secondSlash = body.IndexOf('\\', 1);
                int thirdSlash = secondSlash > 0 ? body.IndexOf('\\', secondSlash + 1) : -1;
                if (thirdSlash > 0 && volumeMap != null) {
                    string devicePrefix = body.Substring(0, thirdSlash);
                    string drive;
                    if (volumeMap.TryGetValue(devicePrefix, out drive) && !String.IsNullOrEmpty(drive)) {
                        return drive + body.Substring(thirdSlash);
                    }
                }
            }
            return "";
        }

        internal static string ResolveSessionExecutablePath(string queriedPath, string rawIconPath, string sessionId, IDictionary<string, string> volumeMap) {
            if (!String.IsNullOrWhiteSpace(queriedPath)) return queriedPath.Trim();
            string fromIcon = ExtractExePathFromIconPath(rawIconPath);
            if (fromIcon.Length > 0) return fromIcon;
            return ExtractExePathFromSessionIdentifier(sessionId, volumeMap);
        }

        static Dictionary<string, string> BuildVolumeDeviceMap() {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var sb = new StringBuilder(520);
            for (char drive = 'A'; drive <= 'Z'; drive++) {
                string colon = drive + ":";
                sb.Length = 0;
                try {
                    uint chars = QueryDosDevice(colon, sb, sb.Capacity);
                    if (chars > 0) {
                        string target = sb.ToString();
                        int nul = target.IndexOf('\0');
                        if (nul >= 0) target = target.Substring(0, nul);
                        target = target.Trim();
                        if (target.Length > 0) map[target] = colon;
                    }
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("audio_sessions", "dos_device_error:" + ex.GetType().Name);
                }
            }
            return map;
        }

        static string ResolveRuntimeExecutablePath(uint pid, string rawIconPath, string sessionId) {
            string queried = QueryProcessPathSafe(pid);
            if (!String.IsNullOrWhiteSpace(queried)) return queried;
            string fromIcon = ExtractExePathFromIconPath(rawIconPath);
            if (fromIcon.Length > 0) return fromIcon;
            if (String.IsNullOrWhiteSpace(sessionId)) return "";
            if (sessionId.IndexOf(@"\Device\", StringComparison.OrdinalIgnoreCase) < 0) {
                return ExtractExePathFromSessionIdentifier(sessionId, null);
            }
            Dictionary<string, string> map;
            bool builtNow = false;
            lock (VolumeMapGate) {
                if (CachedVolumeDeviceMap == null) {
                    CachedVolumeDeviceMap = BuildVolumeDeviceMap();
                    CachedVolumeDeviceMapUtc = DateTime.UtcNow;
                    builtNow = true;
                }
                map = CachedVolumeDeviceMap;
            }
            string resolved = ExtractExePathFromSessionIdentifier(sessionId, map);
            if (resolved.Length == 0 && !builtNow) {
                Dictionary<string, string> refreshed = null;
                lock (VolumeMapGate) {
                    DateTime now = DateTime.UtcNow;
                    if (ShouldRefreshVolumeMap(now, CachedVolumeDeviceMapUtc)) {
                        CachedVolumeDeviceMap = BuildVolumeDeviceMap();
                        CachedVolumeDeviceMapUtc = now;
                    }
                    refreshed = CachedVolumeDeviceMap;
                }
                if (!Object.ReferenceEquals(refreshed, map)) {
                    resolved = ExtractExePathFromSessionIdentifier(sessionId, refreshed);
                }
            }
            return resolved;
        }

        static string ExtractSafeExeStem(string executablePath) {
            if (String.IsNullOrWhiteSpace(executablePath)) return "";
            try {
                return SanitizeSessionName(Path.GetFileNameWithoutExtension(executablePath));
            } catch (ArgumentException ex) {
                SafeDiagnostic.Transition("audio_sessions", "exe_stem_error:" + ex.GetType().Name);
                return "";
            }
        }

        internal static string AppendSessionQualifier(string baseName, string qualifier) {
            if (String.IsNullOrEmpty(qualifier)) return baseName ?? "";
            string suffix = " (" + qualifier + ")";
            if (suffix.Length >= 44) return SanitizeSessionName((baseName ?? "") + suffix);
            int maxBase = 48 - suffix.Length;
            string b = baseName ?? "";
            if (b.Length > maxBase) {
                int len = maxBase;
                if (len > 0 && Char.IsHighSurrogate(b[len - 1])) len--;
                b = len > 0 ? b.Substring(0, len).TrimEnd() : "";
            }
            return SanitizeSessionName(b + suffix);
        }

        internal static AudioAppSession[] AggregateActiveSessions(IList<RawAudioSession> rawSessions, string endpointId) {
            if (rawSessions == null || rawSessions.Count == 0) return new AudioAppSession[0];
            var map = new Dictionary<string, AudioAppSession>(StringComparer.OrdinalIgnoreCase);
            var primaryDescByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var primaryPidByKey = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            var pidsByKey = new Dictionary<string, List<uint>>(StringComparer.OrdinalIgnoreCase);
            var order = new List<AudioAppSession>();
            for (int i = 0; i < rawSessions.Count; i++) {
                var item = rawSessions[i];
                if (item == null || !item.Active || item.IsSystemSounds) continue;
                string key = BuildSessionGroupKey(item.ExecutablePath, item.GroupingParam, item.ProcessId, item.SessionIdentifier);
                string friendly = ResolveFriendlySessionName(item.RawDisplayName, item.FileDescription, item.ExecutablePath, item.ProcessId);
                string cleanDesc = SanitizeSessionName(item.FileDescription);
                AudioAppSession group;
                if (!map.TryGetValue(key, out group)) {
                    group = new AudioAppSession {
                        Key = key,
                        DisplayName = friendly,
                        ExecutablePath = item.ExecutablePath ?? "",
                        VolumePercent = Math.Max(0, Math.Min(100, item.VolumePercent)),
                        Muted = item.Muted,
                        Active = true,
                        SessionCount = 1,
                        EndpointId = endpointId ?? ""
                    };
                    map[key] = group;
                    primaryDescByKey[key] = cleanDesc;
                    primaryPidByKey[key] = item.ProcessId;
                    var plist = new List<uint>();
                    if (item.ProcessId > 0) plist.Add(item.ProcessId);
                    pidsByKey[key] = plist;
                    order.Add(group);
                } else {
                    group.SessionCount++;
                    if (item.VolumePercent > group.VolumePercent) group.VolumePercent = Math.Max(0, Math.Min(100, item.VolumePercent));
                    // Group is muted only if every active session in the group is muted
                    group.Muted = group.Muted && item.Muted;
                    if (String.IsNullOrEmpty(group.ExecutablePath) && !String.IsNullOrEmpty(item.ExecutablePath)) {
                        group.ExecutablePath = item.ExecutablePath;
                    }
                    if (cleanDesc.Length > 0 && String.IsNullOrEmpty(primaryDescByKey[key])) {
                        primaryDescByKey[key] = cleanDesc;
                    }
                    if (primaryPidByKey[key] == 0 && item.ProcessId > 0) {
                        primaryPidByKey[key] = item.ProcessId;
                    }
                    List<uint> plist;
                    if (item.ProcessId > 0 && pidsByKey.TryGetValue(key, out plist) && plist.Count < 32 && !plist.Contains(item.ProcessId)) {
                        plist.Add(item.ProcessId);
                    }
                    if (group.DisplayName.StartsWith("应用 #", StringComparison.Ordinal) && !friendly.StartsWith("应用 #", StringComparison.Ordinal)) {
                        group.DisplayName = friendly;
                    }
                }
            }
            for (int i = 0; i < order.Count; i++) {
                List<uint> plist;
                if (pidsByKey.TryGetValue(order[i].Key, out plist) && plist.Count > 0) {
                    order[i].ProcessIds = plist.ToArray();
                }
            }

            // Disambiguate distinct executables/groups that registered an identical friendly DisplayName
            // (e.g. GameViewer.exe "网易UU远程" vs GameViewerServer.exe "网易UU远程" with FileDescription "网易UU远程服务").
            var nameCounts = new Dictionary<string, int>(StringComparer.CurrentCultureIgnoreCase);
            for (int i = 0; i < order.Count; i++) {
                string n = order[i].DisplayName ?? "";
                int c;
                nameCounts[n] = nameCounts.TryGetValue(n, out c) ? c + 1 : 1;
            }
            for (int i = 0; i < order.Count; i++) {
                var g = order[i];
                int c;
                if (nameCounts.TryGetValue(g.DisplayName ?? "", out c) && c > 1) {
                    string desc;
                    if (primaryDescByKey.TryGetValue(g.Key, out desc) && desc.Length > 0
                        && !String.Equals(desc, g.DisplayName, StringComparison.CurrentCultureIgnoreCase)) {
                        g.DisplayName = desc;
                    }
                }
            }
            nameCounts.Clear();
            for (int i = 0; i < order.Count; i++) {
                string n = order[i].DisplayName ?? "";
                int c;
                nameCounts[n] = nameCounts.TryGetValue(n, out c) ? c + 1 : 1;
            }
            for (int i = 0; i < order.Count; i++) {
                var g = order[i];
                int c;
                if (nameCounts.TryGetValue(g.DisplayName ?? "", out c) && c > 1) {
                    string stem = ExtractSafeExeStem(g.ExecutablePath);
                    uint pid;
                    primaryPidByKey.TryGetValue(g.Key, out pid);
                    string qualifier = (stem.Length > 0 && !String.Equals(stem, g.DisplayName, StringComparison.CurrentCultureIgnoreCase))
                        ? stem
                        : (pid > 0 ? ("#" + pid) : "");
                    if (qualifier.Length > 0) {
                        g.DisplayName = AppendSessionQualifier(g.DisplayName, qualifier);
                    }
                }
            }
            nameCounts.Clear();
            for (int i = 0; i < order.Count; i++) {
                string n = order[i].DisplayName ?? "";
                int c;
                nameCounts[n] = nameCounts.TryGetValue(n, out c) ? c + 1 : 1;
            }
            for (int i = 0; i < order.Count; i++) {
                var g = order[i];
                int c;
                if (nameCounts.TryGetValue(g.DisplayName ?? "", out c) && c > 1) {
                    uint pid;
                    primaryPidByKey.TryGetValue(g.Key, out pid);
                    if (pid > 0) {
                        g.DisplayName = AppendSessionQualifier(g.DisplayName, "#" + pid);
                    }
                }
            }

            order.Sort(delegate(AudioAppSession a, AudioAppSession b) {
                int cmp = StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName ?? "", b.DisplayName ?? "");
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Key ?? "", b.Key ?? "");
            });
            return order.ToArray();
        }

        static string QueryProcessPathSafe(uint pid) {
            if (pid == 0) return "";
            IntPtr handle = IntPtr.Zero;
            try {
                handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
                if (handle == IntPtr.Zero) return "";
                var sb = new StringBuilder(520);
                uint size = (uint)sb.Capacity;
                if (QueryFullProcessImageName(handle, 0, sb, ref size) && size > 0) {
                    return sb.ToString();
                }
                return "";
            } catch (Exception ex) {
                SafeDiagnostic.Transition("audio_sessions", "query_proc_error:" + ex.GetType().Name);
                return "";
            } finally {
                if (handle != IntPtr.Zero) CloseHandle(handle);
            }
        }

        static string ReadFileDescriptionSafe(string exePath) {
            if (String.IsNullOrWhiteSpace(exePath)) return "";
            try {
                if (!File.Exists(exePath)) return "";
                var info = FileVersionInfo.GetVersionInfo(exePath);
                return info == null ? "" : (info.FileDescription ?? "");
            } catch (Exception ex) {
                SafeDiagnostic.Transition("audio_sessions", "file_desc_error:" + ex.GetType().Name);
                return "";
            }
        }

        static string ResolveIndirectStringSafe(string value) {
            if (String.IsNullOrWhiteSpace(value)) return "";
            string trimmed = value.Trim();
            if (!trimmed.StartsWith("@", StringComparison.Ordinal)) return trimmed;
            try {
                var sb = new StringBuilder(260);
                if (SHLoadIndirectString(trimmed, sb, (uint)sb.Capacity, IntPtr.Zero) == 0) {
                    string resolved = sb.ToString().Trim();
                    if (resolved.Length > 0) return resolved;
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("audio_sessions", "indirect_str_error:" + ex.GetType().Name);
            }
            return "";
        }
    }
}
