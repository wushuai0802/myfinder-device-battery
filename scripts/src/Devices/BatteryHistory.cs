using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Xml;
using AtkBattery;

namespace AtkBatteryTray {
    [DataContract]
    public sealed class BatteryHistoryPoint {
        [DataMember(Order = 0, Name = "t")] public long TimestampMs;
        [DataMember(Order = 1, Name = "c")] public int Percent;
        [DataMember(Order = 2, Name = "ch", EmitDefaultValue = false)] public bool Charging;
        [DataMember(Order = 3, Name = "ts", EmitDefaultValue = false)] public long TimestampSec;
        [DataMember(Order = 4, Name = "isSegmentStart", EmitDefaultValue = false)] public bool IsSegmentStart;

        public DateTime UtcTime {
            get { return BatteryHistoryStore.FromUnixMs(TimestampMs); }
        }

        public long EffectiveTimestampSec {
            get { return TimestampSec > 0 ? TimestampSec : (TimestampMs > 0 ? TimestampMs / 1000L : 0L); }
        }

        public BatteryHistoryPoint Clone() {
            return new BatteryHistoryPoint {
                TimestampMs = TimestampMs,
                TimestampSec = EffectiveTimestampSec,
                Percent = Percent,
                Charging = Charging,
                IsSegmentStart = IsSegmentStart
            };
        }
    }

    [DataContract]
    internal sealed class BatteryHistorySeries {
        [DataMember(Order = 0, Name = "id")] public string DeviceId;
        [DataMember(Order = 1, Name = "points")] public List<BatteryHistoryPoint> Points = new List<BatteryHistoryPoint>();
    }

    [DataContract]
    internal sealed class BatteryHistoryEnvelope {
        [DataMember(Order = 0, Name = "schema")] public int SchemaVersion = 1;
        [DataMember(Order = 1, Name = "devices")] public List<BatteryHistorySeries> Devices = new List<BatteryHistorySeries>();
    }

    public sealed class BatteryRuntimeSummary {
        public double? DrainPerHour;
        public double? DrainPerDay;
        public double? AverageActiveHoursPerDay;
        public double? EstimatedHoursLeft;
        public double? EstimatedDaysLeft;
        public string EffectiveMode;
        public bool UsedActiveFallback;
        public DateTime? LastChargedUtc;
        public int SampleCount;
        public bool IsCharging;
        public int? CurrentPercent;
    }

    public sealed class BatteryHistoryStore {
        internal const long MaxAgeMs = 7L * 24 * 60 * 60 * 1000;
        internal const long MinHeartbeatMs = 20L * 60 * 1000;
        internal const long SegmentBreakGapMs = 2L * 60 * 60 * 1000;
        internal const long SessionRestartGapMs = 15L * 60 * 1000;
        internal const long MaxClockRollbackToleranceMs = 5000L;
        internal const int MaxPointsPerDevice = 300;
        internal const int MaxDevices = 64;
        // Worst-case MaxDevices * MaxPointsPerDevice serialization (~1.3 MB) must always fit within MaxFileBytes.
        internal const int MaxFileBytes = 2 * 1024 * 1024;
        const long MinUnixMs = -62135596800000L;
        const long MaxUnixMs = 253402300799999L;
        const long MaxSafeTimestampSec = long.MaxValue / 1000L;
        static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);
        const uint FILE_NAME_NORMALIZED = 0x0;

        readonly object gate = new object();
        readonly Dictionary<string, List<BatteryHistoryPoint>> series = new Dictionary<string, List<BatteryHistoryPoint>>(StringComparer.Ordinal);
        readonly HashSet<string> pendingSessionStart = new HashSet<string>(StringComparer.Ordinal);
        int version;
        bool dirty;

        public int Version {
            get { return Interlocked.CompareExchange(ref version, 0, 0); }
        }

        public bool IsDirty {
            get { lock (gate) { return dirty; } }
        }

        public static long ToUnixMs(DateTime utc) {
            if (utc.Kind == DateTimeKind.Local) utc = utc.ToUniversalTime();
            return (long)Math.Round((utc - UnixEpoch).TotalMilliseconds);
        }

        public static DateTime FromUnixMs(long ms) {
            if (ms <= MinUnixMs) return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
            if (ms >= MaxUnixMs) return DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
            return UnixEpoch.AddMilliseconds(ms);
        }

