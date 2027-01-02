using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using AtkBattery;
using AtkBatteryTray;

static class NativeEventBusTests {
    static int checks;
    static int failures;

    static void Check(bool condition, string message) {
        if (!condition) throw new Exception(message);
        checks++;
    }

    static void Run(string name, Action test) {
        try {
            test();
            Console.WriteLine("PASS " + name);
        } catch (Exception ex) {
            failures++;
            Console.Error.WriteLine("FAIL " + name + ": " + ex.Message);
        }
    }

    static void CoalescerSeparatesVolumeFromTopology() {
        var c = new NativeEventCoalescer(120);
        c.ObserveEvent(NativeDeviceEventKind.AudioVolumeOrProperty, 1000);
        bool wireless, audio;
        long observed;
        Check(c.TryDispatch(1000, out wireless, out audio, out observed), "volume event dispatches immediately");
        Check(!wireless && audio, "volume event must NOT trigger wireless HID poll");
        Check(observed == 1000, "observed timestamp preserved");

        // Burst 20 mixed hotplug + audio topology events inside 120ms window
        for (int i = 0; i < 20; i++) {
            var kind = (i % 3 == 0)
                ? NativeDeviceEventKind.AudioEndpointTopology
                : (i % 2 == 0 ? NativeDeviceEventKind.BluetoothHotplug : NativeDeviceEventKind.HidOrUsbHotplug);
            c.ObserveEvent(kind, 2000 + i * 5);
        }
        Check(!c.TryDispatch(2150, out wireless, out audio, out observed), "held within 120ms debounce window");
        Check(c.TryDispatch(2220, out wireless, out audio, out observed), "dispatched once debounce elapses");
        Check(wireless && audio, "topology burst triggers both wireless and audio refresh");
        Check(observed == 2000, "earliest burst timestamp preserved");
        var snap = c.Snapshot();
        Check(snap.TopologyEvents == 20, "topology counter == 20");
        Check(snap.VolumeEvents == 1, "volume counter == 1");
        Check(snap.CoalescedCount == 19, "19 events coalesced into 1 dispatch");
    }

    static void ClockRollbackAndP95Latency() {
        var c = new NativeEventCoalescer(120);
        c.ObserveEvent(NativeDeviceEventKind.HidOrUsbHotplug, 5000);
        bool wireless, audio;
        long observed;
        Check(!c.TryDispatch(4000, out wireless, out audio, out observed), "clock rollback resets deadline safely");
        Check(!c.TryDispatch(4050, out wireless, out audio, out observed), "debounce restarts after rollback");
        Check(c.TryDispatch(4120, out wireless, out audio, out observed), "dispatches 120ms after rollback anchor");

        for (int i = 1; i <= 20; i++) {
            c.RecordUiApplied(1000, 1000 + i * 10);
        }
        var snap = c.Snapshot();
        Check(snap.SampleCount == 20, "sample count == 20");
        Check(snap.LastLatencyMs == 200, "last latency == 200ms");
        Check(snap.P95LatencyMs == 190, "p95 latency == 190ms (got " + snap.P95LatencyMs + ")");
    }

    static void LiveCmRegisterNotificationLifecycleAndHandles() {
        int baselineHandles = 0;
        int finalHandles = 0;
        for (int round = 0; round < 10; round++) {
            using (var bus = new NativeDeviceEventBus(delegate { })) {
                Check(bus.CmNotifyReady, "CM_Register_Notification must succeed on Windows 10/11");
                Check(bus.RegisteredCount == 6, "all 6 device interface GUIDs registered (got " + bus.RegisteredCount + ")");
                bus.Dispose();
                bus.Dispose();
            }
            if (round == 2) {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                using (var proc = Process.GetCurrentProcess()) baselineHandles = proc.HandleCount;
            }
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        using (var proc = Process.GetCurrentProcess()) finalHandles = proc.HandleCount;
        Check(finalHandles <= baselineHandles + 16, "no handle leak across 10 register/unregister cycles (" + baselineHandles + " -> " + finalHandles + ")");
    }

    static void EndToEndCoalescedLatencyBudget() {
        var c = new NativeEventCoalescer(20);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 200; i++) {
            long t0 = sw.ElapsedMilliseconds;
            c.ObserveEvent(NativeDeviceEventKind.AudioEndpointTopology, t0);
            bool w, a;
            long obs;
            while (!c.TryDispatch(sw.ElapsedMilliseconds, out w, out a, out obs)) {
                Thread.Sleep(2);
            }
            Check(w && a, "topology dispatch triggers wireless+audio");
            c.RecordUiApplied(obs, sw.ElapsedMilliseconds);
        }
        var snap = c.Snapshot();
        Check(snap.P95LatencyMs <= 800, "P95 event-to-UI latency must stay <= 800ms (got " + snap.P95LatencyMs + "ms)");
        Console.WriteLine("  event latency P95=" + snap.P95LatencyMs + "ms, last=" + snap.LastLatencyMs + "ms");
    }

    static void AudioListenTopologyNullAndDispatch() {
        bool nullRejected = false;
        try {
            AudioControl.ListenTopology(null);
        } catch (ArgumentNullException) {
            nullRejected = true;
        }
        Check(nullRejected, "AudioControl.ListenTopology rejects null callback");

        var listenerType = typeof(AudioControl).GetNestedType("NotificationListener", BindingFlags.NonPublic);
        Check(listenerType != null, "NotificationListener type exists");
        var listener = (AudioControl.NotificationListener)FormatterServices.GetUninitializedObject(listenerType);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var seen = new List<bool>();
        using (var firstDone = new ManualResetEvent(false))
        using (var secondDone = new ManualResetEvent(false)) {
            listenerType.GetField("gate", flags).SetValue(listener, new object());
            listenerType.GetField("volumes", flags).SetValue(listener, new List<object>());
            listenerType.GetField("propertyThrottle", flags).SetValue(listener, new AudioControl.PropertyChangeThrottle(0));
            listenerType.GetField("changedTopology", flags).SetValue(listener, new Action<bool>(delegate(bool rebind) {
                lock (seen) {
                    seen.Add(rebind);
                    if (seen.Count == 1) firstDone.Set();
                    else if (seen.Count == 2) secondDone.Set();
                }
            }));
            var signal = listenerType.GetMethod("Signal", flags);
            signal.Invoke(listener, new object[] { true });
            Check(firstDone.WaitOne(3000), "Signal(true) delivers topology flag");
            signal.Invoke(listener, new object[] { false });
            Check(secondDone.WaitOne(3000), "Signal(false) delivers non-topology flag");
            lock (seen) {
                Check(seen.Count == 2 && seen[0] && !seen[1], "ListenTopology preserves rebind flag ordering");
            }
            listener.Dispose();
            signal.Invoke(listener, new object[] { true });
            Thread.Sleep(50);
            lock (seen) {
                Check(seen.Count == 2, "Disposed NotificationListener suppresses further topology callbacks");
            }
        }
    }

    static int Main() {
        Run("coalescer separates volume from topology", CoalescerSeparatesVolumeFromTopology);
        Run("clock rollback and P95 latency", ClockRollbackAndP95Latency);
        Run("live CM_Register_Notification lifecycle and handles", LiveCmRegisterNotificationLifecycleAndHandles);
        Run("end-to-end coalesced latency budget (<=800ms)", EndToEndCoalescedLatencyBudget);
        Run("AudioControl.ListenTopology null guard and dispatch", AudioListenTopologyNullAndDispatch);
        Console.WriteLine(checks + " checks, " + failures + " failed");
        return failures == 0 ? 0 : 1;
    }
}
