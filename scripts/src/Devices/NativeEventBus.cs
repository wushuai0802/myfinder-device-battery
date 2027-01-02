using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using AtkBattery;

namespace AtkBatteryTray {
    internal enum NativeDeviceEventKind {
        HidOrUsbHotplug,
        BluetoothHotplug,
        AudioEndpointTopology,
        AudioVolumeOrProperty,
        PowerResume
    }

    internal struct NativeEventBusSnapshot {
        internal long TopologyEvents;
        internal long VolumeEvents;
        internal long CoalescedCount;
        internal int SampleCount;
        internal long LastLatencyMs;
        internal long P95LatencyMs;
    }

    // 纯确定性原生事件合流与 P95 延迟统计器：严格隔离音频音量变化与设备拓扑上下线。
    internal sealed class NativeEventCoalescer {
        internal const int FastTopologyDebounceMs = 120;
        const int SampleCapacity = 64;

        readonly object gate = new object();
        readonly int debounceMs;
        readonly long[] samples = new long[SampleCapacity];
        int sampleCount;
        int sampleCursor;
        long lastLatencyMs;
        long topologyEvents;
        long volumeEvents;
        long coalescedCount;
        bool pendingWireless;
        bool pendingAudio;
        long lastTopologyMs = long.MinValue;
        long earliestPendingMs = long.MinValue;

        internal NativeEventCoalescer(int debounceMs = FastTopologyDebounceMs) {
            this.debounceMs = Math.Max(20, debounceMs);
        }

        internal int DebounceMs { get { return debounceMs; } }

        internal void ObserveEvent(NativeDeviceEventKind kind, long nowMs) {
            lock (gate) {
                if (kind == NativeDeviceEventKind.AudioVolumeOrProperty) {
                    volumeEvents++;
                    pendingAudio = true;
                    if (earliestPendingMs == long.MinValue || nowMs < earliestPendingMs) earliestPendingMs = nowMs;
                    return;
                }
                topologyEvents++;
                if (pendingWireless) coalescedCount++;
                pendingWireless = true;
                pendingAudio = true;
                lastTopologyMs = nowMs;
                if (earliestPendingMs == long.MinValue || nowMs < earliestPendingMs) earliestPendingMs = nowMs;
            }
        }

        internal bool TryDispatch(long nowMs, out bool triggerWireless, out bool triggerAudio, out long observedMs) {
            triggerWireless = false;
            triggerAudio = false;
            observedMs = long.MinValue;
            lock (gate) {
                if (!pendingWireless && !pendingAudio) return false;
                if (pendingWireless) {
                    if (lastTopologyMs != long.MinValue && nowMs < lastTopologyMs) {
                        lastTopologyMs = nowMs;
                        return false;
                    }
                    if (lastTopologyMs != long.MinValue && (nowMs - lastTopologyMs) < debounceMs) {
                        return false;
                    }
                    triggerWireless = true;
                    triggerAudio = true;
                } else {
                    triggerAudio = true;
                }
                observedMs = earliestPendingMs;
                pendingWireless = false;
                pendingAudio = false;
                lastTopologyMs = long.MinValue;
                earliestPendingMs = long.MinValue;
                return true;
            }
        }

        internal void RecordUiApplied(long observedMs, long appliedMs) {
            if (observedMs == long.MinValue) return;
            long delta = appliedMs >= observedMs ? (appliedMs - observedMs) : 0;
            if (delta > 600000) return;
            lock (gate) {
                lastLatencyMs = delta;
                samples[sampleCursor] = delta;
                sampleCursor = (sampleCursor + 1) % SampleCapacity;
                if (sampleCount < SampleCapacity) sampleCount++;
            }
        }

        internal void Reset() {
            lock (gate) {
                pendingWireless = false;
                pendingAudio = false;
                lastTopologyMs = long.MinValue;
                earliestPendingMs = long.MinValue;
            }
        }

        internal NativeEventBusSnapshot Snapshot() {
            lock (gate) {
                long p95 = 0;
                if (sampleCount > 0) {
                    var copy = new long[sampleCount];
                    Array.Copy(samples, copy, sampleCount);
                    Array.Sort(copy);
                    int idx = (int)Math.Ceiling(sampleCount * 0.95) - 1;
                    if (idx < 0) idx = 0;
                    if (idx >= sampleCount) idx = sampleCount - 1;
                    p95 = copy[idx];
                }
                return new NativeEventBusSnapshot {
                    TopologyEvents = topologyEvents,
                    VolumeEvents = volumeEvents,
                    CoalescedCount = coalescedCount,
                    SampleCount = sampleCount,
                    LastLatencyMs = lastLatencyMs,
                    P95LatencyMs = p95
                };
            }
        }
    }

    // 基于 cfgmgr32 CM_Register_Notification 的低延迟设备接口上下线监听器（非轮询、零全局钩子）。
    internal sealed class NativeDeviceEventBus : IDisposable {
        const uint CR_SUCCESS = 0;
        const uint CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE = 0;
        const uint CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL = 0;
        const uint CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL = 1;

