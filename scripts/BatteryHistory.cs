using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace AtkBattery {
    [DataContract]
    public sealed class BatteryHistoryPoint {
        [DataMember(Name="t", Order=1)] public long TimestampMs;
        [DataMember(Name="c", Order=2)] public int Percent;
        [DataMember(Name="ch", Order=3, EmitDefaultValue=false)] public bool Charging;
    }

    [DataContract]
    sealed class BatteryHistoryDocument {
        [DataMember(Name="schema", Order=1)] public int Schema = 1;
        [DataMember(Name="devices", Order=2)] public Dictionary<string, List<BatteryHistoryPoint>> Devices = new Dictionary<string, List<BatteryHistoryPoint>>(StringComparer.Ordinal);
    }

    public sealed class BatteryEstimateSummary {
        public double? DrainRatePerHour;
        public double? EstimatedHoursLeft;
        public DateTime? LastChargedUtc;
        public int SampleCount;
    }

    // Local 7-day battery history ring buffer and discharge-rate estimator.
    // Records only on percentage change, charging-state change, or a 20-minute heartbeat
    // to keep disk I/O tiny while preserving accurate time-weighted discharge rates.
    public sealed class BatteryHistoryStore {
        public const long RetentionMs = 7L * 24 * 3600 * 1000;
        public const long HeartbeatMs = 20L * 60 * 1000;
        public const long FutureSkewToleranceMs = 10L * 60 * 1000;
        public const int MaxPointsPerDevice = 1000;
        public const int MaxDevices = 64;
        public const int MaxFileBytes = 4 * 1024 * 1024;
        static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        readonly object gate = new object();
        readonly Dictionary<string, List<BatteryHistoryPoint>> series = new Dictionary<string, List<BatteryHistoryPoint>>(StringComparer.Ordinal);
        bool dirty;

        public static long ToUnixMs(DateTime utc) {
            DateTime norm = utc.Kind == DateTimeKind.Utc ? utc : utc.ToUniversalTime();
            return (long)(norm - UnixEpoch).TotalMilliseconds;
        }

        public static DateTime FromUnixMs(long ms) {
            return UnixEpoch.AddMilliseconds(ms);
        }

        public bool Record(string deviceKey, int percent, bool charging, DateTime nowUtc) {
            if (String.IsNullOrWhiteSpace(deviceKey)) return false;
            percent = Math.Max(0, Math.Min(100, percent));
            long nowMs = ToUnixMs(nowUtc);
            lock (gate) {
                List<BatteryHistoryPoint> list;
                if (!series.TryGetValue(deviceKey, out list)) {
                    if (series.Count >= MaxDevices) EvictOldestDeviceLocked();
                    list = new List<BatteryHistoryPoint>();
                    series[deviceKey] = list;
                }
                if (list.Count > 0) {
                    var last = list[list.Count - 1];
                    if (nowMs < last.TimestampMs) return false;
                    bool same = last.Percent == percent && last.Charging == charging;
                    if (same && nowMs - last.TimestampMs < HeartbeatMs) return false;
                }
                list.Add(new BatteryHistoryPoint { TimestampMs = nowMs, Percent = percent, Charging = charging });
                PruneListLocked(list, nowMs);
                dirty = true;
                return true;
            }
        }

        public List<BatteryHistoryPoint> Snapshot(string deviceKey, long windowMs, DateTime nowUtc) {
            var result = new List<BatteryHistoryPoint>();
            if (String.IsNullOrWhiteSpace(deviceKey)) return result;
            long cutoff = windowMs > 0 ? ToUnixMs(nowUtc) - windowMs : 0;
            lock (gate) {
                List<BatteryHistoryPoint> list;
                if (!series.TryGetValue(deviceKey, out list) || list.Count == 0) return result;
                for (int i = 0; i < list.Count; i++) {
                    var pt = list[i];
                    if (pt == null || pt.TimestampMs < cutoff) continue;
                    result.Add(new BatteryHistoryPoint { TimestampMs = pt.TimestampMs, Percent = pt.Percent, Charging = pt.Charging });
                }
            }
            return result;
        }

        public List<BatteryHistoryPoint> SnapshotAll(string deviceKey) {
            return Snapshot(deviceKey, 0, DateTime.UtcNow);
        }

        public void Clear() {
            lock (gate) {
                series.Clear();
                dirty = true;
            }
        }

        public bool ConsumeDirty() {
            lock (gate) {
                if (!dirty) return false;
                dirty = false;
                return true;
            }
        }

        public string EncodeJson() {
            var doc = new BatteryHistoryDocument();
            lock (gate) {
                foreach (var pair in series) {
                    if (pair.Value == null || pair.Value.Count == 0) continue;
                    var copy = new List<BatteryHistoryPoint>(pair.Value.Count);
                    for (int i = 0; i < pair.Value.Count; i++) {
                        var pt = pair.Value[i];
                        if (pt != null) copy.Add(new BatteryHistoryPoint { TimestampMs = pt.TimestampMs, Percent = pt.Percent, Charging = pt.Charging });
                    }
                    if (copy.Count > 0) doc.Devices[pair.Key] = copy;
                }
            }
            var serializer = new DataContractJsonSerializer(typeof(BatteryHistoryDocument),
                new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
            using (var ms = new MemoryStream()) {
                serializer.WriteObject(ms, doc);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public void LoadJson(string json, DateTime nowUtc) {
            if (String.IsNullOrWhiteSpace(json) || json.Length > MaxFileBytes) return;
            try {
                var serializer = new DataContractJsonSerializer(typeof(BatteryHistoryDocument),
                    new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                using (var ms = new MemoryStream(bytes, false)) {
                    var doc = serializer.ReadObject(ms) as BatteryHistoryDocument;
                    if (doc == null || doc.Devices == null) return;
                    long nowMs = ToUnixMs(nowUtc);
                    long maxFutureMs = nowMs + FutureSkewToleranceMs;
                    lock (gate) {
                        series.Clear();
                        int count = 0;
                        foreach (var pair in doc.Devices) {
                            if (count >= MaxDevices) break;
                            if (String.IsNullOrWhiteSpace(pair.Key) || pair.Value == null) continue;
                            var clean = new List<BatteryHistoryPoint>();
                            for (int i = 0; i < pair.Value.Count; i++) {
                                var pt = pair.Value[i];
                                if (pt == null || pt.TimestampMs <= 0) continue;
                                if (nowMs - pt.TimestampMs > RetentionMs || pt.TimestampMs > maxFutureMs) continue;
                                clean.Add(new BatteryHistoryPoint {
                                    TimestampMs = pt.TimestampMs,
                                    Percent = Math.Max(0, Math.Min(100, pt.Percent)),
                                    Charging = pt.Charging
                                });
                            }
                            if (clean.Count == 0) continue;
                            clean.Sort(delegate(BatteryHistoryPoint a, BatteryHistoryPoint b) { return a.TimestampMs.CompareTo(b.TimestampMs); });
                            PruneListLocked(clean, nowMs);
                            series[pair.Key] = clean;
                            count++;
                        }
                        dirty = false;
                    }
                }
            } catch (Exception) {
                // Corrupt or incompatible history never blocks app startup.
            }
        }

        public void LoadFile(string path, DateTime nowUtc) {
            if (String.IsNullOrEmpty(path) || !File.Exists(path)) return;
            try {
                var info = new FileInfo(path);
                if (info.Length > MaxFileBytes) return;
                LoadJson(File.ReadAllText(path, Encoding.UTF8), nowUtc);
            } catch (Exception) { }
        }

        void PruneListLocked(List<BatteryHistoryPoint> list, long nowMs) {
            long minMs = nowMs - RetentionMs;
            int drop = 0;
            while (drop < list.Count && list[drop].TimestampMs < minMs) drop++;
            if (drop > 0) list.RemoveRange(0, drop);
            if (list.Count > MaxPointsPerDevice) {
                list.RemoveRange(0, list.Count - MaxPointsPerDevice);
            }
        }

        void EvictOldestDeviceLocked() {
            string oldestKey = null;
            long oldestTs = Int64.MaxValue;
            foreach (var pair in series) {
                long lastTs = pair.Value != null && pair.Value.Count > 0 ? pair.Value[pair.Value.Count - 1].TimestampMs : 0;
                if (lastTs < oldestTs) { oldestTs = lastTs; oldestKey = pair.Key; }
            }
            if (oldestKey != null) series.Remove(oldestKey);
        }
    }

    public static class BatteryEstimator {
        // Small upward jitter without a charging flag (e.g. 10%-step devices flipping 45->55->45)
        // cancels preceding drops; jumps above this threshold indicate an unflagged charge.
        public const int StepWobbleThreshold = 15;
        public const double MaxIntervalHours = 72.0;
        public const double MaxEstimatedHours = 90.0 * 24.0;

        public static double? DrainRatePerHour(IList<BatteryHistoryPoint> history) {
            if (history == null || history.Count < 2) return null;
            double totalDrop = 0;
            double totalHours = 0;
            for (int i = 1; i < history.Count; i++) {
                var a = history[i - 1];
                var b = history[i];
                if (a == null || b == null) continue;
                if (a.Charging || b.Charging) continue;
                int drop = a.Percent - b.Percent;
                double hours = (b.TimestampMs - a.TimestampMs) / 3600000.0;
                if (drop < -StepWobbleThreshold || hours <= 0 || hours > MaxIntervalHours) continue;
                totalDrop += drop;
                totalHours += hours;
            }
            if (totalDrop < 2.0 || totalHours < 0.25) return null;
            return totalDrop / totalHours;
        }

        public static DateTime? LastChargedUtc(IList<BatteryHistoryPoint> history) {
            if (history == null || history.Count == 0) return null;
            for (int i = history.Count - 1; i >= 0; i--) {
                var pt = history[i];
                if (pt == null) continue;
                if (pt.Charging) return BatteryHistoryStore.FromUnixMs(pt.TimestampMs);
                if (i > 0 && history[i - 1] != null && pt.Percent - history[i - 1].Percent > StepWobbleThreshold) {
                    return BatteryHistoryStore.FromUnixMs(pt.TimestampMs);
                }
            }
            return null;
        }

        public static BatteryEstimateSummary Summarize(IList<BatteryHistoryPoint> history, int? currentPercent, bool charging) {
            var summary = new BatteryEstimateSummary {
                SampleCount = history == null ? 0 : history.Count,
                LastChargedUtc = LastChargedUtc(history)
            };
            double? rate = DrainRatePerHour(history);
            summary.DrainRatePerHour = rate;
            if (!charging && currentPercent.HasValue && rate.HasValue && rate.Value > 0.001) {
                double hours = currentPercent.Value / rate.Value;
                if (!Double.IsNaN(hours) && !Double.IsInfinity(hours) && hours > 0 && hours <= MaxEstimatedHours) summary.EstimatedHoursLeft = hours;
            }
            return summary;
        }

        public static string FormatDurationRemaining(double hours) {
            if (Double.IsNaN(hours) || Double.IsInfinity(hours) || hours <= 0) return null;
            int totalMinutes = Math.Max(1, (int)Math.Round(hours * 60.0));
            if (totalMinutes < 60) return "约剩 " + totalMinutes + " 分钟";
            int totalHours = totalMinutes / 60;
            int remMinutes = totalMinutes % 60;
            if (totalHours < 24) {
                return remMinutes >= 10 ? String.Format("约剩 {0} 小时 {1} 分", totalHours, remMinutes) : String.Format("约剩 {0} 小时", totalHours);
            }
            int days = totalHours / 24;
            int remHours = totalHours % 24;
            return remHours > 0 ? String.Format("约剩 {0} 天 {1} 小时", days, remHours) : String.Format("约剩 {0} 天", days);
        }

        public static string FormatShortRemaining(double hours) {
            if (Double.IsNaN(hours) || Double.IsInfinity(hours) || hours <= 0) return null;
            int totalMinutes = Math.Max(1, (int)Math.Round(hours * 60.0));
            if (totalMinutes < 60) return "约剩" + totalMinutes + "分";
            int totalHours = totalMinutes / 60;
            if (totalHours < 24) return "约剩" + totalHours + "h";
            int days = totalHours / 24;
            int remHours = totalHours % 24;
            return remHours > 0 ? String.Format("约剩{0}天{1}h", days, remHours) : String.Format("约剩{0}天", days);
        }

        public static string AppendTooltipEta(string tooltip, string shortEta) {
            if (String.IsNullOrEmpty(tooltip) || String.IsNullOrEmpty(shortEta)) return tooltip;
            string suffix = " · " + shortEta;
            if (tooltip.Length + suffix.Length > 63) return tooltip;
            return tooltip + suffix;
        }

        public static string FormatTimeAgo(DateTime utc, DateTime nowUtc) {
            if (utc == DateTime.MinValue) return null;
            DateTime norm = utc.Kind == DateTimeKind.Utc ? utc : utc.ToUniversalTime();
            DateTime now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
            TimeSpan span = now - norm;
            if (span.TotalSeconds < 60) return "刚刚";
            if (span.TotalMinutes < 60) return (int)Math.Floor(span.TotalMinutes) + " 分钟前";
            if (span.TotalHours < 24) return (int)Math.Floor(span.TotalHours) + " 小时前";
            return (int)Math.Floor(span.TotalDays) + " 天前";
        }

        public static string FormatDrainRate(double? ratePerHour) {
            if (!ratePerHour.HasValue || ratePerHour.Value <= 0) return "样本积累中";
            if (ratePerHour.Value < 0.1) return "<0.1%/时";
            return ratePerHour.Value.ToString("0.0", CultureInfo.InvariantCulture) + "%/时";
        }
    }

    public enum ChargeAlertKind { None, StartedCharging, FullyCharged }

    // Transition-only notifier for charging-start and full-charge (100%) events.
    // Seeds initial state silently on first observation so startup never spams notifications.
    public sealed class ChargeStateNotifier {
        sealed class TrackedState {
            internal bool Charging;
            internal bool FullNotified;
        }

        readonly Dictionary<string, TrackedState> tracked = new Dictionary<string, TrackedState>(StringComparer.Ordinal);

        public ChargeAlertKind Observe(string deviceKey, bool fresh, int? percent, bool charging, bool allowed, bool notifyCharging, bool notifyFull) {
            if (String.IsNullOrWhiteSpace(deviceKey)) return ChargeAlertKind.None;
            if (!fresh || !percent.HasValue) {
                tracked.Remove(deviceKey);
                return ChargeAlertKind.None;
            }
            TrackedState state;
            if (!tracked.TryGetValue(deviceKey, out state)) {
                tracked[deviceKey] = new TrackedState {
                    Charging = charging,
                    FullNotified = charging && percent.Value >= 100
                };
                return ChargeAlertKind.None;
            }
            bool wasCharging = state.Charging;
            state.Charging = charging;
            if (!charging) {
                state.FullNotified = false;
                return ChargeAlertKind.None;
            }
            if (percent.Value >= 100 && !state.FullNotified) {
                state.FullNotified = true;
                if (allowed && notifyFull) return ChargeAlertKind.FullyCharged;
                return ChargeAlertKind.None;
            }
            if (percent.Value <= 95) state.FullNotified = false;
            if (!wasCharging && charging && allowed && notifyCharging) {
                return ChargeAlertKind.StartedCharging;
            }
            return ChargeAlertKind.None;
        }

        public void Reset() {
            tracked.Clear();
        }
    }

    // Session-only temporary notification mute tracker (1 hour or until exit).
    public sealed class NotificationMuteTracker {
        readonly object gate = new object();
        readonly Dictionary<string, DateTime> mutedUntilUtc = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        public void Mute(string deviceKey, TimeSpan? duration, DateTime nowUtc) {
            if (String.IsNullOrWhiteSpace(deviceKey)) return;
            DateTime norm = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
            DateTime until = duration.HasValue ? norm.Add(duration.Value) : DateTime.MaxValue;
            lock (gate) mutedUntilUtc[deviceKey] = until;
        }

        public void Unmute(string deviceKey) {
            if (String.IsNullOrWhiteSpace(deviceKey)) return;
            lock (gate) mutedUntilUtc.Remove(deviceKey);
        }

        public bool IsMuted(string deviceKey, DateTime nowUtc) {
            if (String.IsNullOrWhiteSpace(deviceKey)) return false;
            DateTime norm = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
            lock (gate) {
                DateTime until;
                if (!mutedUntilUtc.TryGetValue(deviceKey, out until)) return false;
                if (until != DateTime.MaxValue && norm >= until) {
                    mutedUntilUtc.Remove(deviceKey);
                    return false;
                }
                return true;
            }
        }

        public string StatusLabel(string deviceKey, DateTime nowUtc) {
            if (String.IsNullOrWhiteSpace(deviceKey)) return null;
            DateTime norm = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
            lock (gate) {
                DateTime until;
                if (!mutedUntilUtc.TryGetValue(deviceKey, out until)) return null;
                if (until == DateTime.MaxValue) return "本次会话已静音";
                if (norm >= until) { mutedUntilUtc.Remove(deviceKey); return null; }
                int mins = Math.Max(1, (int)Math.Ceiling((until - norm).TotalMinutes));
                return "静音中（剩 " + mins + " 分钟）";
            }
        }

        public string Signature(DateTime nowUtc) {
            var sb = new StringBuilder();
            DateTime norm = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
            lock (gate) {
                foreach (var pair in mutedUntilUtc) {
                    if (pair.Value == DateTime.MaxValue || norm < pair.Value) {
                        sb.Append(pair.Key).Append(':').Append(pair.Value == DateTime.MaxValue ? "S" : "T").Append(';');
                    }
                }
            }
            return sb.ToString();
        }
    }
}
