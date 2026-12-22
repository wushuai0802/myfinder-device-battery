using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class LocalHardwareChoice {
        internal string Id;
        internal string Kind;
        internal string Name;
        internal string Subtitle;
        internal string SpecsText;
        internal string TransportLabel;
        internal bool AlreadyAdded;
        internal int Priority;
    }

    internal sealed class GpuScanRecord {
        internal string Name;
        internal long VramBytes;
    }

    // 纯只读本机硬件展示快导扫描器：
    // 仅使用 Win32 QueryDisplayConfig / EnumDisplaySettingsEx / EnumDisplayDevices 与只读注册表读取显示器、显卡与处理器型号，
    // 不引入 WMI/System.Management，绝不执行任何硬件或注册表写入。
    internal static class LocalHardwareShowcaseScanner {
        const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
        const int ENUM_CURRENT_SETTINGS = -1;
        const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
        const uint DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2;
        const string DisplayAdapterClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        const string CentralProcessorKey = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";

        [StructLayout(LayoutKind.Sequential)]
        struct LUID {
            internal uint LowPart;
            internal int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_RATIONAL {
            internal uint Numerator;
            internal uint Denominator;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_SOURCE_INFO {
            internal LUID AdapterId;
            internal uint Id;
            internal uint ModeInfoIdx;
            internal uint StatusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_TARGET_INFO {
            internal LUID AdapterId;
            internal uint Id;
            internal uint ModeInfoIdx;
            internal uint OutputTechnology;
            internal uint Rotation;
            internal uint Scaling;
            internal DISPLAYCONFIG_RATIONAL RefreshRate;
            internal uint ScanLineOrdering;
            [MarshalAs(UnmanagedType.Bool)]
            internal bool TargetAvailable;
            internal uint StatusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_INFO {
            internal DISPLAYCONFIG_PATH_SOURCE_INFO SourceInfo;
            internal DISPLAYCONFIG_PATH_TARGET_INFO TargetInfo;
            internal uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_MODE_INFO {
            internal uint InfoType;
            internal uint Id;
            internal LUID AdapterId;
            internal ulong U0;
            internal ulong U1;
            internal ulong U2;
            internal ulong U3;
            internal ulong U4;
            internal ulong U5;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_DEVICE_INFO_HEADER {
            internal uint Type;
            internal uint Size;
            internal LUID AdapterId;
            internal uint Id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAYCONFIG_SOURCE_DEVICE_NAME {
            internal DISPLAYCONFIG_DEVICE_INFO_HEADER Header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            internal string ViewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAYCONFIG_TARGET_DEVICE_NAME {
            internal DISPLAYCONFIG_DEVICE_INFO_HEADER Header;
            internal uint Flags;
            internal uint OutputTechnology;
            internal ushort EdidManufactureId;
            internal ushort EdidProductCodeId;
            internal uint ConnectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            internal string MonitorFriendlyDeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            internal string MonitorDevicePath;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DEVMODE {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            internal string dmDeviceName;
            internal ushort dmSpecVersion;
            internal ushort dmDriverVersion;
            internal ushort dmSize;
            internal ushort dmDriverExtra;
            internal uint dmFields;
            internal int dmPositionX;
            internal int dmPositionY;
            internal uint dmDisplayOrientation;
            internal uint dmDisplayFixedOutput;
            internal short dmColor;
            internal short dmDuplex;
            internal short dmYResolution;
            internal short dmTTOption;
            internal short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            internal string dmFormName;
            internal ushort dmLogPixels;
            internal uint dmBitsPerPel;
            internal uint dmPelsWidth;
            internal uint dmPelsHeight;
            internal uint dmDisplayFlags;
            internal uint dmDisplayFrequency;
            internal uint dmICMMethod;
            internal uint dmICMIntent;
            internal uint dmMediaType;
            internal uint dmDitherType;
            internal uint dmReserved1;
            internal uint dmReserved2;
            internal uint dmPanningWidth;
            internal uint dmPanningHeight;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAY_DEVICE {
            internal int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            internal string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            internal string DeviceString;
            internal uint StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            internal string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            internal string DeviceKey;
        }

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME requestPacket);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool EnumDisplaySettingsEx(string deviceName, int modeNum, ref DEVMODE devMode, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool EnumDisplayDevices(string lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

        internal static List<LocalHardwareChoice> Scan(AudioBindings existingPref) {
            var results = new List<LocalHardwareChoice>();
            try { AppendMonitors(results, existingPref); } catch (Exception ex) { SafeDiagnostic.Transition("hw_scan", "monitor:" + ex.GetType().Name); }
            try { AppendGpus(results, existingPref); } catch (Exception ex) { SafeDiagnostic.Transition("hw_scan", "gpu:" + ex.GetType().Name); }
            try { AppendCpu(results, existingPref); } catch (Exception ex) { SafeDiagnostic.Transition("hw_scan", "cpu:" + ex.GetType().Name); }
            return results;
        }

        internal static void BuildMonitorSpecs(int width, int height, int hz, bool primary, out string subtitle, out string specs) {
            var parts = new List<string>();
            if (width > 0 && height > 0) parts.Add(width.ToString(CultureInfo.InvariantCulture) + "×" + height.ToString(CultureInfo.InvariantCulture));
            if (hz > 0) parts.Add(hz.ToString(CultureInfo.InvariantCulture) + "Hz");
            string mode = String.Join(" · ", parts.ToArray());
            if (primary && mode.Length > 0) subtitle = "主显示器 · " + mode;
            else if (primary) subtitle = "主显示器";
            else if (mode.Length > 0) subtitle = "副显示器 · " + mode;
            else subtitle = "显示器";
            specs = mode.Length > 0 ? (mode + (primary ? " · 主屏" : " · 扩展屏")) : (primary ? "主显示器" : "扩展显示器");
        }

        internal static bool IsVirtualDisplayAdapter(string name) {
            if (String.IsNullOrWhiteSpace(name)) return true;
            string s = name.Trim().ToLowerInvariant();
            string[] filters = {
                "microsoft basic", "basic display", "basic render", "remote", "parsec",
                "oray", "iddsample", "virtual display", "luminon", "citrix", "teamviewer",
                "anydesk", "rdpdd", "spacedesk", "superdisplay", "duet display", "sunlogin", "todesk"
            };
            for (int i = 0; i < filters.Length; i++) {
                if (s.Contains(filters[i])) return true;
            }
            return false;
        }

        internal static bool IsDiscreteGpu(string name) {
            if (String.IsNullOrWhiteSpace(name)) return false;
            string s = name.Trim().ToLowerInvariant();
            if (s.Contains("geforce") || s.Contains("rtx ") || s.Contains("gtx ") || s.Contains("quadro") || s.Contains("titan") || s.Contains("nvidia")) return true;
            if (s.Contains("radeon rx") || s.Contains("radeon pro") || s.Contains("rx ") || s.Contains("radeon vii")) return true;
            if (s.Contains("intel arc") || s.Contains("arc a") || s.Contains("arc b")) return true;
            if (s.Contains("uhd graphics") || s.Contains("hd graphics") || s.Contains("iris xe") || s.Contains("iris plus") ||
                s.Contains("radeon(tm) graphics") || s.Contains("radeon graphics") || s.Contains("vega ") || s.Contains("microsoft")) return false;
            return false;
        }

        internal static string FormatVramBytes(long bytes) {
            if (bytes <= 0) return "";
            double gb = bytes / (1024.0 * 1024.0 * 1024.0);
            if (gb >= 0.95) {
                double rounded = Math.Round(gb);
                if (Math.Abs(gb - rounded) < 0.08) return rounded.ToString("0", CultureInfo.InvariantCulture) + " GB 显存";
                return gb.ToString("0.#", CultureInfo.InvariantCulture) + " GB 显存";
            }
            double mb = Math.Round(bytes / (1024.0 * 1024.0));
            return mb > 0 ? (mb.ToString("0", CultureInfo.InvariantCulture) + " MB 显存") : "";
        }

        internal static List<GpuScanRecord> NormalizeGpuRecords(IList<GpuScanRecord> raw) {
            var map = new Dictionary<string, GpuScanRecord>(StringComparer.OrdinalIgnoreCase);
            if (raw != null) {
                for (int i = 0; i < raw.Count; i++) {
                    var rec = raw[i];
                    if (rec == null || String.IsNullOrWhiteSpace(rec.Name)) continue;
                    string cleanName = Regex.Replace(rec.Name.Trim(), @"\s+", " ");
                    if (IsVirtualDisplayAdapter(cleanName)) continue;
                    GpuScanRecord existing;
                    if (!map.TryGetValue(cleanName, out existing)) {
                        map[cleanName] = new GpuScanRecord { Name = cleanName, VramBytes = rec.VramBytes };
                    } else if (rec.VramBytes > existing.VramBytes) {
                        existing.VramBytes = rec.VramBytes;
                    }
                }
            }
            var list = new List<GpuScanRecord>(map.Values);
            list.Sort(delegate(GpuScanRecord a, GpuScanRecord b) {
                bool da = IsDiscreteGpu(a.Name);
                bool db = IsDiscreteGpu(b.Name);
                if (da != db) return da ? -1 : 1;
                if (a.VramBytes != b.VramBytes) return b.VramBytes.CompareTo(a.VramBytes);
                return String.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        internal static string CleanCpuName(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return "";
            string s = Regex.Replace(raw.Trim(), @"\s+", " ");
            s = Regex.Replace(s, @"\s+with\s+Radeon.*$", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\s+\d+-Core\s+Processor$", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\s*@\s*[0-9.]+\s*GHz.*$", "", RegexOptions.IgnoreCase);
            s = s.Replace("(R)", "").Replace("(TM)", "").Replace("(tm)", "");
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return s;
        }

        static void AppendMonitors(List<LocalHardwareChoice> target, AudioBindings existingPref) {
            uint pathCount, modeCount;
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out pathCount, out modeCount) != 0 || pathCount == 0) return;
            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0) return;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int idx = 0;
            for (int i = 0; i < pathCount; i++) {
                var p = paths[i];
                var targetName = new DISPLAYCONFIG_TARGET_DEVICE_NAME();
                targetName.Header.Type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
                targetName.Header.Size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_TARGET_DEVICE_NAME));
                targetName.Header.AdapterId = p.TargetInfo.AdapterId;
                targetName.Header.Id = p.TargetInfo.Id;
                string friendly = "";
                string devPath = "";
                if (DisplayConfigGetDeviceInfo(ref targetName) == 0) {
                    friendly = (targetName.MonitorFriendlyDeviceName ?? "").Trim();
                    devPath = (targetName.MonitorDevicePath ?? "").Trim();
                }

                var sourceName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                sourceName.Header.Type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                sourceName.Header.Size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME));
                sourceName.Header.AdapterId = p.SourceInfo.AdapterId;
                sourceName.Header.Id = p.SourceInfo.Id;
                string gdiName = "";
                if (DisplayConfigGetDeviceInfo(ref sourceName) == 0) {
                    gdiName = (sourceName.ViewGdiDeviceName ?? "").Trim();
                }

                int w = 0, h = 0, hz = 0;
                bool primary = false;
                if (!String.IsNullOrEmpty(gdiName)) {
                    var dm = new DEVMODE();
                    dm.dmSize = (ushort)Marshal.SizeOf(typeof(DEVMODE));
                    if (EnumDisplaySettingsEx(gdiName, ENUM_CURRENT_SETTINGS, ref dm, 0)) {
                        w = (int)dm.dmPelsWidth;
                        h = (int)dm.dmPelsHeight;
                        hz = (int)dm.dmDisplayFrequency;
                        primary = (dm.dmPositionX == 0 && dm.dmPositionY == 0);
                    }
                    if (String.IsNullOrEmpty(friendly)) {
                        var dd = new DISPLAY_DEVICE();
                        dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                        if (EnumDisplayDevices(gdiName, 0, ref dd, 0) && !String.IsNullOrWhiteSpace(dd.DeviceString)) {
                            string ds = dd.DeviceString.Trim();
                            if (!String.Equals(ds, "Generic PnP Monitor", StringComparison.OrdinalIgnoreCase) &&
                                !String.Equals(ds, "通用即插即用监视器", StringComparison.OrdinalIgnoreCase)) {
                                friendly = ds;
                            }
                        }
                    }
                }
                if (hz <= 0 && p.TargetInfo.RefreshRate.Denominator > 0) {
                    hz = (int)Math.Round((double)p.TargetInfo.RefreshRate.Numerator / p.TargetInfo.RefreshRate.Denominator);
                }

                idx++;
                string displayName = !String.IsNullOrEmpty(friendly) ? friendly : ("显示器 #" + idx.ToString(CultureInfo.InvariantCulture));
                string fingerprint = !String.IsNullOrEmpty(devPath) ? devPath : (displayName + "|" + gdiName + "|" + w + "x" + h);
                if (!seen.Add(fingerprint)) continue;

                string subtitle, specs;
                BuildMonitorSpecs(w, h, hz, primary, out subtitle, out specs);
                string id = DeviceSettings.BuildHardwareShowcaseKey("monitor", fingerprint);
                target.Add(new LocalHardwareChoice {
                    Id = id,
                    Kind = "monitor",
                    Name = DeviceSettings.CleanBoundedText(displayName, 48) ?? displayName,
                    Subtitle = subtitle,
                    SpecsText = specs,
                    TransportLabel = "本机显示器",
                    AlreadyAdded = DeviceSettings.FindShowcaseDevice(existingPref, id) != null,
                    Priority = primary ? 10 : 20 + idx
                });
            }
            target.Sort(delegate(LocalHardwareChoice a, LocalHardwareChoice b) { return a.Priority.CompareTo(b.Priority); });
        }

        static void AppendGpus(List<LocalHardwareChoice> target, AudioBindings existingPref) {
            var raw = new List<GpuScanRecord>();
            using (var classKey = Registry.LocalMachine.OpenSubKey(DisplayAdapterClassKey, false)) {
                if (classKey == null) return;
                string[] subNames = classKey.GetSubKeyNames();
                for (int i = 0; i < subNames.Length; i++) {
                    string sn = subNames[i];
                    if (sn.Length != 4 || !Regex.IsMatch(sn, @"^[0-9]{4}$")) continue;
                    using (var sub = classKey.OpenSubKey(sn, false)) {
                        if (sub == null) continue;
                        string desc = ReadRegistryString(sub.GetValue("DriverDesc"));
                        if (String.IsNullOrWhiteSpace(desc)) desc = ReadRegistryString(sub.GetValue("HardwareInformation.AdapterString"));
                        if (String.IsNullOrWhiteSpace(desc)) continue;
                        long vram = ReadRegistryUnsignedBytesValue(sub.GetValue("HardwareInformation.qwMemorySize"));
                        if (vram <= 0) vram = ReadRegistryUnsignedBytesValue(sub.GetValue("HardwareInformation.MemorySize"));
                        raw.Add(new GpuScanRecord { Name = desc, VramBytes = vram });
                    }
                }
            }
            var gpus = NormalizeGpuRecords(raw);
            for (int i = 0; i < gpus.Count; i++) {
                var gpu = gpus[i];
                bool discrete = IsDiscreteGpu(gpu.Name);
                string vramText = FormatVramBytes(gpu.VramBytes);
                string subtitle = vramText.Length > 0 ? vramText : (discrete ? "独立显卡" : "核显 / 集显");
                string specs = (discrete ? "独立显卡" : "集成显卡") + (vramText.Length > 0 ? (" · " + vramText) : "");
                string id = DeviceSettings.BuildHardwareShowcaseKey("gpu", gpu.Name);
                target.Add(new LocalHardwareChoice {
                    Id = id,
                    Kind = "gpu",
                    Name = DeviceSettings.CleanBoundedText(gpu.Name, 48) ?? gpu.Name,
                    Subtitle = subtitle,
                    SpecsText = specs,
                    TransportLabel = "本机显卡",
                    AlreadyAdded = DeviceSettings.FindShowcaseDevice(existingPref, id) != null,
                    Priority = discrete ? (15 + i) : (50 + i)
                });
            }
        }

        static void AppendCpu(List<LocalHardwareChoice> target, AudioBindings existingPref) {
            string rawName = null;
            using (var cpuKey = Registry.LocalMachine.OpenSubKey(CentralProcessorKey, false)) {
                if (cpuKey != null) rawName = ReadRegistryString(cpuKey.GetValue("ProcessorNameString"));
            }
            string clean = CleanCpuName(rawName);
            if (String.IsNullOrEmpty(clean)) return;
            int threads = Environment.ProcessorCount;
            string subtitle = threads > 0 ? (threads.ToString(CultureInfo.InvariantCulture) + " 逻辑核心") : "处理器";
            string id = DeviceSettings.BuildHardwareShowcaseKey("cpu", clean);
            target.Add(new LocalHardwareChoice {
                Id = id,
                Kind = "cpu",
                Name = DeviceSettings.CleanBoundedText(clean, 48) ?? clean,
                Subtitle = subtitle,
                SpecsText = subtitle,
                TransportLabel = "本机处理器",
                AlreadyAdded = DeviceSettings.FindShowcaseDevice(existingPref, id) != null,
                Priority = 40
            });
        }

        static string ReadRegistryString(object value) {
            if (value == null) return "";
            var s = value as string;
            if (s != null) return s.TrimEnd('\0').Trim();
            var arr = value as string[];
            if (arr != null && arr.Length > 0) return (arr[0] ?? "").TrimEnd('\0').Trim();
            var bytes = value as byte[];
            if (bytes != null && bytes.Length >= 2) {
                return Encoding.Unicode.GetString(bytes).TrimEnd('\0').Trim();
            }
            return "";
        }

        static long ReadRegistryUnsignedBytesValue(object value) {
            if (value == null) return 0;
            if (value is long) return (long)value;
            if (value is ulong) {
                ulong uv = (ulong)value;
                return uv > (ulong)Int64.MaxValue ? Int64.MaxValue : (long)uv;
            }
            if (value is int) return unchecked((uint)(int)value);
            if (value is uint) return (uint)value;
            var bytes = value as byte[];
            if (bytes != null) {
                if (bytes.Length >= 8) {
                    ulong uv = BitConverter.ToUInt64(bytes, 0);
                    return uv > (ulong)Int64.MaxValue ? Int64.MaxValue : (long)uv;
                }
                if (bytes.Length >= 4) {
                    return BitConverter.ToUInt32(bytes, 0);
                }
            }
            return 0;
        }
    }
}