        static readonly Guid[] InterfaceGuids = {
            new Guid("4D1E55B2-F16F-11CF-88CB-001111000030"), // GUID_DEVINTERFACE_HID
            new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED"), // GUID_DEVINTERFACE_USB_DEVICE
            new Guid("0850302A-B344-4FDA-9BE9-90576B8D46F0"), // GUID_BTHPORT_DEVICE_INTERFACE
            new Guid("00F40965-E89D-4487-9890-87C3ABB211F4"), // GUID_DEVINTERFACE_BLUETOOTH_DEVICE
            new Guid("781AEE18-7733-4CE4-ADD0-91F41C67B592"), // GUID_BLUETOOTHLE_DEVICE_INTERFACE
            new Guid("6994AD04-93EF-11D0-A3CC-00A0C9223196")  // KSCATEGORY_AUDIO
        };
        static readonly NativeDeviceEventKind[] InterfaceKinds = {
            NativeDeviceEventKind.HidOrUsbHotplug,
            NativeDeviceEventKind.HidOrUsbHotplug,
            NativeDeviceEventKind.BluetoothHotplug,
            NativeDeviceEventKind.BluetoothHotplug,
            NativeDeviceEventKind.BluetoothHotplug,
            NativeDeviceEventKind.AudioEndpointTopology
        };

        // Windows SDK cfgmgr32.h CM_NOTIFY_FILTER x64/x86 精确布局（总长 416 字节，ClassGuid 偏移 16）。
        [StructLayout(LayoutKind.Sequential)]
        struct CM_NOTIFY_FILTER {
            internal uint cbSize;
            internal uint Flags;
            internal uint FilterType;
            internal uint Reserved;
            internal Guid ClassGuid;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 384)]
            internal byte[] UnionPadding;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate uint CmNotifyCallback(IntPtr hNotify, IntPtr context, uint action, IntPtr eventData, uint eventDataSize);

        [DllImport("cfgmgr32.dll", SetLastError = false)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint CM_Register_Notification(ref CM_NOTIFY_FILTER pFilter, IntPtr pContext, CmNotifyCallback pCallback, out IntPtr pNotifyContext);

        [DllImport("cfgmgr32.dll", SetLastError = false)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint CM_Unregister_Notification(IntPtr notifyContext);

        readonly Action<NativeDeviceEventKind> onEvent;
        readonly CmNotifyCallback callbackDelegate;
        readonly List<IntPtr> handles = new List<IntPtr>();
        readonly object gate = new object();
        int disposed;

        internal bool CmNotifyReady { get; private set; }
        internal int RegisteredCount { get { lock (gate) { return handles.Count; } } }

        internal NativeDeviceEventBus(Action<NativeDeviceEventKind> onEvent) {
            if (onEvent == null) throw new ArgumentNullException("onEvent");
            this.onEvent = onEvent;
            // 持有委托实例引用，防止 GC 在原生回调仍注册期间回收。
            callbackDelegate = HandleNotification;
            RegisterAll();
        }

        void RegisterAll() {
            int filterSize = Marshal.SizeOf(typeof(CM_NOTIFY_FILTER));
            for (int i = 0; i < InterfaceGuids.Length; i++) {
                var filter = new CM_NOTIFY_FILTER {
                    cbSize = unchecked((uint)filterSize),
                    Flags = 0,
                    FilterType = CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE,
                    Reserved = 0,
                    ClassGuid = InterfaceGuids[i],
                    UnionPadding = new byte[384]
                };
                IntPtr notifyHandle;
                try {
                    uint cr = CM_Register_Notification(ref filter, (IntPtr)(i + 1), callbackDelegate, out notifyHandle);
                    if (cr == CR_SUCCESS && notifyHandle != IntPtr.Zero) {
                        lock (gate) {
                            if (Interlocked.CompareExchange(ref disposed, 0, 0) == 0) {
                                handles.Add(notifyHandle);
                                notifyHandle = IntPtr.Zero;
                            }
                        }
                        if (notifyHandle != IntPtr.Zero) {
                            CM_Unregister_Notification(notifyHandle);
                        }
                    } else {
                        SafeDiagnostic.Transition("native_event_bus", "cm_reg_fail_" + i + "_" + cr);
                    }
                } catch (DllNotFoundException) {
                    SafeDiagnostic.Transition("native_event_bus", "cfgmgr32_missing");
                    break;
                } catch (EntryPointNotFoundException) {
                    SafeDiagnostic.Transition("native_event_bus", "cm_notify_unavailable");
                    break;
                }
            }
            lock (gate) {
                CmNotifyReady = handles.Count > 0;
            }
        }

        // 回调内严禁加 dispose 锁或同步调 UI 线程，避免 CM_Unregister_Notification 死锁。
        uint HandleNotification(IntPtr hNotify, IntPtr context, uint action, IntPtr eventData, uint eventDataSize) {
            if (Interlocked.CompareExchange(ref disposed, 0, 0) != 0) return 0;
            if (action != CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL && action != CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL) {
                return 0;
            }
            int idx = context.ToInt32() - 1;
            NativeDeviceEventKind kind = (idx >= 0 && idx < InterfaceKinds.Length)
                ? InterfaceKinds[idx]
                : NativeDeviceEventKind.HidOrUsbHotplug;
            try {
                onEvent(kind);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("native_event_bus", "callback:" + ex.GetType().Name);
            }
            return 0;
        }

        internal static long MonotonicMs() {
            return Stopwatch.GetTimestamp() / Math.Max(1L, Stopwatch.Frequency / 1000L);
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            IntPtr[] toClose;
            lock (gate) {
                CmNotifyReady = false;
                toClose = handles.ToArray();
                handles.Clear();
            }
            for (int i = 0; i < toClose.Length; i++) {
                IntPtr h = toClose[i];
                if (h == IntPtr.Zero) continue;
                try {
                    CM_Unregister_Notification(h);
                } catch (DllNotFoundException) {
                    SafeDiagnostic.Transition("native_event_bus", "cfgmgr32_missing_dispose");
                    break;
                } catch (EntryPointNotFoundException) {
                    SafeDiagnostic.Transition("native_event_bus", "cm_notify_unavailable_dispose");
                    break;
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("native_event_bus", "unregister:" + ex.GetType().Name);
                }
            }
        }
    }
}
