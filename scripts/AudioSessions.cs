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

    // Small bounded in-memory icon cache for UI-thread rendering of active app sessions.
    internal static class AppSessionIconCache {
        const int MaxEntries = 128;
        static readonly object Gate = new object();
        static readonly Dictionary<string, Bitmap> Cache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        static readonly Queue<string> Order = new Queue<string>(MaxEntries);

        internal static Bitmap Get16(string executablePath) {
            if (String.IsNullOrWhiteSpace(executablePath)) return null;
            string key = executablePath.Trim();
            // Never probe UNC/network share paths on the UI paint thread (SMB timeouts can stall rendering).
            if (key.StartsWith(@"\\", StringComparison.Ordinal) || key.StartsWith("//", StringComparison.Ordinal)) {
                return null;
            }
            lock (Gate) {
                Bitmap existing;
                if (Cache.TryGetValue(key, out existing)) return existing;
                while (Cache.Count >= MaxEntries && Order.Count > 0) {
                    string oldest = Order.Dequeue();
                    Cache.Remove(oldest);
                }
                Bitmap loaded = ExtractSafe16(key);
                Cache[key] = loaded;
                Order.Enqueue(key);
                return loaded;
            }
        }

        static Bitmap ExtractSafe16(string executablePath) {
            try {
                if (!File.Exists(executablePath)) return null;
                using (var icon = Icon.ExtractAssociatedIcon(executablePath)) {
                    if (icon == null) return null;
                    var bmp = new Bitmap(16, 16, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(bmp)) {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        g.Clear(Color.Transparent);
                        g.DrawIcon(icon, new Rectangle(0, 0, 16, 16));
                    }
                    return bmp;
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("audio_session_icon", "extract_error:" + ex.GetType().Name);
                return null;
            }
        }
    }

    public static partial class AudioControl {
        static readonly Guid SessionManager2InterfaceId = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        const uint ProcessQueryLimitedInformation = 0x1000;
        const int AudioSessionStateActive = 1;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("shlwapi.dll", BestFitMapping = false, CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = false, ThrowOnUnmappableChar = true)]
        static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, uint cchOutBuf, IntPtr ppvReserved);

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
                    result.OperationSucceeded = String.IsNullOrEmpty(result.Error);
                    return result;
                }
            });
        }

        public static AudioReading SetAppSessionVolume(string expectedEndpointId, string sessionKey, int percent) {
            if (String.IsNullOrWhiteSpace(expectedEndpointId) || String.IsNullOrWhiteSpace(sessionKey) || percent < 0 || percent > 100) {
                return FailedReading("无效的应用音量参数。");
            }
            return OnAudioThread(delegate {
                using (var session = new AudioSession()) {
                    AudioReading before = ReadCore(session);
                    if (String.IsNullOrEmpty(before.VolumeEndpointId) || !SameId(before.VolumeEndpointId, expectedEndpointId)) {
                        PopulateActiveSessions(session, before);
                        before.Error = AddError(before.Error, "默认输出设备已改变，未调整应用音量。");
                        before.OperationSucceeded = false;
                        return before;
                    }
                    int matched;
                    string applyError;
                    bool ok = ApplySessionMutation(session, before.VolumeEndpointId, sessionKey, percent, null, out matched, out applyError);
                    AudioReading after = ReadCore(session);
                    PopulateActiveSessions(session, after);
                    if (!ok) {
                        after.Error = AddError(after.Error, applyError ?? "调整应用音量失败。");
                        after.OperationSucceeded = false;
                    } else if (matched == 0) {
                        after.Error = AddError(after.Error, "该应用已停止发声，列表已刷新。");
                        after.OperationSucceeded = false;
                    } else {
                        after.OperationSucceeded = String.IsNullOrEmpty(after.Error);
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
                    if (String.IsNullOrEmpty(before.VolumeEndpointId) || !SameId(before.VolumeEndpointId, expectedEndpointId)) {
                        PopulateActiveSessions(session, before);
                        before.Error = AddError(before.Error, "默认输出设备已改变，未更改应用静音状态。");
                        before.OperationSucceeded = false;
                        return before;
                    }
                    int matched;
                    string applyError;
                    bool ok = ApplySessionMutation(session, before.VolumeEndpointId, sessionKey, null, mute, out matched, out applyError);
                    AudioReading after = ReadCore(session);
                    PopulateActiveSessions(session, after);
                    if (!ok) {
                        after.Error = AddError(after.Error, applyError ?? "更改应用静音失败。");
                        after.OperationSucceeded = false;
                    } else if (matched == 0) {
                        after.Error = AddError(after.Error, "该应用已停止发声，列表已刷新。");
                        after.OperationSucceeded = false;
                    } else {
                        after.OperationSucceeded = String.IsNullOrEmpty(after.Error);
                    }
                    return after;
                }
            });
        }

        static void PopulateActiveSessions(AudioSession session, AudioReading reading) {
            if (reading == null) return;
            reading.AppSessions = new AudioAppSession[0];
            reading.AppSessionsLoaded = true;
            if (String.IsNullOrEmpty(reading.VolumeEndpointId)) return;
            var raw = EnumerateActiveRawSessions(session, reading.VolumeEndpointId);
            reading.AppSessions = AggregateActiveSessions(raw, reading.VolumeEndpointId);
        }

        static List<RawAudioSession> EnumerateActiveRawSessions(AudioSession audioSession, string endpointId) {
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
                if (enumerator.GetCount(out count) < 0 || count <= 0) return list;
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
                        string sessionId;
                        if (ctrl2.GetSessionIdentifier(out sessionId) < 0) sessionId = null;
                        Guid grouping;
                        if (ctrl2.GetGroupingParam(out grouping) < 0) grouping = Guid.Empty;
                        float scalar;
                        if (simpleVol.GetMasterVolume(out scalar) < 0) scalar = 1f;
                        bool muted;
                        if (simpleVol.GetMute(out muted) < 0) muted = false;

                        string exePath = QueryProcessPathSafe(pid);
                        string fileDesc = ReadFileDescriptionSafe(exePath);

                        list.Add(new RawAudioSession {
                            SessionIdentifier = sessionId,
                            GroupingParam = grouping,
                            ProcessId = pid,
                            RawDisplayName = ResolveIndirectStringSafe(rawName),
                            ExecutablePath = exePath,
                            FileDescription = fileDesc,
                            VolumePercent = Math.Max(0, Math.Min(100, (int)Math.Round(scalar * 100f))),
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

        static bool ApplySessionMutation(AudioSession audioSession, string endpointId, string targetKey, int? percent, bool? mute, out int matchedCount, out string error) {
            matchedCount = 0;
            error = null;
            IMMDevice device = null;
            object mgrObj = null;
            IAudioSessionEnumerator enumerator = null;
            try {
                if (audioSession.Enumerator.GetDevice(endpointId, out device) < 0 || device == null) {
                    error = "无法打开当前音频输出设备。";
                    return false;
                }
                Guid iid = SessionManager2InterfaceId;
                if (device.Activate(ref iid, 23, IntPtr.Zero, out mgrObj) < 0 || mgrObj == null) {
                    error = "无法访问音频会话管理器。";
                    return false;
                }
                var manager = (IAudioSessionManager2)mgrObj;
                if (manager.GetSessionEnumerator(out enumerator) < 0 || enumerator == null) {
                    error = "无法枚举音频会话。";
                    return false;
                }
                int count;
                if (enumerator.GetCount(out count) < 0 || count <= 0) return true;
                int limit = Math.Min(count, 128);
                Guid context = ChangeContext;
                for (int i = 0; i < limit; i++) {
                    object ctrlObj = null;
                    try {
                        if (enumerator.GetSession(i, out ctrlObj) < 0 || ctrlObj == null) continue;
                        var ctrl2 = ctrlObj as IAudioSessionControl2;
                        var simpleVol = ctrlObj as ISimpleAudioVolume;
                        if (ctrl2 == null || simpleVol == null) continue;

                        int state;
                        if (ctrl2.GetState(out state) < 0 || state != AudioSessionStateActive) continue;
                        if (ctrl2.IsSystemSoundsSession() == 0) continue;

                        uint pid;
                        if (ctrl2.GetProcessId(out pid) < 0) pid = 0;
                        string sessionId;
                        if (ctrl2.GetSessionIdentifier(out sessionId) < 0) sessionId = null;
                        Guid grouping;
                        if (ctrl2.GetGroupingParam(out grouping) < 0) grouping = Guid.Empty;
                        string exePath = QueryProcessPathSafe(pid);

                        string key = BuildSessionGroupKey(exePath, grouping, pid, sessionId);
                        if (!String.Equals(key, targetKey, StringComparison.OrdinalIgnoreCase)) continue;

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
                        if (hr >= 0) matchedCount++;
                        else error = "Windows 拒绝修改应用音量 (0x" + hr.ToString("X8") + ")。";
                    } catch (Exception ex) {
                        SafeDiagnostic.Transition("audio_sessions", "mutate_item_error:" + ex.GetType().Name);
                    } finally {
                        ReleaseCom(ctrlObj);
                    }
                }
                return matchedCount > 0 || error == null;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("audio_sessions", "mutate_error:" + ex.GetType().Name);
                error = "修改应用音量失败：" + ex.Message;
                return false;
            } finally {
                ReleaseCom(enumerator);
                ReleaseCom(mgrObj);
                ReleaseCom(device);
            }
        }

        // Pure testable helpers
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
                if ((c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069') || c == '\u200E' || c == '\u200F') continue;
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

        internal static AudioAppSession[] AggregateActiveSessions(IList<RawAudioSession> rawSessions, string endpointId) {
            if (rawSessions == null || rawSessions.Count == 0) return new AudioAppSession[0];
            var map = new Dictionary<string, AudioAppSession>(StringComparer.OrdinalIgnoreCase);
            var order = new List<AudioAppSession>();
            for (int i = 0; i < rawSessions.Count; i++) {
                var item = rawSessions[i];
                if (item == null || !item.Active || item.IsSystemSounds) continue;
                string key = BuildSessionGroupKey(item.ExecutablePath, item.GroupingParam, item.ProcessId, item.SessionIdentifier);
                string friendly = ResolveFriendlySessionName(item.RawDisplayName, item.FileDescription, item.ExecutablePath, item.ProcessId);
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
                    order.Add(group);
                } else {
                    group.SessionCount++;
                    if (item.VolumePercent > group.VolumePercent) group.VolumePercent = Math.Max(0, Math.Min(100, item.VolumePercent));
                    // Group is muted only if every active session in the group is muted
                    group.Muted = group.Muted && item.Muted;
                    if (String.IsNullOrEmpty(group.ExecutablePath) && !String.IsNullOrEmpty(item.ExecutablePath)) {
                        group.ExecutablePath = item.ExecutablePath;
                    }
                    if (group.DisplayName.StartsWith("应用 #", StringComparison.Ordinal) && !friendly.StartsWith("应用 #", StringComparison.Ordinal)) {
                        group.DisplayName = friendly;
                    }
                }
            }
            order.Sort(delegate(AudioAppSession a, AudioAppSession b) {
                return StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName ?? "", b.DisplayName ?? "");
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