        static bool HasUnsafeUnicode(string text) {
            for (int i = 0; i < text.Length; i++) {
                char c = text[i];
                if (Char.IsControl(c) || c == '\u2028' || c == '\u2029') return true;
                if (c == '\u061C' || c == '\u200E' || c == '\u200F' || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069')) return true;
                if (Char.IsHighSurrogate(c)) {
                    if (i + 1 >= text.Length || !Char.IsLowSurrogate(text[i + 1])) return true;
                    i++;
                } else if (Char.IsLowSurrogate(c)) {
                    return true;
                }
            }
            return false;
        }

        public static string NormalizeKey(string deviceId) {
            if (String.IsNullOrWhiteSpace(deviceId)) return null;
            string trimmed = deviceId.Trim();
            if (trimmed == "mouse") return "native:mouse";
            if (trimmed == "headset") return "native:headset";
            if (trimmed.Length > 64) return null;
            if (HasUnsafeUnicode(trimmed)) return null;
            return trimmed;
        }

        public bool Record(string deviceId, int percent, bool charging, DateTime utcNow) {
            return Record(deviceId, percent, charging, utcNow, false);
        }

        public bool Record(string deviceId, int percent, bool charging, DateTime utcNow, bool forceSegmentStart) {
            string key = NormalizeKey(deviceId);
            if (key == null || percent < 0 || percent > 100) return false;
            long nowMs = ToUnixMs(utcNow);
            if (nowMs <= 0) return false;

            lock (gate) {
                List<BatteryHistoryPoint> list;
                if (!series.TryGetValue(key, out list)) {
                    if (series.Count >= MaxDevices) EvictOldestSeriesLocked();
                    list = new List<BatteryHistoryPoint>();
                    series[key] = list;
                }
                bool isStart = forceSegmentStart || list.Count == 0;
                if (list.Count > 0) {
                    var last = list[list.Count - 1];
                    if (nowMs < last.TimestampMs - MaxClockRollbackToleranceMs) return false;
                    if (nowMs < last.TimestampMs) nowMs = last.TimestampMs;
                    long gapMs = nowMs - last.TimestampMs;
                    bool hadSessionRestart = pendingSessionStart.Contains(key);
                    if (gapMs > SegmentBreakGapMs || (hadSessionRestart && gapMs >= SessionRestartGapMs)) {
                        isStart = true;
                    }
                    if (!isStart && last.Percent == percent && last.Charging == charging && gapMs < MinHeartbeatMs) {
                        return false;
                    }
                    pendingSessionStart.Remove(key);
                } else {
                    pendingSessionStart.Remove(key);
                }
                list.Add(new BatteryHistoryPoint {
                    TimestampMs = nowMs,
                    TimestampSec = nowMs / 1000L,
                    Percent = percent,
                    Charging = charging,
                    IsSegmentStart = isStart
                });
                PruneSeriesLocked(list, nowMs);
                dirty = true;
                Interlocked.Increment(ref version);
                return true;
            }
        }

        public List<BatteryHistoryPoint> SnapshotMerged(string primaryId, string secondaryId, DateTime utcNow, int windowHours = 0) {
            var a = Snapshot(primaryId, utcNow, windowHours);
            if (String.IsNullOrWhiteSpace(secondaryId)) return a;
            var b = Snapshot(secondaryId, utcNow, windowHours);
            if (b.Count == 0) return a;
            if (a.Count == 0) return b;
            var tagged = new List<KeyValuePair<BatteryHistoryPoint, bool>>(a.Count + b.Count);
            for (int i = 0; i < a.Count; i++) tagged.Add(new KeyValuePair<BatteryHistoryPoint, bool>(a[i], true));
            for (int i = 0; i < b.Count; i++) tagged.Add(new KeyValuePair<BatteryHistoryPoint, bool>(b[i], false));
            tagged.Sort(delegate(KeyValuePair<BatteryHistoryPoint, bool> x, KeyValuePair<BatteryHistoryPoint, bool> y) {
                int cmp = x.Key.TimestampMs.CompareTo(y.Key.TimestampMs);
                if (cmp != 0) return cmp;
                // Prefer primary stream on equal timestamps.
                return y.Value.CompareTo(x.Value);
            });
            var merged = new List<BatteryHistoryPoint>(tagged.Count);
            bool lastWasPrimary = true;
            for (int i = 0; i < tagged.Count; i++) {
                var cur = tagged[i].Key;
                bool isPrimary = tagged[i].Value;
                if (merged.Count > 0) {
                    var prev = merged[merged.Count - 1];
                    long dt = cur.TimestampMs - prev.TimestampMs;
                    // Suppress dual-transport sawtooth jitter: if secondary arrives within 60s of primary (or identical reading within 30s), skip secondary.
                    if (!isPrimary && lastWasPrimary && dt < 60000L && Math.Abs(cur.Percent - prev.Percent) <= 2) continue;
                    if (dt < 30000L && prev.Percent == cur.Percent && prev.Charging == cur.Charging) continue;
                    bool segStart = dt > SegmentBreakGapMs || (cur.IsSegmentStart && dt > MinHeartbeatMs);
                    merged.Add(new BatteryHistoryPoint {
                        TimestampMs = cur.TimestampMs,
                        TimestampSec = cur.EffectiveTimestampSec,
                        Percent = cur.Percent,
                        Charging = cur.Charging,
                        IsSegmentStart = segStart
                    });
                    lastWasPrimary = isPrimary;
                } else {
                    var first = cur.Clone();
                    first.IsSegmentStart = true;
                    merged.Add(first);
                    lastWasPrimary = isPrimary;
                }
            }
            return merged;
        }

        public List<BatteryHistoryPoint> Snapshot(string deviceId, DateTime utcNow, int windowHours = 0) {
            string key = NormalizeKey(deviceId);
            var result = new List<BatteryHistoryPoint>();
            if (key == null) return result;
            long nowMs = ToUnixMs(utcNow);
            long minMs = windowHours > 0
                ? nowMs - (long)windowHours * 3600L * 1000L
                : nowMs - MaxAgeMs;

            lock (gate) {
                List<BatteryHistoryPoint> list;
                if (!series.TryGetValue(key, out list) || list.Count == 0) return result;
                for (int i = 0; i < list.Count; i++) {
                    var pt = list[i];
                    if (pt.TimestampMs >= minMs && pt.TimestampMs <= nowMs + 60000L) {
                        result.Add(pt.Clone());
                    }
                }
                if (windowHours > 0 && result.Count > 0) {
                    BatteryHistoryPoint anchor = null;
                    for (int i = list.Count - 1; i >= 0; i--) {
                        if (list[i].TimestampMs < minMs && list[i].TimestampMs >= nowMs - MaxAgeMs) {
                            anchor = list[i];
                            break;
                        }
                    }
                    if (anchor != null && (minMs - anchor.TimestampMs) <= 24L * 3600L * 1000L) {
                        result.Insert(0, anchor.Clone());
                    }
                }
            }
            return result;
        }

        public void Clear() {
            lock (gate) {
                series.Clear();
                pendingSessionStart.Clear();
                dirty = false;
                Interlocked.Increment(ref version);
            }
        }

        public void MarkSaved(int savedVersion) {
            lock (gate) {
                if (Interlocked.CompareExchange(ref version, 0, 0) == savedVersion) dirty = false;
            }
        }

        public string EncodeJson(DateTime utcNow) {
            long nowMs = ToUnixMs(utcNow);
            var env = new BatteryHistoryEnvelope { SchemaVersion = 1 };
            lock (gate) {
                var emptyKeys = new List<string>();
                foreach (var pair in series) {
                    PruneSeriesLocked(pair.Value, nowMs);
                    if (pair.Value.Count == 0) {
                        emptyKeys.Add(pair.Key);
                        continue;
                    }
                    var copy = new BatteryHistorySeries { DeviceId = pair.Key };
                    for (int i = 0; i < pair.Value.Count; i++) copy.Points.Add(pair.Value[i].Clone());
                    env.Devices.Add(copy);
                }
                for (int i = 0; i < emptyKeys.Count; i++) series.Remove(emptyKeys[i]);
            }
            using (var ms = new MemoryStream()) {
                var serializer = new DataContractJsonSerializer(typeof(BatteryHistoryEnvelope));
                serializer.WriteObject(ms, env);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        static bool IsUnsafeFilePath(string path) {
            if (String.IsNullOrWhiteSpace(path)) return true;
            foreach (char c in path) {
                if (Char.IsControl(c) || c == '\u2028' || c == '\u2029') return true;
                if (c == '\u061C' || c == '\u200E' || c == '\u200F' || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069')) return true;
            }
            string trimmed = path.Trim();
            if (trimmed.Length >= 2) {
                bool s0 = trimmed[0] == '\\' || trimmed[0] == '/';
                bool s1 = trimmed[1] == '\\' || trimmed[1] == '/';
                if (s0 && s1) return true;
            }
            return false;
        }

        static bool IsLocalNonNetworkDrive(string fullPath) {
            try {
                if (String.IsNullOrWhiteSpace(fullPath) || fullPath.StartsWith(@"\\", StringComparison.Ordinal)) return false;
                string root = Path.GetPathRoot(fullPath);
                if (String.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return false;
                var di = new DriveInfo(root);
                // Allow mapped network drives (DriveType.Network) when addressed via a drive letter;
                // only direct UNC paths (\\server\share) are blocked upfront.
                return di.DriveType != DriveType.NoRootDirectory;
            } catch (Exception) {
                return false;
            }
        }

        static bool IsOpenedHandleLocalNonNetwork(Microsoft.Win32.SafeHandles.SafeFileHandle handle) {
            if (handle == null || handle.IsInvalid) return false;
            try {
                var sb = new StringBuilder(512);
                uint len = GetFinalPathNameByHandle(handle, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
                if (len == 0) return true;
                if (len >= sb.Capacity) {
                    if (len > 4096) return true;
                    sb = new StringBuilder((int)len + 1);
                    len = GetFinalPathNameByHandle(handle, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
                    if (len == 0 || len >= sb.Capacity) return true;
                }
                string finalPath = sb.ToString(0, (int)len);
                // Mapped network drives resolve to \\?\UNC\... after opening; allow them once the
                // caller supplied an explicit drive-letter path.
                if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return true;
                if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal)) finalPath = finalPath.Substring(4);
                if (finalPath.StartsWith(@"\\", StringComparison.Ordinal)) return true;
                return IsLocalNonNetworkDrive(finalPath);
            } catch (Exception) {
                return true;
            }
        }

        public bool LoadFromFile(string path, DateTime utcNow) {
            if (IsUnsafeFilePath(path)) return false;
            try {
                string fullPath = Path.GetFullPath(path);
                if (IsUnsafeFilePath(fullPath) || !IsLocalNonNetworkDrive(fullPath)) return false;
                // Ancestor junctions are not rejected: users who moved AppData behind a junction
                // would otherwise lose their history, while the writer keeps overwriting it.
                if (!File.Exists(fullPath)) return false;
                FileAttributes attrs = File.GetAttributes(fullPath);
                if ((attrs & FileAttributes.Directory) != 0) return false;
                if ((attrs & FileAttributes.ReparsePoint) != 0 && !AdaptationEvidence.IsCloudPlaceholderReparsePoint(fullPath)) return false;
                var info = new FileInfo(fullPath);
                if (info.Length <= 0 || info.Length > MaxFileBytes) return false;
                byte[] data;
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var ms = new MemoryStream((int)Math.Min(info.Length, MaxFileBytes))) {
                    if (!IsOpenedHandleLocalNonNetwork(fs.SafeFileHandle)) return false;
                    var buf = new byte[8192];
                    int total = 0;
                    int read;
                    while ((read = fs.Read(buf, 0, Math.Min(buf.Length, MaxFileBytes + 1 - total))) > 0) {
                        total += read;
                        if (total > MaxFileBytes) return false;
                        ms.Write(buf, 0, read);
                    }
                    if (total == 0) return false;
                    data = ms.ToArray();
                }
                int offset = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
                string raw = Encoding.UTF8.GetString(data, offset, data.Length - offset);
                return LoadJson(raw, utcNow);
            } catch (IOException) {
                return false;
            } catch (UnauthorizedAccessException) {
                return false;
            } catch (ArgumentException) {
                return false;
            } catch (NotSupportedException) {
                return false;
            } catch (System.Security.SecurityException) {
                return false;
            }
        }

        public bool LoadJson(string json, DateTime utcNow) {
            if (String.IsNullOrWhiteSpace(json) || json.Length > MaxFileBytes) return false;
            if (Encoding.UTF8.GetByteCount(json) > MaxFileBytes) return false;
            long nowMs = ToUnixMs(utcNow);
            BatteryHistoryEnvelope env;
            try {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                using (var ms = new MemoryStream(bytes, false)) {
                    var serializer = new DataContractJsonSerializer(typeof(BatteryHistoryEnvelope));
                    env = serializer.ReadObject(ms) as BatteryHistoryEnvelope;
                }
            } catch (SerializationException) {
                return false;
            } catch (XmlException) {
                return false;
            } catch (ArgumentException) {
                return false;
            }
            if (env == null || env.SchemaVersion != 1 || env.Devices == null) return false;

            lock (gate) {
                series.Clear();
                pendingSessionStart.Clear();
                for (int d = 0; d < env.Devices.Count && series.Count < MaxDevices; d++) {
                    var item = env.Devices[d];
                    if (item == null || item.Points == null) continue;
                    string key = NormalizeKey(item.DeviceId);
                    if (key == null) continue;
                    var clean = new List<BatteryHistoryPoint>();
                    long lastTs = 0;
                    long maxAllowedMs = nowMs > long.MaxValue - 60000L ? long.MaxValue : nowMs + 60000L;
                    for (int i = 0; i < item.Points.Count; i++) {
                        var pt = item.Points[i];
                        if (pt == null || pt.Percent < 0 || pt.Percent > 100) continue;
                        long tsMs = pt.TimestampMs > 0
                            ? pt.TimestampMs
                            : (pt.TimestampSec > 0 && pt.TimestampSec <= MaxSafeTimestampSec ? pt.TimestampSec * 1000L : 0L);
                        if (tsMs <= 0 || tsMs > maxAllowedMs) continue;
                        if (tsMs < nowMs - MaxAgeMs) continue;
                        if (tsMs < lastTs) continue;
                        bool segStart = pt.IsSegmentStart || clean.Count == 0 || (lastTs > 0 && (tsMs - lastTs) > SegmentBreakGapMs);
                        lastTs = tsMs;
                        clean.Add(new BatteryHistoryPoint {
                            TimestampMs = tsMs,
                            TimestampSec = tsMs / 1000L,
                            Percent = pt.Percent,
                            Charging = pt.Charging,
                            IsSegmentStart = segStart
                        });
                    }
                    PruneSeriesLocked(clean, nowMs);
                    if (clean.Count > 0) {
                        series[key] = clean;
                        pendingSessionStart.Add(key);
                    }
                }
                dirty = false;
                Interlocked.Increment(ref version);
            }
            return true;
        }

        static void PruneSeriesLocked(List<BatteryHistoryPoint> list, long nowMs) {
            long cutoff = nowMs - MaxAgeMs;
            int drop = 0;
            while (drop < list.Count && list[drop].TimestampMs < cutoff) drop++;
            if (drop > 0) list.RemoveRange(0, drop);
            if (list.Count > MaxPointsPerDevice) {
                list.RemoveRange(0, list.Count - MaxPointsPerDevice);
            }
        }

        void EvictOldestSeriesLocked() {
            string oldestKey = null;
            long oldestTs = long.MaxValue;
            foreach (var pair in series) {
                long ts = pair.Value.Count > 0 ? pair.Value[pair.Value.Count - 1].TimestampMs : 0;
                if (ts < oldestTs) {
                    oldestTs = ts;
                    oldestKey = pair.Key;
                }
            }
            if (oldestKey != null) series.Remove(oldestKey);
        }
    }

    public static class BatteryEstimate {
        // Tolerates up to +15% upward bounce on coarse 10%-step sensors while splitting genuine unnoticed charges.
        // Contract C: requires >= 30 minutes of discharge and >= 2% net drop, so a first-day estimate appears early.
        // Upward jitter while not charging (80->79->80->79) is netted out instead of being counted twice.
        public const string ModeDaily = "daily";
        public const string ModeActive = "active";
        // Neutral wording: the report measures runtime and drain, not cell health.
        public const string ReportTitle = "电池续航与耗电统计";
        public const int WobbleTolerance = 15;
        public const double MaxGapHours = 72.0;
        public const double MinDropPercent = 2.0;
        public const double MinDurationHours = 0.5;
        public const double MinDailySpanHours = 20.0;
        public const double MaxOvernightChargeCreditHours = 12.0;
        public const double MaxStandbyStepDrop = 25.0;
        // Remaining-time estimates are clamped to [30 minutes, 45 days].
        public const double MinEstimatedHours = 0.5;
        public const double MaxEstimatedHours = 45.0 * 24.0;

        internal static double? ClampEstimateHours(double hours) {
            if (Double.IsNaN(hours) || Double.IsInfinity(hours) || hours <= 0) return null;
            return Math.Max(MinEstimatedHours, Math.Min(MaxEstimatedHours, hours));
        }

        public static string NormalizeMode(string mode) {
            if (mode != null && String.Equals(mode.Trim(), ModeActive, StringComparison.OrdinalIgnoreCase)) return ModeActive;
            return ModeDaily;
        }

        public static bool ComputeDailyUsage(IList<BatteryHistoryPoint> points, out double? drainPerDay, out double? averageActiveHoursPerDay) {
            drainPerDay = null;
            averageActiveHoursPerDay = null;
            if (points == null || points.Count < 2) return false;

            long firstTs = 0;
            long lastTs = 0;
            double activeDrop = 0.0;
            double activeHours = 0.0;
            double standbyPosDrop = 0.0;
            double standbyNegBounce = 0.0;
            double excludedChargeHours = 0.0;
            double excludedHugeGapHours = 0.0;

            BatteryHistoryPoint prevValid = null;
            BatteryHistoryPoint runStart = null;
            BatteryHistoryPoint runEnd = null;
            bool inChargeRun = false;
            double chargeRunHours = 0.0;

            for (int i = 0; i < points.Count; i++) {
                var cur = points[i];
                if (cur == null || cur.TimestampMs <= 0) continue;
                if (firstTs == 0) firstTs = cur.TimestampMs;
                if (cur.TimestampMs < lastTs) continue;

                double stepGapHours = prevValid != null ? (cur.TimestampMs - prevValid.TimestampMs) / 3600000.0 : 0.0;
                bool hugeGap = prevValid != null && stepGapHours > MaxGapHours;
                if (hugeGap) {
                    excludedHugeGapHours += stepGapHours;
                }
                lastTs = cur.TimestampMs;

                if (cur.Charging) {
                    AccumulateRun(runStart, runEnd, ref activeDrop, ref activeHours);
                    runStart = null;
                    runEnd = null;
                    if (!inChargeRun) {
                        inChargeRun = true;
                        chargeRunHours = 0.0;
                    } else if (hugeGap) {
                        // Split charging stretches across >MaxGapHours gaps so huge gaps are never double-subtracted.
                        if (chargeRunHours > MaxOvernightChargeCreditHours) {
                            excludedChargeHours += (chargeRunHours - MaxOvernightChargeCreditHours);
                        }
                        chargeRunHours = 0.0;
                    } else if (stepGapHours > 0) {
                        chargeRunHours += stepGapHours;
                    }
                    prevValid = cur;
                    continue;
                }

                if (inChargeRun) {
                    if (chargeRunHours > MaxOvernightChargeCreditHours) {
                        excludedChargeHours += (chargeRunHours - MaxOvernightChargeCreditHours);
                    }
                    inChargeRun = false;
                    chargeRunHours = 0.0;
                }

                if (runStart == null) {
                    runStart = cur;
                    runEnd = cur;
                    prevValid = cur;
                    continue;
                }

                double gapHours = (cur.TimestampMs - runEnd.TimestampMs) / 3600000.0;
                bool unnoticedCharge = (cur.Percent - runEnd.Percent) > WobbleTolerance;
                if (cur.IsSegmentStart || gapHours < 0 || gapHours > MaxGapHours || unnoticedCharge) {
                    AccumulateRun(runStart, runEnd, ref activeDrop, ref activeHours);
                    if (gapHours > 0 && gapHours <= MaxGapHours) {
                        if (unnoticedCharge) {
                            if (gapHours > MaxOvernightChargeCreditHours) {
                                excludedChargeHours += (gapHours - MaxOvernightChargeCreditHours);
                            }
                        } else {
                            int delta = runEnd.Percent - cur.Percent;
                            if (delta > 0 && delta <= MaxStandbyStepDrop) {
                                standbyPosDrop += delta;
                            } else if (delta > MaxStandbyStepDrop) {
                                // Discarded anomalous step drop: exclude its interval so zero-drop time does not dilute daily drain.
                                excludedHugeGapHours += gapHours;
                            } else if (delta < 0 && (-delta) <= WobbleTolerance) {
                                standbyNegBounce += (-delta);
                            }
                        }
                    }
                    runStart = cur;
                    runEnd = cur;
                    prevValid = cur;
                    continue;
                }

                runEnd = cur;
                prevValid = cur;
            }

            AccumulateRun(runStart, runEnd, ref activeDrop, ref activeHours);
            if (inChargeRun && chargeRunHours > MaxOvernightChargeCreditHours) {
                excludedChargeHours += (chargeRunHours - MaxOvernightChargeCreditHours);
            }

            double spanHours = (lastTs - firstTs) / 3600000.0;
            double effectiveSpanHours = spanHours - excludedChargeHours - excludedHugeGapHours;
            // Net change: upward jitter across breaks offsets both standby and active drops.
            double totalDailyDrop = Math.Max(0.0, activeDrop + standbyPosDrop - standbyNegBounce);
            if (effectiveSpanHours < MinDailySpanHours || totalDailyDrop < MinDropPercent) return false;

            double spanDays = effectiveSpanHours / 24.0;
            double perDay = totalDailyDrop / spanDays;
            if (Double.IsNaN(perDay) || Double.IsInfinity(perDay) || perDay <= 0.05 || perDay > 2400.0) return false;

            drainPerDay = perDay;
            if (activeHours >= 0.25) {
                averageActiveHoursPerDay = Math.Min(24.0, activeHours / spanDays);
            }
            return true;
        }

        public static double? DrainRatePerHour(IList<BatteryHistoryPoint> points) {
            if (points == null || points.Count < 2) return null;

            double totalDrop = 0.0;
            double totalHours = 0.0;
            double jitterCredit = 0.0;
            BatteryHistoryPoint runStart = null;
            BatteryHistoryPoint runEnd = null;

            for (int i = 0; i < points.Count; i++) {
                var cur = points[i];
                if (cur == null || cur.TimestampMs <= 0) continue;
                if (cur.Charging) {
                    AccumulateRun(runStart, runEnd, ref totalDrop, ref totalHours, ref jitterCredit);
                    runStart = null;
                    runEnd = null;
                    jitterCredit = 0.0;
                    continue;
                }
                if (runStart == null) {
                    runStart = cur;
                    runEnd = cur;
                    continue;
                }
                double gapHours = (cur.TimestampMs - runEnd.TimestampMs) / 3600000.0;
                int rise = cur.Percent - runEnd.Percent;
                if (cur.IsSegmentStart || gapHours < 0 || gapHours > MaxGapHours || rise > WobbleTolerance) {
                    AccumulateRun(runStart, runEnd, ref totalDrop, ref totalHours, ref jitterCredit);
                    // A small rise across a break without charging is sensor jitter: it offsets later drops so the
                    // same percent is never counted as drained twice. Real charges and huge gaps reset it.
                    if (rise > WobbleTolerance || gapHours < 0 || gapHours > MaxGapHours) jitterCredit = 0.0;
                    else if (rise > 0) jitterCredit += rise;
                    runStart = cur;
                    runEnd = cur;
                    continue;
                }
                runEnd = cur;
            }
            AccumulateRun(runStart, runEnd, ref totalDrop, ref totalHours, ref jitterCredit);

            if (totalDrop < MinDropPercent || totalHours < MinDurationHours) return null;
            double rate = totalDrop / totalHours;
            if (rate <= 0.001 || rate > 200.0) return null;
            return rate;
        }

        static void AccumulateRun(BatteryHistoryPoint start, BatteryHistoryPoint end, ref double totalDrop, ref double totalHours) {
            double noCredit = 0.0;
            AccumulateRun(start, end, ref totalDrop, ref totalHours, ref noCredit);
        }

        static void AccumulateRun(BatteryHistoryPoint start, BatteryHistoryPoint end, ref double totalDrop, ref double totalHours, ref double jitterCredit) {
            if (start == null || end == null || end.TimestampMs <= start.TimestampMs) return;
            double drop = start.Percent - end.Percent;
            double hours = (end.TimestampMs - start.TimestampMs) / 3600000.0;
            if (drop > 0 && hours > 0) {
                double offset = Math.Min(jitterCredit, drop);
                jitterCredit -= offset;
                totalDrop += drop - offset;
                totalHours += hours;
            }
        }

        public static DateTime? LastChargedUtc(IList<BatteryHistoryPoint> points) {
            if (points == null || points.Count == 0) return null;
            for (int i = points.Count - 1; i >= 0; i--) {
                var cur = points[i];
                if (cur == null || cur.TimestampMs <= 0) continue;
                if (cur.Charging) return cur.UtcTime;
                if (i > 0 && points[i - 1] != null && points[i - 1].TimestampMs > 0 && (cur.Percent - points[i - 1].Percent) > WobbleTolerance) {
                    return cur.UtcTime;
                }
            }
            return null;
        }

        public static BatteryRuntimeSummary Summarize(IList<BatteryHistoryPoint> points, int? currentPercent, bool isCharging) {
            return Summarize(points, currentPercent, isCharging, ModeActive);
        }

        public static BatteryRuntimeSummary Summarize(IList<BatteryHistoryPoint> points, int? currentPercent, bool isCharging, string estimateMode) {
            string normMode = NormalizeMode(estimateMode);
            var summary = new BatteryRuntimeSummary {
                SampleCount = points == null ? 0 : points.Count,
                IsCharging = isCharging,
                CurrentPercent = currentPercent,
                LastChargedUtc = LastChargedUtc(points),
                EffectiveMode = ModeActive
            };
            double? rate = DrainRatePerHour(points);
            summary.DrainPerHour = rate;
            double? perDay;
            double? avgActiveHrs;
            if (ComputeDailyUsage(points, out perDay, out avgActiveHrs)) {
                summary.DrainPerDay = perDay;
                summary.AverageActiveHoursPerDay = avgActiveHrs;
            }

            if (normMode == ModeDaily) {
                if (summary.DrainPerDay.HasValue && summary.DrainPerDay.Value > 0.05) {
                    summary.EffectiveMode = ModeDaily;
                    summary.UsedActiveFallback = false;
                    if (!isCharging && currentPercent.HasValue && currentPercent.Value > 0) {
                        double? hours = ClampEstimateHours(currentPercent.Value / summary.DrainPerDay.Value * 24.0);
                        if (hours.HasValue) {
                            summary.EstimatedDaysLeft = hours.Value / 24.0;
                            summary.EstimatedHoursLeft = hours.Value;
                        }
                    }
                    return summary;
                }
                summary.UsedActiveFallback = true;
            }

            summary.EffectiveMode = ModeActive;
            if (!isCharging && currentPercent.HasValue && currentPercent.Value > 0 && rate.HasValue && rate.Value > 0.001) {
                summary.EstimatedHoursLeft = ClampEstimateHours(currentPercent.Value / rate.Value);
            }
            return summary;
        }

        const double MaxFormattableHours = 365.0 * 24.0 * 100.0;

        static bool IsPositiveFinite(double value) {
            return !Double.IsNaN(value) && !Double.IsInfinity(value) && value > 0.0;
        }

        static string FormatDaysValue(double days) {
            if (!IsPositiveFinite(days)) return "0";
            double clamped = Math.Min(days, MaxFormattableHours / 24.0);
            if (clamped >= 9.95) {
                return ((int)Math.Round(clamped)).ToString(CultureInfo.InvariantCulture);
            }
            double rounded = Math.Round(clamped, 1);
            if (Math.Abs(rounded - Math.Round(rounded)) < 0.05) {
                return ((int)Math.Round(rounded)).ToString(CultureInfo.InvariantCulture);
            }
            return rounded.ToString("0.0", CultureInfo.InvariantCulture);
        }

        public static string FormatSummaryRemaining(BatteryRuntimeSummary summary) {
            if (summary == null) return "样本收集中";
            if (summary.IsCharging) return summary.CurrentPercent.HasValue && summary.CurrentPercent.Value >= 100 ? "已充满" : "正在充电";
            if (!summary.EstimatedHoursLeft.HasValue || !IsPositiveFinite(summary.EstimatedHoursLeft.Value)) return "样本收集中";
            if (summary.EffectiveMode == ModeDaily && summary.EstimatedDaysLeft.HasValue && IsPositiveFinite(summary.EstimatedDaysLeft.Value) && summary.EstimatedDaysLeft.Value >= 1.0) {
                return "约 " + FormatDaysValue(summary.EstimatedDaysLeft.Value) + " 天";
            }
            return FormatRemaining(summary.EstimatedHoursLeft, false, summary.CurrentPercent);
        }

        public static string FormatSummaryCompactRemaining(BatteryRuntimeSummary summary) {
            if (summary == null || summary.IsCharging || !summary.EstimatedHoursLeft.HasValue || !IsPositiveFinite(summary.EstimatedHoursLeft.Value)) return null;
            if (summary.EffectiveMode == ModeDaily && summary.EstimatedDaysLeft.HasValue && IsPositiveFinite(summary.EstimatedDaysLeft.Value) && summary.EstimatedDaysLeft.Value >= 1.0) {
                return "约剩" + FormatDaysValue(summary.EstimatedDaysLeft.Value) + "天";
            }
            return FormatCompactRemaining(summary.EstimatedHoursLeft);
        }

        public static string FormatSummaryDrainRate(BatteryRuntimeSummary summary) {
            if (summary == null) return "样本收集中";
            if (summary.EffectiveMode == ModeDaily && summary.DrainPerDay.HasValue && IsPositiveFinite(summary.DrainPerDay.Value)) {
                string baseText = summary.DrainPerDay.Value.ToString("0.0", CultureInfo.InvariantCulture) + "% / 天";
                if (summary.AverageActiveHoursPerDay.HasValue && IsPositiveFinite(summary.AverageActiveHoursPerDay.Value) && summary.AverageActiveHoursPerDay.Value >= 0.5) {
                    return baseText + "（日均用 " + summary.AverageActiveHoursPerDay.Value.ToString("0.0", CultureInfo.InvariantCulture) + "h）";
                }
                return baseText;
            }
            if (!summary.DrainPerHour.HasValue || !IsPositiveFinite(summary.DrainPerHour.Value)) return "样本收集中";
            string activeRate = FormatDrainRate(summary.DrainPerHour);
            return summary.UsedActiveFallback ? (activeRate + "（不足 1 天，暂按连续使用）") : activeRate;
        }

        public static string FormatRemaining(double? hours, bool charging, int? percent) {
            if (charging) return percent.HasValue && percent.Value >= 100 ? "已充满" : "正在充电";
            if (!hours.HasValue || !IsPositiveFinite(hours.Value)) return "样本收集中";
            double h = Math.Min(hours.Value, MaxFormattableHours);
            if (h < 1.0) {
                int mins = Math.Max(1, (int)Math.Round(h * 60.0));
                return "约 " + mins + " 分钟";
            }
            if (h < 24.0) {
                int hrs = Math.Max(1, (int)Math.Round(h));
                return "约 " + hrs + " 小时";
            }
            int days = (int)Math.Floor(h / 24.0);
            int remHours = (int)Math.Round(h - days * 24.0);
            if (remHours >= 24) { days++; remHours = 0; }
            return remHours > 0 ? ("约 " + days + " 天 " + remHours + " 小时") : ("约 " + days + " 天");
        }

        public static string FormatShortRemaining(double? hours, bool charging, int? percent) {
            if (charging) return percent.HasValue && percent.Value >= 100 ? "已充满" : "充电中";
            if (!hours.HasValue || !IsPositiveFinite(hours.Value)) return null;
            double h = Math.Min(hours.Value, MaxFormattableHours);
            if (h < 1.0) return "约" + Math.Max(1, (int)Math.Round(h * 60.0)) + "分";
            if (h < 24.0) return "约" + Math.Max(1, (int)Math.Round(h)) + "小时";
            int days = (int)Math.Floor(h / 24.0);
            int remHours = (int)Math.Round(h - days * 24.0);
            if (remHours >= 24) { days++; remHours = 0; }
            return remHours > 0 ? ("约" + days + "天" + remHours + "小时") : ("约" + days + "天");
        }

        public static string FormatCompactRemaining(double? hours) {
            if (!hours.HasValue || !IsPositiveFinite(hours.Value)) return null;
            double h = Math.Min(hours.Value, MaxFormattableHours);
            int totalMinutes = Math.Max(1, (int)Math.Round(h * 60.0));
            if (totalMinutes < 60) return "约剩" + totalMinutes + "分";
            int totalHours = totalMinutes / 60;
            if (totalHours < 24) return "约剩" + totalHours + "h";
            int days = totalHours / 24;
            int remHours = totalHours % 24;
            return remHours > 0 ? ("约剩" + days + "天" + remHours + "h") : ("约剩" + days + "天");
        }

        public static string AppendTooltipEta(string tooltip, string shortEta) {
            if (String.IsNullOrEmpty(tooltip) || String.IsNullOrEmpty(shortEta)) return tooltip;
            string suffix = " · " + shortEta;
            if (tooltip.Length + suffix.Length > 63) return tooltip;
            return tooltip + suffix;
        }

        public static string FormatDrainRate(double? drainPerHour) {
            if (!drainPerHour.HasValue || !IsPositiveFinite(drainPerHour.Value)) return "样本收集中";
            if (drainPerHour.Value >= 1.5) {
                return drainPerHour.Value.ToString("0.0", CultureInfo.InvariantCulture) + "% / 小时";
            }
            return (drainPerHour.Value * 24.0).ToString("0.0", CultureInfo.InvariantCulture) + "% / 天";
        }

        public static string FormatLastCharged(DateTime? lastChargedUtc, DateTime utcNow) {
            if (!lastChargedUtc.HasValue) return "近 7 天无记录";
            DateTime charged = lastChargedUtc.Value.Kind == DateTimeKind.Local ? lastChargedUtc.Value.ToUniversalTime() : lastChargedUtc.Value;
            DateTime now = utcNow.Kind == DateTimeKind.Local ? utcNow.ToUniversalTime() : utcNow;
            TimeSpan span = now - charged;
            if (span.TotalMinutes < 5) return "刚刚";
            if (span.TotalHours < 1) return Math.Max(1, (int)Math.Round(span.TotalMinutes)) + " 分钟前";
            if (span.TotalHours < 24) return Math.Max(1, (int)Math.Round(span.TotalHours)) + " 小时前";
            int days = (int)Math.Min((double)int.MaxValue, Math.Max(1.0, Math.Floor(span.TotalDays)));
            return days + " 天前";
        }

        public static string FormatTimeAgo(DateTime utc, DateTime nowUtc) {
            if (utc == DateTime.MinValue) return null;
            DateTime norm = utc.Kind == DateTimeKind.Utc ? utc : utc.ToUniversalTime();
            DateTime now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
            TimeSpan span = now - norm;
            if (span.TotalMinutes < 1) return "刚刚";
            if (span.TotalHours < 1) return Math.Max(1, (int)Math.Floor(span.TotalMinutes)) + " 分钟前";
            if (span.TotalHours < 24) return Math.Max(1, (int)Math.Floor(span.TotalHours)) + " 小时前";
            return Math.Max(1, (int)Math.Floor(span.TotalDays)) + " 天前";
        }
    }

    // Session-only temporary mute tracker (e.g. mute 1 hour or until exit), complementing persistent MutedNotificationDeviceIds.
    public sealed class NotificationMuteTracker {
        readonly object gate = new object();
        readonly Dictionary<string, DateTime> mutedUntilUtc = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        public void Mute(string deviceKey, TimeSpan? duration, DateTime nowUtc) {
            string key = BatteryHistoryStore.NormalizeKey(deviceKey);
            if (key == null) return;
            DateTime norm = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
            DateTime until;
            if (!duration.HasValue) {
                until = DateTime.MaxValue;
            } else if (duration.Value <= TimeSpan.Zero) {
                lock (gate) mutedUntilUtc.Remove(key);
                return;
            } else {
                TimeSpan maxRemaining = DateTime.MaxValue - norm;
                until = duration.Value >= maxRemaining ? DateTime.MaxValue : norm.Add(duration.Value);
            }
            lock (gate) mutedUntilUtc[key] = until;
        }

        public void Unmute(string deviceKey) {
            string key = BatteryHistoryStore.NormalizeKey(deviceKey);
            if (key == null) return;
            lock (gate) mutedUntilUtc.Remove(key);
        }

        public bool IsMuted(string deviceKey, DateTime nowUtc) {
            string key = BatteryHistoryStore.NormalizeKey(deviceKey);
            if (key == null) return false;
            DateTime norm = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
            lock (gate) {
                DateTime until;
                if (!mutedUntilUtc.TryGetValue(key, out until)) return false;
                if (until != DateTime.MaxValue && norm >= until) {
                    mutedUntilUtc.Remove(key);
                    return false;
                }
                return true;
            }
        }

        public string StatusLabel(string deviceKey, DateTime nowUtc) {
            string key = BatteryHistoryStore.NormalizeKey(deviceKey);
            if (key == null) return null;
            DateTime norm = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
            lock (gate) {
                DateTime until;
                if (!mutedUntilUtc.TryGetValue(key, out until)) return null;
                if (until == DateTime.MaxValue) return "本次会话已静音";
                if (norm >= until) { mutedUntilUtc.Remove(key); return null; }
                double ceilMins = Math.Ceiling((until - norm).TotalMinutes);
                int mins = ceilMins >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)ceilMins);
                return "静音中（剩 " + mins + " 分钟）";
            }
        }

        public string Signature(DateTime nowUtc) {
            var sb = new StringBuilder();
            DateTime norm = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
            lock (gate) {
                var expired = new List<string>();
                var keys = new List<string>(mutedUntilUtc.Keys);
                keys.Sort(StringComparer.Ordinal);
                for (int i = 0; i < keys.Count; i++) {
                    string k = keys[i];
                    DateTime until = mutedUntilUtc[k];
                    if (until != DateTime.MaxValue && norm >= until) {
                        expired.Add(k);
                        continue;
                    }
                    sb.Append(k).Append('=').Append(until == DateTime.MaxValue ? "S" : until.Ticks.ToString(CultureInfo.InvariantCulture)).Append(';');
                }
                for (int i = 0; i < expired.Count; i++) mutedUntilUtc.Remove(expired[i]);
            }
            return sb.ToString();
        }
    }
}
