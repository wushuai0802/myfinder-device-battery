using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AtkBattery;
using Microsoft.Win32.SafeHandles;

namespace AtkBatteryTray {
    // Read-only view of the USB link a receiver runs on. The idea (compare link speed, polling interval and hub
    // depth) comes from Qikasang/usb-checker (MIT); this is an independent implementation. It asks the parent hub
    // only: the HID device itself is never opened, nothing is written and no elevation is requested.
    internal enum UsbLinkSpeed { Unknown = 0, Low, Full, High, Super, SuperPlus }

    internal sealed class UsbLinkSnapshot {
        internal static readonly UsbLinkSnapshot Empty = new UsbLinkSnapshot();
        internal UsbLinkSpeed Speed;
        internal int? BInterval;
        internal int? HubDepth;          // external hubs between the device and the root hub
        internal bool TypeCPort;
        internal string Description;     // name the device reports on the bus
        internal bool HasData { get { return Speed != UsbLinkSpeed.Unknown; } }
        internal int? PeriodUs { get { return BInterval.HasValue ? UsbLinkInspector.ParseEndpointIntervalUs(Speed, BInterval.Value) : null; } }
        internal int? MaxPollingHz { get { int? period = PeriodUs; return period.HasValue ? (int?)Math.Max(1, 1000000 / period.Value) : null; } }
    }

    internal sealed class UsbLinkHealth {
        internal static readonly UsbLinkHealth Empty = new UsbLinkHealth();
        internal string Summary, Warning, Notice;
        internal bool Bottleneck { get { return !String.IsNullOrEmpty(Warning); } }
        internal bool HasData { get { return !String.IsNullOrEmpty(Summary); } }
    }

    internal static class UsbLinkInspector {
        // ---- Pure parsing and evaluation ----
        // High speed and faster count 125 us microframes as 2^(bInterval-1); low and full speed count 1 ms frames.
        internal static int? ParseEndpointIntervalUs(UsbLinkSpeed speed, int bInterval) {
            if (bInterval < 1) return null;
            if (speed == UsbLinkSpeed.Low || speed == UsbLinkSpeed.Full) return bInterval <= 255 ? (int?)(bInterval * 1000) : null;
            if (speed == UsbLinkSpeed.Unknown || bInterval > 16) return null;
            return 125 << (bInterval - 1);
        }

