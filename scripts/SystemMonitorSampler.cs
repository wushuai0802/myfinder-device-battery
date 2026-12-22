using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace AtkBatteryTray {
    // Samples system-wide network throughput and physical disk read throughput once per second.
    // Uses Windows performance counters only (no ETW, no drivers, no elevation):
    //   Network Interface / Bytes Received/sec + Bytes Sent/sec summed over physical adapters
    //   PhysicalDisk / Disk Read Bytes/sec (_Total, or every disk instance when _Total is absent)
    // Counters are opened lazily on first use so the app pays nothing unless the user enables
    // the network/disk readout. A single background timer keeps the hot path to one sample per second.
    internal static class SystemMonitorSampler {
        static readonly object Gate = new object();
        static Timer timer;
        static bool started;
        static bool netInitialized;
        static bool diskInitialized;
        static List<PerformanceCounter> netRxCounters;
        static List<PerformanceCounter> netTxCounters;
        static List<PerformanceCounter> diskReadCounters;
        static double netDownBytesPerSecond;
        static double netUpBytesPerSecond;
        static double diskReadBytesPerSecond;
        static bool netAvailable;
        static bool diskAvailable;

        internal static double NetworkDownBytesPerSecond {
            get { lock (Gate) { return netDownBytesPerSecond; } }
        }

        internal static double NetworkUpBytesPerSecond {
            get { lock (Gate) { return netUpBytesPerSecond; } }
        }

        internal static double DiskReadBytesPerSecond {
            get { lock (Gate) { return diskReadBytesPerSecond; } }
        }

        internal static bool NetworkAvailable {
            get { lock (Gate) { return netAvailable; } }
        }

        internal static bool DiskAvailable {
            get { lock (Gate) { return diskAvailable; } }
        }

        internal static void EnsureStarted() {
            lock (Gate) {
                if (started) return;
                started = true;
                try {
                    timer = new Timer(OnTick, null, 250, 900);
                } catch (Exception) {
                    started = false;
                    timer = null;
                }
            }
        }

        internal static void Shutdown() {
            lock (Gate) {
                started = false;
                if (timer != null) {
                    try { timer.Dispose(); } catch (Exception ex) { AtkBattery.SafeDiagnostic.Transition("system_monitor", "timer_dispose:" + ex.GetType().Name); }
                    timer = null;
                }
                DisposeCounters(netRxCounters);
                DisposeCounters(netTxCounters);
                DisposeCounters(diskReadCounters);
                netRxCounters = null;
                netTxCounters = null;
                diskReadCounters = null;
                netInitialized = false;
                diskInitialized = false;
                netDownBytesPerSecond = 0;
                netUpBytesPerSecond = 0;
                diskReadBytesPerSecond = 0;
                netAvailable = false;
                diskAvailable = false;
            }
        }

        static void DisposeCounters(List<PerformanceCounter> counters) {
            if (counters == null) return;
            for (int i = 0; i < counters.Count; i++) {
                try { if (counters[i] != null) counters[i].Dispose(); } catch (Exception ex) { AtkBattery.SafeDiagnostic.Transition("system_monitor", "counter_dispose:" + ex.GetType().Name); }
            }
        }

        static void OnTick(object state) {
            try {
                Sample();
            } catch (Exception) {
                // Keep the 1Hz ticker alive; a transient counter/PDH failure should never kill sampling.
            }
        }

        static void Sample() {
            List<PerformanceCounter> rx = null;
            List<PerformanceCounter> tx = null;
            List<PerformanceCounter> disk = null;
            lock (Gate) {
                if (!netInitialized) {
                    netInitialized = true;
                    InitializeNetwork();
                }
                if (!diskInitialized) {
                    diskInitialized = true;
                    InitializeDisk();
                }
                rx = netRxCounters;
                tx = netTxCounters;
                disk = diskReadCounters;
            }

            if (rx != null && tx != null && rx.Count > 0 && rx.Count == tx.Count) {
                double down = 0, up = 0;
                bool ok = true;
                for (int i = 0; i < rx.Count; i++) {
                    try {
                        double v = rx[i].NextValue();
                        if (!Double.IsNaN(v) && !Double.IsInfinity(v) && v > 0) down += v;
                    } catch (Exception) { ok = false; }
                    try {
                        double v = tx[i].NextValue();
                        if (!Double.IsNaN(v) && !Double.IsInfinity(v) && v > 0) up += v;
                    } catch (Exception) { ok = false; }
                }
                lock (Gate) {
                    if (ok) {
                        netDownBytesPerSecond = down;
                        netUpBytesPerSecond = up;
                        netAvailable = true;
                    } else {
                        netAvailable = false;
                    }
                }
            }

            if (disk != null && disk.Count > 0) {
                double read = 0;
                bool ok = true;
                for (int i = 0; i < disk.Count; i++) {
                    try {
                        double v = disk[i].NextValue();
                        if (!Double.IsNaN(v) && !Double.IsInfinity(v) && v > 0) read += v;
                    } catch (Exception) { ok = false; }
                }
                lock (Gate) {
                    if (ok) {
                        diskReadBytesPerSecond = read;
                        diskAvailable = true;
                    } else {
                        diskAvailable = false;
                    }
                }
            }
        }

        static void InitializeNetwork() {
            List<PerformanceCounter> rx = new List<PerformanceCounter>();
            List<PerformanceCounter> tx = new List<PerformanceCounter>();
            try {
                PerformanceCounterCategory category = new PerformanceCounterCategory("Network Interface");
                string[] names = category.GetInstanceNames();
                for (int i = 0; i < names.Length; i++) {
                    string name = names[i];
                    if (String.IsNullOrEmpty(name)) continue;
                    if (name.IndexOf("Loopback", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (name.IndexOf("isatap", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (name.IndexOf("Teredo", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    try {
                        PerformanceCounter rxCounter = new PerformanceCounter("Network Interface", "Bytes Received/sec", name, true);
                        PerformanceCounter txCounter = new PerformanceCounter("Network Interface", "Bytes Sent/sec", name, true);
                        rxCounter.NextValue();
                        txCounter.NextValue();
                        rx.Add(rxCounter);
                        tx.Add(txCounter);
                    } catch (Exception) {
                        // Skip adapters whose counters are unavailable (e.g. disconnected/TAP devices).
                    }
                }
            } catch (Exception) {
                DisposeCounters(rx);
                DisposeCounters(tx);
                rx.Clear();
                tx.Clear();
            }
            lock (Gate) {
                if (rx.Count > 0) {
                    netRxCounters = rx;
                    netTxCounters = tx;
                } else {
                    DisposeCounters(rx);
                    DisposeCounters(tx);
                    netAvailable = false;
                }
            }
        }

        static void InitializeDisk() {
            List<PerformanceCounter> list = new List<PerformanceCounter>();
            try {
                string[] names = new PerformanceCounterCategory("PhysicalDisk").GetInstanceNames();
                bool hasTotal = false;
                for (int i = 0; i < names.Length; i++) {
                    if (String.Equals(names[i], "_Total", StringComparison.OrdinalIgnoreCase)) { hasTotal = true; break; }
                }
                if (hasTotal) {
                    try {
                        PerformanceCounter total = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total", true);
                        total.NextValue();
                        list.Add(total);
                    } catch (Exception ex) {
                        AtkBattery.SafeDiagnostic.Transition("system_monitor", "disk_total_open:" + ex.GetType().Name);
                    }
                }
                if (list.Count == 0) {
                    for (int i = 0; i < names.Length; i++) {
                        string name = names[i];
                        if (String.IsNullOrEmpty(name) || String.Equals(name, "_Total", StringComparison.OrdinalIgnoreCase)) continue;
                        try {
                            PerformanceCounter counter = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", name, true);
                            counter.NextValue();
                            list.Add(counter);
                        } catch (Exception ex) {
                            AtkBattery.SafeDiagnostic.Transition("system_monitor", "disk_instance_open:" + ex.GetType().Name);
                        }
                    }
                }
            } catch (Exception) {
                DisposeCounters(list);
                list.Clear();
            }
            lock (Gate) {
                if (list.Count > 0) {
                    diskReadCounters = list;
                } else {
                    DisposeCounters(list);
                    diskAvailable = false;
                }
            }
        }

        // Compact human-readable throughput: 0K/s, 512.0K/s, 12.3M/s, 1.2G/s.
        internal static string FormatRate(double bytesPerSecond) {
            if (Double.IsNaN(bytesPerSecond) || Double.IsInfinity(bytesPerSecond) || bytesPerSecond < 0) return "--";
            double value = bytesPerSecond / 1024.0;
            string unit = "K";
            if (value >= 1024.0) { value /= 1024.0; unit = "M"; }
            if (value >= 1024.0) { value /= 1024.0; unit = "G"; }
            if (value < 0.005) return "0K/s";
            string number = value < 100.0 ? value.ToString("0.0", CultureInfo.InvariantCulture) : Math.Round(value).ToString("0", CultureInfo.InvariantCulture);
            return number + unit + "/s";
        }

        // Shorter variant without the "/s" suffix, used where horizontal space is minimal (ring_compact).
        internal static string FormatRateShort(double bytesPerSecond) {
            string rate = FormatRate(bytesPerSecond);
            return rate.EndsWith("/s", StringComparison.Ordinal) ? rate.Substring(0, rate.Length - 2) : rate;
        }
    }
}
