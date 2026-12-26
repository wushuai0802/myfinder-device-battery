using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using AtkBattery;

namespace AtkBatteryTray {
    // 系统全局实时网速与物理磁盘读取速率只读采样器（无 ETW、无驱动、无提权）。
    // 默认关闭；仅在对应开关开启时按需初始化计数器，开关关闭后立即停表释放资源（0% 空闲 CPU）。
    internal static class SystemMonitorSampler {
        static readonly object Gate = new object();
        static readonly object SampleGate = new object();
        static Timer timer;
        static bool started;
        static bool wantNet;
        static bool wantDisk;
        static bool netInitialized;
        static bool diskInitialized;
        internal const int InitRetrySeconds = 30;
        static DateTime netRetryUtc = DateTime.MinValue, diskRetryUtc = DateTime.MinValue;
        static int sampling;
        static List<PerformanceCounter> netRxCounters;
        static List<PerformanceCounter> netTxCounters;
        static List<PerformanceCounter> diskReadCounters;
        static double netDownBytesPerSecond;
        static double netUpBytesPerSecond;
        static double diskReadBytesPerSecond;
        static bool netAvailable;
        static bool diskAvailable;

        internal static bool IsRunning {
            get { lock (Gate) { return started; } }
        }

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
                if (!wantNet && !wantDisk) {
                    wantNet = true;
                    wantDisk = true;
                }
                StartTimerLocked();
            }
        }

        internal static void SetEnabled(bool needNet, bool needDisk) {
            if (!needNet && !needDisk) {
                Shutdown();
                return;
            }
            bool releaseNet = false;
            bool releaseDisk = false;
            lock (Gate) {
                if (!needNet && (netInitialized || netRxCounters != null || netTxCounters != null || netAvailable)) {
                    releaseNet = true;
                }
                if (!needDisk && (diskInitialized || diskReadCounters != null || diskAvailable)) {
                    releaseDisk = true;
                }
                wantNet = needNet;
                wantDisk = needDisk;
                if (releaseNet) {
                    netDownBytesPerSecond = 0;
                    netUpBytesPerSecond = 0;
                    netAvailable = false;
                }
                if (releaseDisk) {
                    diskReadBytesPerSecond = 0;
                    diskAvailable = false;
                }
            }
            if (releaseNet || releaseDisk) {
                lock (SampleGate) {
                    lock (Gate) {
                        if (releaseNet && !wantNet) {
                            DisposeCounters(netRxCounters);
                            DisposeCounters(netTxCounters);
                            netRxCounters = null;
                            netTxCounters = null;
                            netInitialized = false; netRetryUtc = DateTime.MinValue;
                        }
                        if (releaseDisk && !wantDisk) {
                            DisposeCounters(diskReadCounters);
                            diskReadCounters = null;
                            diskInitialized = false; diskRetryUtc = DateTime.MinValue;
                        }
                    }
                }
            }
            lock (Gate) {
                if (wantNet || wantDisk) StartTimerLocked();
            }
        }

        static void StartTimerLocked() {
            if (started) return;
            started = true;
            try {
                timer = new Timer(OnTick, null, 250, 900);
            } catch (Exception ex) {
                started = false;
                timer = null;
                SafeDiagnostic.Transition("system_monitor", "timer_start:" + ex.GetType().Name);
            }
        }

        internal static void Shutdown() {
            Timer toDispose = null;
            lock (Gate) {
                started = false;
                wantNet = false;
                wantDisk = false;
                toDispose = timer;
                timer = null;
                netDownBytesPerSecond = 0;
                netUpBytesPerSecond = 0;
                diskReadBytesPerSecond = 0;
                netAvailable = false;
                diskAvailable = false;
            }
            if (toDispose != null) {
                try { toDispose.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("system_monitor", "timer_dispose:" + ex.GetType().Name); }
            }
            lock (SampleGate) {
                List<PerformanceCounter> rx;
                List<PerformanceCounter> tx;
                List<PerformanceCounter> disk;
                lock (Gate) {
                    rx = netRxCounters;
                    tx = netTxCounters;
                    disk = diskReadCounters;
                    netRxCounters = null;
                    netTxCounters = null;
                    diskReadCounters = null;
                    netInitialized = false; netRetryUtc = DateTime.MinValue;
                    diskInitialized = false; diskRetryUtc = DateTime.MinValue;
                }
                DisposeCounters(rx);
                DisposeCounters(tx);
                DisposeCounters(disk);
            }
        }

        static void DisposeCounters(List<PerformanceCounter> counters) {
            if (counters == null) return;
            for (int i = 0; i < counters.Count; i++) {
                try {
                    if (counters[i] != null) counters[i].Dispose();
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("system_monitor", "counter_dispose:" + ex.GetType().Name);
                }
            }
        }

        static void OnTick(object state) {
            if (Interlocked.CompareExchange(ref sampling, 1, 0) != 0) return;
            try {
                lock (SampleGate) {
                    Sample();
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("system_monitor", "tick:" + ex.GetType().Name);
            } finally {
                Interlocked.Exchange(ref sampling, 0);
            }
        }

        static void Sample() {
            bool doNet;
            bool doDisk;
            bool needInitNet = false;
            bool needInitDisk = false;
            lock (Gate) {
                if (!started) return;
                doNet = wantNet;
                doDisk = wantDisk;
                DateTime now = DateTime.UtcNow;
                needInitNet = doNet && !netInitialized && InitDue(netRetryUtc, now);
                needInitDisk = doDisk && !diskInitialized && InitDue(diskRetryUtc, now);
            }

            // Only a successful open counts as initialized; a failed one is tried again after a pause.
            if (needInitNet) {
                bool ready = InitializeNetwork();
                lock (Gate) {
                    netInitialized = ready;
                    netRetryUtc = ready || !started || !wantNet ? DateTime.MinValue : DateTime.UtcNow.AddSeconds(InitRetrySeconds);
                }
            }
            if (needInitDisk) {
                bool ready = InitializeDisk();
                lock (Gate) {
                    diskInitialized = ready;
                    diskRetryUtc = ready || !started || !wantDisk ? DateTime.MinValue : DateTime.UtcNow.AddSeconds(InitRetrySeconds);
                }
            }

            List<PerformanceCounter> rx = null;
            List<PerformanceCounter> tx = null;
            List<PerformanceCounter> disk = null;
            lock (Gate) {
                if (!started) return;
                if (wantNet) {
                    rx = netRxCounters;
                    tx = netTxCounters;
                }
                if (wantDisk) {
                    disk = diskReadCounters;
                }
            }

            if (rx != null && tx != null && rx.Count > 0 && rx.Count == tx.Count) {
                double down = 0, up = 0;
                bool ok = true;
                for (int i = 0; i < rx.Count; i++) {
                    try {
                        double v = rx[i].NextValue();
                        if (!Double.IsNaN(v) && !Double.IsInfinity(v) && v > 0) down += v;
                    } catch (Exception ex) {
                        ok = false;
                        SafeDiagnostic.Transition("system_monitor", "net_rx_read:" + ex.GetType().Name);
                    }
                    try {
                        double v = tx[i].NextValue();
                        if (!Double.IsNaN(v) && !Double.IsInfinity(v) && v > 0) up += v;
                    } catch (Exception ex) {
                        ok = false;
                        SafeDiagnostic.Transition("system_monitor", "net_tx_read:" + ex.GetType().Name);
                    }
                }
                lock (Gate) {
                    if (started && wantNet) {
                        if (ok) {
                            netDownBytesPerSecond = down;
                            netUpBytesPerSecond = up;
                            netAvailable = true;
                        } else {
                            netAvailable = false;
                        }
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
                    } catch (Exception ex) {
                        ok = false;
                        SafeDiagnostic.Transition("system_monitor", "disk_read:" + ex.GetType().Name);
                    }
                }
                lock (Gate) {
                    if (started && wantDisk) {
                        if (ok) {
                            diskReadBytesPerSecond = read;
                            diskAvailable = true;
                        } else {
                            diskAvailable = false;
                        }
                    }
                }
            }
        }

        // A clock set back must not postpone the retry for longer than one interval.
        internal static bool InitDue(DateTime retryUtc, DateTime nowUtc) {
            return nowUtc >= retryUtc || (retryUtc - nowUtc).TotalSeconds > InitRetrySeconds;
        }

        // A counter that cannot be primed is disposed here; the caller owns what is returned.
        static PerformanceCounter OpenCounter(string category, string counter, string instance) {
            var created = new PerformanceCounter(category, counter, instance, true);
            bool primed = false;
            try {
                created.NextValue();
                primed = true;
                return created;
            } finally {
                if (!primed) created.Dispose();
            }
        }

        static bool InitializeNetwork() {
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
                    PerformanceCounter rxCounter = null, txCounter = null;
                    try {
                        rxCounter = OpenCounter("Network Interface", "Bytes Received/sec", name);
                        txCounter = OpenCounter("Network Interface", "Bytes Sent/sec", name);
                        rx.Add(rxCounter);
                        rxCounter = null;
                        tx.Add(txCounter);
                        txCounter = null;
                    } catch (Exception ex) {
                        SafeDiagnostic.Transition("system_monitor", "net_instance_open:" + ex.GetType().Name);
                    } finally {
                        if (rxCounter != null) rxCounter.Dispose();
                        if (txCounter != null) txCounter.Dispose();
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("system_monitor", "net_category_open:" + ex.GetType().Name);
                DisposeCounters(rx);
                DisposeCounters(tx);
                rx.Clear();
                tx.Clear();
            }
            bool adopt = false;
            lock (Gate) {
                if (started && wantNet && rx.Count > 0) {
                    netRxCounters = rx;
                    netTxCounters = tx;
                    adopt = true;
                } else {
                    netAvailable = false;
                }
            }
            if (!adopt) {
                DisposeCounters(rx);
                DisposeCounters(tx);
            }
            return adopt;
        }

        static bool InitializeDisk() {
            List<PerformanceCounter> list = new List<PerformanceCounter>();
            try {
                string[] names = new PerformanceCounterCategory("PhysicalDisk").GetInstanceNames();
                bool hasTotal = false;
                for (int i = 0; i < names.Length; i++) {
                    if (String.Equals(names[i], "_Total", StringComparison.OrdinalIgnoreCase)) { hasTotal = true; break; }
                }
                if (hasTotal) {
                    try {
                        list.Add(OpenCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total"));
                    } catch (Exception ex) {
                        SafeDiagnostic.Transition("system_monitor", "disk_total_open:" + ex.GetType().Name);
                    }
                }
                if (list.Count == 0) {
                    for (int i = 0; i < names.Length; i++) {
                        string name = names[i];
                        if (String.IsNullOrEmpty(name) || String.Equals(name, "_Total", StringComparison.OrdinalIgnoreCase)) continue;
                        try {
                            list.Add(OpenCounter("PhysicalDisk", "Disk Read Bytes/sec", name));
                        } catch (Exception ex) {
                            SafeDiagnostic.Transition("system_monitor", "disk_instance_open:" + ex.GetType().Name);
                        }
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("system_monitor", "disk_category_open:" + ex.GetType().Name);
                DisposeCounters(list);
                list.Clear();
            }
            bool adopt = false;
            lock (Gate) {
                if (started && wantDisk && list.Count > 0) {
                    diskReadCounters = list;
                    adopt = true;
                } else {
                    diskAvailable = false;
                }
            }
            if (!adopt) {
                DisposeCounters(list);
            }
            return adopt;
        }

        // 紧凑人类可读速率：0K/s、512K/s、12.3M/s、1.2G/s。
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

        // 窄版去掉 "/s" 后缀。
        internal static string FormatRateShort(double bytesPerSecond) {
            string rate = FormatRate(bytesPerSecond);
            return rate.EndsWith("/s", StringComparison.Ordinal) ? rate.Substring(0, rate.Length - 2) : rate;
        }
    }
}