        internal const int ConnectionInfoHeader = 35, PipeInfoSize = 11, MaxPipes = 30;
        // USB_NODE_CONNECTION_INFORMATION_EX (byte packed): speed at 23, open pipe count at 27, status at 31, pipes from 35.
        internal static UsbLinkSnapshot ParseConnectionInfo(byte[] data, int length) {
            if (data == null || length < ConnectionInfoHeader || length > data.Length) return UsbLinkSnapshot.Empty;
            if (BitConverter.ToInt32(data, 31) != 1) return UsbLinkSnapshot.Empty;      // DeviceConnected
            var info = new UsbLinkSnapshot { Speed = SpeedFromByte(data[23]) };
            int pipes = Math.Max(0, Math.Min(MaxPipes, BitConverter.ToInt32(data, 27)));
            for (int i = 0; i < pipes; i++) {
                int at = ConnectionInfoHeader + i * PipeInfoSize;
                if (at + 7 > length) break;
                bool interruptIn = data[at] >= 7 && data[at + 1] == 5 && (data[at + 2] & 0x80) != 0 && (data[at + 3] & 3) == 3;
                int interval = data[at + 6];
                if (interruptIn && ParseEndpointIntervalUs(info.Speed, interval).HasValue && (!info.BInterval.HasValue || interval < info.BInterval.Value)) info.BInterval = interval;
            }
            return info;
        }
        static UsbLinkSpeed SpeedFromByte(byte value) {
            return value == 0 ? UsbLinkSpeed.Low : value == 1 ? UsbLinkSpeed.Full : value == 2 ? UsbLinkSpeed.High : value == 3 ? UsbLinkSpeed.Super : UsbLinkSpeed.Unknown;
        }
        // USB_NODE_CONNECTION_INFORMATION_EX_V2_FLAGS: bit 0 = running at SuperSpeed or higher, bit 2 = SuperSpeedPlus or higher.
        internal static UsbLinkSpeed RefineSpeed(UsbLinkSpeed speed, uint v2Flags) {
            return (v2Flags & 4) != 0 ? UsbLinkSpeed.SuperPlus : (v2Flags & 1) != 0 && speed != UsbLinkSpeed.SuperPlus ? UsbLinkSpeed.Super : speed;
        }
        // Instance ids from the device's parent upwards. Null when the chain does not end at a root hub.
        internal static int? CountExternalHubs(IEnumerable<string> parentInstanceIds) {
            if (parentInstanceIds == null) return null;
            int hubs = 0;
            foreach (string id in parentInstanceIds) {
                if (id == null) return null;
                if (id.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase)) return hubs;
                if (!id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)) return null;
                hubs++;
            }
            return null;
        }
        // Same id as the engine and the activity listener: a hash, so no serial number leaves this class.
        internal static string PhysicalIdFor(string usbInstanceId) {
            using (var sha = SHA256.Create())
                return "device-" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes("pnp:" + usbInstanceId.ToLowerInvariant()))).Replace("-", "").ToLowerInvariant().Substring(0, 24);
        }
        internal static string SpeedText(UsbLinkSpeed speed) {
            switch (speed) {
                case UsbLinkSpeed.Low: return Localization.T("controls.usb.speed_low", "USB 低速 (1.5 Mbps)");
                case UsbLinkSpeed.Full: return Localization.T("controls.usb.speed_full", "USB 全速 (12 Mbps)");
                case UsbLinkSpeed.High: return Localization.T("controls.usb.speed_high", "USB 2.0 高速 (480 Mbps)");
                case UsbLinkSpeed.Super: return Localization.T("controls.usb.speed_super", "USB 3.0 超高速 (5 Gbps)");
                case UsbLinkSpeed.SuperPlus: return Localization.T("controls.usb.speed_super_plus", "USB 3.1 及以上 (10 Gbps+)");
                default: return null;
            }
        }
        internal static UsbLinkHealth EvaluateLinkHealth(UsbLinkSnapshot info, int? configuredPollingHz, bool isWirelessReceiver) {
            if (info == null || !info.HasData) return UsbLinkHealth.Empty;
            int? maxHz = info.MaxPollingHz;
            bool slowPort = info.Speed == UsbLinkSpeed.Low || info.Speed == UsbLinkSpeed.Full;
            var parts = new List<string> { SpeedText(info.Speed) };
            if (info.HubDepth.HasValue) parts.Add(info.HubDepth.Value == 0
                ? Localization.T("controls.usb.direct", "主板直连")
                : Localization.Format("controls.usb.hubs", "经过 {0} 级分线器", info.HubDepth.Value));
            if (maxHz.HasValue) parts.Add(Localization.Format("controls.usb.max_hz", "支持 {0} Hz", maxHz.Value));
            var health = new UsbLinkHealth { Summary = String.Join(" · ", parts.ToArray()) };
            if (configuredPollingHz >= 2000) {
                if (slowPort) health.Warning = Localization.T("controls.usb.warn_full_speed", "当前插在全速接口/分线器（硬件上限 1000 Hz），建议改插主板高速口");
                // The port is fast here; the device itself asks for a slower interval, so moving it would not help.
                else if (maxHz <= 1000) health.Warning = Localization.Format("controls.usb.warn_interval", "当前连接最高只支持 {0} Hz，更高的回报率不会生效", maxHz.Value);
            }
            if (isWirelessReceiver && info.HubDepth >= 1)
                health.Notice = Localization.Format("controls.usb.notice_hub", "2.4G 接收器经过 {0} 级分线器，若偶发断连建议用延长座直插主板", info.HubDepth.Value);
            return health;
        }

        // ---- Windows access ----
        // Blocking; call from a worker thread. Every failure means "no information", never a dialog.
        internal static UsbLinkSnapshot Inspect(string physicalId) {
            if (!GenericBatteryWorker.IsValidDeviceId(physicalId)) return UsbLinkSnapshot.Empty;
            try { return InspectCore(physicalId); }
            catch (Win32Exception ex) { SafeDiagnostic.Transition("usb_link", "inspect:" + ex.GetType().Name); }
            catch (IOException ex) { SafeDiagnostic.Transition("usb_link", "inspect:" + ex.GetType().Name); }
            catch (UnauthorizedAccessException ex) { SafeDiagnostic.Transition("usb_link", "inspect:" + ex.GetType().Name); }
            catch (EntryPointNotFoundException ex) { SafeDiagnostic.Transition("usb_link", "inspect:" + ex.GetType().Name); }
            return UsbLinkSnapshot.Empty;
        }
        static UsbLinkSnapshot InspectCore(string physicalId) {
            uint node = 0; bool found = false;
            foreach (string id in PresentUsbDevices()) {
                if (id.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) >= 0 || PhysicalIdFor(id) != physicalId) continue;
                found = CM_Locate_DevNodeW(out node, id, 0) == 0;
                break;
            }
            uint hub, port;
            if (!found || CM_Get_Parent(out hub, node, 0) != 0 || !TryPort(node, out port)) return UsbLinkSnapshot.Empty;
            string hubPath = HubInterface(InstanceId(hub));
            if (hubPath == null) return UsbLinkSnapshot.Empty;
            using (var handle = CreateFileW(hubPath, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
                if (handle.IsInvalid) return UsbLinkSnapshot.Empty;
                var data = new byte[ConnectionInfoHeader + PipeInfoSize * MaxPipes];
                BitConverter.GetBytes(port).CopyTo(data, 0);
                int length;
                if (!DeviceIoControl(handle, IoctlConnectionInfoEx, data, data.Length, data, data.Length, out length, IntPtr.Zero)) return UsbLinkSnapshot.Empty;
                var info = ParseConnectionInfo(data, length);
                if (!info.HasData) return info;
                var v2 = new byte[16];                                   // index, length, protocols (USB 1.1/2.0/3.0), flags
                BitConverter.GetBytes(port).CopyTo(v2, 0); BitConverter.GetBytes(16).CopyTo(v2, 4); BitConverter.GetBytes(7).CopyTo(v2, 8);
                if (DeviceIoControl(handle, IoctlConnectionInfoExV2, v2, v2.Length, v2, v2.Length, out length, IntPtr.Zero) && length >= 16)
                    info.Speed = RefineSpeed(info.Speed, BitConverter.ToUInt32(v2, 12));
                var connector = new byte[18];                            // index, size, properties, companion index/port/name
                BitConverter.GetBytes(port).CopyTo(connector, 0);
                if (DeviceIoControl(handle, IoctlPortConnector, connector, connector.Length, connector, connector.Length, out length, IntPtr.Zero) && length >= 12)
                    info.TypeCPort = (BitConverter.ToUInt32(connector, 8) & 8) != 0;
                info.HubDepth = CountExternalHubs(Parents(node));
                info.Description = BusDescription(node);
                return info;
            }
        }
        static List<string> Parents(uint node) {
            var ids = new List<string>(); uint parent;
            for (int i = 0; i < 12 && CM_Get_Parent(out parent, node, 0) == 0; i++) {
                string id = InstanceId(parent); ids.Add(id); node = parent;
                if (id == null || id.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase)) break;
            }
            return ids;
        }
        static string InstanceId(uint node) {
            var text = new StringBuilder(512);
            return CM_Get_Device_IDW(node, text, (uint)text.Capacity, 0) == 0 ? text.ToString() : null;
        }
        static bool TryPort(uint node, out uint port) {
            var data = new byte[4]; uint type, size = 4; port = 0;
            if (CM_Get_DevNode_Registry_PropertyW(node, 0x1D, out type, data, ref size, 0) != 0 || size != 4) return false;   // CM_DRP_ADDRESS
            port = BitConverter.ToUInt32(data, 0);
            return port >= 1 && port <= 255;
        }
        static string BusDescription(uint node) {
            var key = new DevPropKey { Category = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), Id = 4 };
            var data = new byte[512]; uint type, size = (uint)data.Length;
            if (CM_Get_DevNode_PropertyW(node, ref key, out type, data, ref size, 0) != 0 || type != 0x12 || size < 2 || size > data.Length) return null;
            return Encoding.Unicode.GetString(data, 0, (int)size).TrimEnd('\0');
        }
        static string[] PresentUsbDevices() {
            uint length;
            if (CM_Get_Device_ID_List_SizeW(out length, "USB", 0x101) != 0 || length < 2 || length > 4 * 1024 * 1024) return new string[0];
            var buffer = new char[length];
            return CM_Get_Device_ID_ListW("USB", buffer, length, 0x101) == 0 ? SplitList(buffer) : new string[0];
        }
        static string HubInterface(string hubInstance) {
            var hubClass = new Guid("f18a0e88-c30c-11d0-8815-00a0c906bed8"); uint length;
            if (hubInstance == null || CM_Get_Device_Interface_List_SizeW(out length, ref hubClass, hubInstance, 0) != 0 || length < 2 || length > 65536) return null;
            var buffer = new char[length];
            if (CM_Get_Device_Interface_ListW(ref hubClass, hubInstance, buffer, length, 0) != 0) return null;
            var paths = SplitList(buffer);
            return paths.Length == 0 ? null : paths[0];
        }
        static string[] SplitList(char[] buffer) { return new string(buffer).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries); }

        const uint IoctlConnectionInfoEx = 0x220448, IoctlConnectionInfoExV2 = 0x22045C, IoctlPortConnector = 0x220458;
        [StructLayout(LayoutKind.Sequential)] struct DevPropKey { internal Guid Category; internal uint Id; }
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint length, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint CM_Locate_DevNodeW(out uint node, string instance, uint flags);
        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint CM_Get_Device_IDW(uint node, StringBuilder buffer, uint length, uint flags);
        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint CM_Get_DevNode_Registry_PropertyW(uint node, uint property, out uint type, [Out] byte[] buffer, ref uint length, uint flags);
        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint CM_Get_DevNode_PropertyW(uint node, ref DevPropKey key, out uint type, [Out] byte[] buffer, ref uint length, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid interfaceClass, string instance, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint CM_Get_Device_Interface_ListW(ref Guid interfaceClass, string instance, [Out] char[] buffer, uint length, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputLength, [Out] byte[] output, int outputLength, out int returned, IntPtr overlapped);
    }
}
