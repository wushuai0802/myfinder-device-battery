using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AtkBattery {
    // Clean-room WinRT/COM interop for Windows 10 (1803+) / Windows 11 per-application
    // persistent audio endpoint routing via Windows.Media.Internal.AudioPolicyConfig.
    // Only the two EarTrumpet/SoundSwitch-verified 19-slot interfaces are activated
    // (Win10 21H2 / Win11 21H2-26H2 ab3d4648 & Win10 1803-21H1 2a59116d); older builds fail closed.
    // Always invoked inside the isolated --audio-broker child process so OS ABI changes
    // can never impact the main tray process.
    internal sealed class AppAudioPolicy : IDisposable {
        internal const string MmDevApiPrefix = @"\\?\SWD#MMDEVAPI#";
        internal const string RenderInterfaceSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
        internal const string CaptureInterfaceSuffix = "#{2eef81be-33fa-4800-9670-1cd474972c3f}";
        const string ActivatableClassId = "Windows.Media.Internal.AudioPolicyConfig";
        internal const int HrProcessNoAudio = unchecked((int)0x80070057); // E_INVALIDARG
        internal const int HrAccessDenied = unchecked((int)0x80070005); // E_ACCESSDENIED
        const int DataFlowRender = 0;
        const int RoleConsole = 0;
        const int RoleMultimedia = 1;

        [DllImport("combase.dll", PreserveSig = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object factory);

        [DllImport("combase.dll", PreserveSig = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, uint length, out IntPtr hstring);

        [DllImport("combase.dll", PreserveSig = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("combase.dll", PreserveSig = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

        [ComImport, Guid("ab3d4648-e242-459f-b02f-541c70306324"), InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
        interface IAudioPolicyConfig21H2 {
            int _01(); int _02(); int _03(); int _04(); int _05();
            int _06(); int _07(); int _08(); int _09(); int _10();
            int _11(); int _12(); int _13(); int _14(); int _15();
            int _16(); int _17(); int _18(); int _19();
            [PreserveSig] int SetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, IntPtr deviceId);
            [PreserveSig] int GetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, out IntPtr deviceId);
            [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
        }

        [ComImport, Guid("2a59116d-6c4f-45e0-a74f-707e3fef9258"), InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
        interface IAudioPolicyConfigDownlevel {
            int _01(); int _02(); int _03(); int _04(); int _05();
            int _06(); int _07(); int _08(); int _09(); int _10();
            int _11(); int _12(); int _13(); int _14(); int _15();
            int _16(); int _17(); int _18(); int _19();
            [PreserveSig] int SetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, IntPtr deviceId);
            [PreserveSig] int GetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, out IntPtr deviceId);
            [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
        }

        readonly object gate = new object();
        object comFactory;
        IAudioPolicyConfig21H2 factory21H2;
        IAudioPolicyConfigDownlevel factoryDownlevel;
        volatile bool disposed;

        internal bool Available {
            get {
                lock (gate) {
                    return !disposed && (factory21H2 != null || factoryDownlevel != null);
                }
            }
        }

        internal static AppAudioPolicy TryCreate() {
            var policy = new AppAudioPolicy();
            if (!policy.Activate()) {
                policy.Dispose();
                return null;
            }
            return policy;
        }

        static void ReleaseComObjectSafe(object obj) {
            if (obj == null) return;
            try {
                if (Marshal.IsComObject(obj)) Marshal.FinalReleaseComObject(obj);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("app_audio_routing", "release_error:" + ex.GetType().Name);
            }
        }

        bool Activate() {
            IntPtr hClass = IntPtr.Zero;
            try {
                int hrStr = WindowsCreateString(ActivatableClassId, (uint)ActivatableClassId.Length, out hClass);
                if (hrStr < 0 || hClass == IntPtr.Zero) {
                    hClass = IntPtr.Zero;
                    return false;
                }

                Guid iid21 = typeof(IAudioPolicyConfig21H2).GUID;
                object obj;
                if (RoGetActivationFactory(hClass, ref iid21, out obj) >= 0 && obj != null) {
                    var typed = obj as IAudioPolicyConfig21H2;
                    if (typed != null) {
                        bool stored = false;
                        lock (gate) {
                            if (!disposed) {
                                comFactory = obj;
                                factory21H2 = typed;
                                stored = true;
                            }
                        }
                        if (stored) return true;
                    }
                    ReleaseComObjectSafe(obj);
                }

                Guid iidDown = typeof(IAudioPolicyConfigDownlevel).GUID;
                if (RoGetActivationFactory(hClass, ref iidDown, out obj) >= 0 && obj != null) {
                    var typed = obj as IAudioPolicyConfigDownlevel;
                    if (typed != null) {
                        bool stored = false;
                        lock (gate) {
                            if (!disposed) {
                                comFactory = obj;
                                factoryDownlevel = typed;
                                stored = true;
                            }
                        }
                        if (stored) return true;
                    }
                    ReleaseComObjectSafe(obj);
                }
                return false;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("app_audio_routing", "activate_error:" + ex.GetType().Name);
                return false;
            } finally {
                if (hClass != IntPtr.Zero) {
                    try { WindowsDeleteString(hClass); }
                    catch (Exception ex) { SafeDiagnostic.Transition("app_audio_routing", "del_hstr_error:" + ex.GetType().Name); }
                }
            }
        }

        internal bool TryGetPersistedRenderEndpoint(uint processId, out string endpointId) {
            endpointId = "";
            if (!Available || processId == 0) return false;
            if (TryReadRoleEndpoint(processId, RoleMultimedia, out endpointId)) return true;
            return TryReadRoleEndpoint(processId, RoleConsole, out endpointId);
        }

        bool TryReadRoleEndpoint(uint processId, int role, out string endpointId) {
            endpointId = "";
            IntPtr hResult = IntPtr.Zero;
            try {
                int hr = CallGet(processId, DataFlowRender, role, out hResult);
                if (hr < 0 || hResult == IntPtr.Zero) {
                    hResult = IntPtr.Zero;
                    return false;
                }
                uint length;
                IntPtr buffer = WindowsGetStringRawBuffer(hResult, out length);
                if (buffer == IntPtr.Zero || length == 0 || length > 4096) return false;
                string raw = Marshal.PtrToStringUni(buffer, (int)length);
                endpointId = UnpackRenderEndpointToken(raw);
                return !String.IsNullOrEmpty(endpointId);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("app_audio_routing", "get_error:" + ex.GetType().Name);
                endpointId = "";
                return false;
            } finally {
                if (hResult != IntPtr.Zero) {
                    try { WindowsDeleteString(hResult); }
                    catch (Exception ex) { SafeDiagnostic.Transition("app_audio_routing", "del_res_error:" + ex.GetType().Name); }
                }
            }
        }

        internal bool TryClearPersistedRenderEndpoint(uint processId, out int lastHr) {
            lastHr = 0;
            if (!Available || processId == 0) {
                lastHr = unchecked((int)0x80004001);
                return false;
            }
            try {
                int hrMedia = CallSet(processId, DataFlowRender, RoleMultimedia, IntPtr.Zero);
                int hrConsole = CallSet(processId, DataFlowRender, RoleConsole, IntPtr.Zero);
                if (hrMedia == 0 && hrConsole == 0) {
                    lastHr = 0;
                    return true;
                }
                if (hrMedia == 0 || hrConsole == 0) {
                    SafeDiagnostic.Transition("app_audio_routing", "clear_partial:" + hrMedia.ToString("X8") + "/" + hrConsole.ToString("X8"));
                    lastHr = 0;
                    return true;
                }
                lastHr = hrMedia != 0 ? hrMedia : hrConsole;
                return false;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("app_audio_routing", "clear_error:" + ex.GetType().Name);
                lastHr = unchecked((int)0x80004005);
                return false;
            }
        }

        internal bool TrySetPersistedRenderEndpoint(uint processId, string targetEndpointId, out int lastHr) {
            lastHr = 0;
            if (!Available || processId == 0) {
                lastHr = unchecked((int)0x80004001); // E_NOTIMPL
                return false;
            }
            string token = FormatRenderEndpointToken(targetEndpointId);
            if (String.IsNullOrEmpty(token)) {
                lastHr = HrProcessNoAudio;
                return false;
            }
            IntPtr hToken = IntPtr.Zero;
            try {
                int hrStr = WindowsCreateString(token, (uint)token.Length, out hToken);
                if (hrStr < 0 || hToken == IntPtr.Zero) {
                    hToken = IntPtr.Zero;
                    lastHr = hrStr != 0 ? hrStr : HrProcessNoAudio;
                    return false;
                }
                int hrMedia = CallSet(processId, DataFlowRender, RoleMultimedia, hToken);
                int hrConsole = CallSet(processId, DataFlowRender, RoleConsole, hToken);
                if (hrMedia == 0 && hrConsole == 0) {
                    lastHr = 0;
                    return true;
                }
                if (hrMedia == 0 || hrConsole == 0) {
                    SafeDiagnostic.Transition("app_audio_routing", "set_partial:" + hrMedia.ToString("X8") + "/" + hrConsole.ToString("X8"));
                    lastHr = 0;
                    return true;
                }
                lastHr = hrMedia != 0 ? hrMedia : hrConsole;
                return false;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("app_audio_routing", "set_error:" + ex.GetType().Name);
                lastHr = unchecked((int)0x80004005);
                return false;
            } finally {
                if (hToken != IntPtr.Zero) {
                    try { WindowsDeleteString(hToken); }
                    catch (Exception ex) { SafeDiagnostic.Transition("app_audio_routing", "del_tok_error:" + ex.GetType().Name); }
                }
            }
        }

        int CallGet(uint processId, int flow, int role, out IntPtr hstring) {
            hstring = IntPtr.Zero;
            lock (gate) {
                if (disposed) return unchecked((int)0x80004001);
                int hr;
                if (factory21H2 != null) hr = factory21H2.GetPersistedDefaultAudioEndpoint(processId, flow, role, out hstring);
                else if (factoryDownlevel != null) hr = factoryDownlevel.GetPersistedDefaultAudioEndpoint(processId, flow, role, out hstring);
                else return unchecked((int)0x80004001);
                if (hr < 0) hstring = IntPtr.Zero;
                return hr;
            }
        }

        int CallSet(uint processId, int flow, int role, IntPtr hstring) {
            lock (gate) {
                if (disposed) return unchecked((int)0x80004001);
                if (factory21H2 != null) return factory21H2.SetPersistedDefaultAudioEndpoint(processId, flow, role, hstring);
                if (factoryDownlevel != null) return factoryDownlevel.SetPersistedDefaultAudioEndpoint(processId, flow, role, hstring);
                return unchecked((int)0x80004001);
            }
        }

        public void Dispose() {
            lock (gate) {
                if (disposed) return;
                disposed = true;
                factory21H2 = null;
                factoryDownlevel = null;
                if (comFactory != null) {
                    ReleaseComObjectSafe(comFactory);
                    comFactory = null;
                }
            }
        }

        // Pure testable static helpers
        internal static string FormatRenderEndpointToken(string endpointId) {
            if (String.IsNullOrWhiteSpace(endpointId)) return "";
            for (int i = 0; i < endpointId.Length; i++) {
                if (Char.IsControl(endpointId[i])) return "";
            }
            string clean = endpointId.Trim();
            if (clean.Length > 1024) return "";
            if (clean.EndsWith(CaptureInterfaceSuffix, StringComparison.OrdinalIgnoreCase)) return "";
            string core = clean;
            if (clean.StartsWith(MmDevApiPrefix, StringComparison.OrdinalIgnoreCase) ||
                clean.EndsWith(RenderInterfaceSuffix, StringComparison.OrdinalIgnoreCase)) {
                core = UnpackRenderEndpointToken(clean);
            }
            if (!IsValidEndpointId(core)) return "";
            return MmDevApiPrefix + core + RenderInterfaceSuffix;
        }

        internal static string UnpackRenderEndpointToken(string rawToken) {
            if (String.IsNullOrWhiteSpace(rawToken)) return "";
            for (int i = 0; i < rawToken.Length; i++) {
                if (Char.IsControl(rawToken[i])) return "";
            }
            string s = rawToken.Trim();
            if (s.Length > 1024) return "";
            if (s.StartsWith(MmDevApiPrefix, StringComparison.OrdinalIgnoreCase)) {
                s = s.Substring(MmDevApiPrefix.Length);
            }
            if (s.EndsWith(RenderInterfaceSuffix, StringComparison.OrdinalIgnoreCase)) {
                s = s.Substring(0, s.Length - RenderInterfaceSuffix.Length);
            } else if (s.EndsWith(CaptureInterfaceSuffix, StringComparison.OrdinalIgnoreCase)) {
                s = s.Substring(0, s.Length - CaptureInterfaceSuffix.Length);
            }
            string unpacked = s.Trim();
            return IsValidEndpointId(unpacked) ? unpacked : "";
        }

        internal static string NormalizeRouteKey(string key) {
            if (String.IsNullOrWhiteSpace(key)) return null;
            for (int i = 0; i < key.Length; i++) {
                if (Char.IsControl(key[i])) return null;
            }
            string trimmed = key.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 320) return null;
            return trimmed.ToLowerInvariant();
        }

        internal static bool IsValidEndpointId(string endpointId) {
            if (String.IsNullOrWhiteSpace(endpointId)) return false;
            for (int i = 0; i < endpointId.Length; i++) {
                if (Char.IsControl(endpointId[i])) return false;
            }
            string trimmed = endpointId.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 512) return false;
            return true;
        }

        internal static string ShortEndpointLabel(string endpointName, string endpointId, AudioReading reading) {
            if (String.IsNullOrWhiteSpace(endpointId)) return "默认";
            if (reading != null) {
                if (!String.IsNullOrEmpty(reading.HeadsetId) && AudioControl.SameId(reading.HeadsetId, endpointId)) return "耳机";
                if (!String.IsNullOrEmpty(reading.SpeakerId) && AudioControl.SameId(reading.SpeakerId, endpointId)) return "扬声器";
            }
            string name = "";
            if (reading != null && reading.Devices != null) {
                for (int i = 0; i < reading.Devices.Length; i++) {
                    var d = reading.Devices[i];
                    if (d != null && d.Flow == 0 && AudioControl.SameId(d.Id, endpointId)) {
                        name = (d.Name ?? "").Trim();
                        break;
                    }
                }
            }
            if (name.Length == 0) name = (endpointName ?? "").Trim();
            if (name.Length == 0) return "指定设备";
            int paren = name.IndexOf('(');
            if (paren > 1) {
                string prefix = name.Substring(0, paren).Trim();
                if (prefix.Length >= 2 && prefix.Length <= 10) return prefix;
            }
            if (name.Length <= 8) return name;
            int take = 7;
            if (take > 0 && Char.IsHighSurrogate(name[take - 1])) take--;
            return name.Substring(0, take).TrimEnd() + "…";
        }

        internal static AudioDeviceChoice[] ActiveRenderDevices(AudioReading reading) {
            if (reading == null || reading.Devices == null || reading.Devices.Length == 0) {
                return new AudioDeviceChoice[0];
            }
            var list = new List<AudioDeviceChoice>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < reading.Devices.Length; i++) {
                var d = reading.Devices[i];
                if (d == null || d.Flow != 0 || !IsValidEndpointId(d.Id)) continue;
                if (seen.Add(d.Id)) list.Add(d);
            }
            return list.ToArray();
        }
    }
}
