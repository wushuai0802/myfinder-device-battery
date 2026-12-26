using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using AtkBattery;

namespace AtkBatteryTray {
    [DataContract]
    internal sealed class DailyBatteryRecord {
        [DataMember(Order = 0, Name = "d")] public string DateKey; // yyyy-MM-dd (UTC)
        [DataMember(Order = 1, Name = "min")] public int MinPercent;
        [DataMember(Order = 2, Name = "max")] public int MaxPercent;
        [DataMember(Order = 3, Name = "drop")] public int TotalDrop;
        [DataMember(Order = 4, Name = "chg")] public int ChargeEvents;
        [DataMember(Order = 5, Name = "n")] public int Samples;
        [DataMember(Order = 6, Name = "last")] public int LastPercent;
        [DataMember(Order = 7, Name = "lastChg", EmitDefaultValue = false)] public bool LastCharging;
    }

    [DataContract]
    internal sealed class DailyBatterySeries {
        [DataMember(Order = 0, Name = "id")] public string DeviceId;
        [DataMember(Order = 1, Name = "days")] public List<DailyBatteryRecord> Days = new List<DailyBatteryRecord>();
    }

    [DataContract]
    internal sealed class DailyBatteryEnvelope {
        [DataMember(Order = 0, Name = "schema")] public int Schema = 1;
        [DataMember(Order = 1, Name = "devices")] public List<DailyBatterySeries> Devices = new List<DailyBatterySeries>();
    }

    // Separate 90-day compact daily rollup store (keeps BatteryHistoryStore 7-day contract untouched).
    internal sealed class BatteryDailySummaryStore {
        internal const int MaxDaysPerDevice = 90;
        internal const int MaxDevices = 64;
        internal const int MaxFileBytes = 512 * 1024;

        readonly object gate = new object();
        readonly Dictionary<string, List<DailyBatteryRecord>> data = new Dictionary<string, List<DailyBatteryRecord>>(StringComparer.Ordinal);
        bool dirty;
        int version;

        void MarkDirtyLocked() { dirty = true; version++; }
        internal bool IsDirty { get { lock (gate) return dirty; } }
        internal int Version { get { lock (gate) return version; } }

        internal void RecordSample(string deviceId, int percent, bool charging, DateTime utcNow) {
            string key = BatteryHistoryStore.NormalizeKey(deviceId);
            if (key == null || percent < 0 || percent > 100) return;
            string dateKey = utcNow.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            lock (gate) {
                List<DailyBatteryRecord> days;
                if (!data.TryGetValue(key, out days)) {
                    if (data.Count >= MaxDevices) return;
                    days = new List<DailyBatteryRecord>();
                    data[key] = days;
                }
                DailyBatteryRecord rec = null;
                if (days.Count > 0 && String.Equals(days[days.Count - 1].DateKey, dateKey, StringComparison.Ordinal)) {
                    rec = days[days.Count - 1];
                } else {
                    for (int i = days.Count - 1; i >= 0; i--) {
                        if (String.Equals(days[i].DateKey, dateKey, StringComparison.Ordinal)) { rec = days[i]; break; }
                    }
                }
                if (rec == null) {
                    bool prevWasCharging = days.Count > 0 && days[days.Count - 1].LastCharging;
                    int prevLastPct = days.Count > 0 ? days[days.Count - 1].LastPercent : percent;
                    int initialDrop = (!charging && days.Count > 0 && prevLastPct > percent) ? (prevLastPct - percent) : 0;
                    rec = new DailyBatteryRecord {
                        DateKey = dateKey,
                        MinPercent = percent,
                        MaxPercent = percent,
                        TotalDrop = initialDrop,
                        ChargeEvents = (charging && !prevWasCharging) ? 1 : 0,
                        Samples = 1,
                        LastPercent = percent,
                        LastCharging = charging
                    };
                    days.Add(rec);
                    days.Sort(delegate(DailyBatteryRecord a, DailyBatteryRecord b) { return String.CompareOrdinal(a.DateKey, b.DateKey); });
                    while (days.Count > MaxDaysPerDevice) days.RemoveAt(0);
                    MarkDirtyLocked();
                    return;
                }
                if (percent < rec.MinPercent) rec.MinPercent = percent;
                if (percent > rec.MaxPercent) rec.MaxPercent = percent;
                if (!charging && rec.LastPercent > percent) {
                    int delta = rec.LastPercent - percent;
                    if (delta <= 100) rec.TotalDrop += delta;
                }
                if (charging && !rec.LastCharging) rec.ChargeEvents++;
                rec.LastPercent = percent;
                rec.LastCharging = charging;
                rec.Samples++;
                MarkDirtyLocked();
            }
        }

        internal List<DailyBatteryRecord> GetRecentDays(string deviceId, DateTime utcNow, int windowDays) {
            var result = new List<DailyBatteryRecord>();
            string key = BatteryHistoryStore.NormalizeKey(deviceId);
            if (key == null || windowDays <= 0) return result;
            string minKey = utcNow.ToUniversalTime().Date.AddDays(-(windowDays - 1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            lock (gate) {
                List<DailyBatteryRecord> days;
                if (!data.TryGetValue(key, out days)) return result;
                for (int i = 0; i < days.Count; i++) {
                    var r = days[i];
                    if (r != null && String.CompareOrdinal(r.DateKey, minKey) >= 0) {
                        result.Add(new DailyBatteryRecord {
                            DateKey = r.DateKey,
                            MinPercent = r.MinPercent,
                            MaxPercent = r.MaxPercent,
                            TotalDrop = r.TotalDrop,
                            ChargeEvents = r.ChargeEvents,
                            Samples = r.Samples,
                            LastPercent = r.LastPercent,
                            LastCharging = r.LastCharging
                        });
                    }
                }
            }
            return result;
        }

        internal string EncodeJson() {
            lock (gate) {
                var env = new DailyBatteryEnvelope { Schema = 1, Devices = new List<DailyBatterySeries>() };
                foreach (var kv in data) {
                    env.Devices.Add(new DailyBatterySeries { DeviceId = kv.Key, Days = kv.Value });
                }
                using (var ms = new MemoryStream()) {
                    new DataContractJsonSerializer(typeof(DailyBatteryEnvelope)).WriteObject(ms, env);
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
            }
        }

        // Clears the dirty flag only when nothing changed since that version was encoded.
        internal void MarkSaved(int savedVersion) { lock (gate) { if (version == savedVersion) dirty = false; } }

        internal void LoadFromFile(string path) {
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            try {
                FileAttributes attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.Directory) != 0 || (attrs & FileAttributes.ReparsePoint) != 0) return;
                var fi = new FileInfo(path);
                if (fi.Length <= 0 || fi.Length > MaxFileBytes) return;
                byte[] raw = File.ReadAllBytes(path);
                int start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                using (var ms = new MemoryStream(raw, start, raw.Length - start, false)) {
                    var env = new DataContractJsonSerializer(typeof(DailyBatteryEnvelope)).ReadObject(ms) as DailyBatteryEnvelope;
                    if (env == null || env.Devices == null) return;
                    lock (gate) {
                        data.Clear();
                        for (int i = 0; i < env.Devices.Count && data.Count < MaxDevices; i++) {
                            var s = env.Devices[i];
                            if (s == null || s.Days == null) continue;
                            string norm = BatteryHistoryStore.NormalizeKey(s.DeviceId);
                            if (norm == null) continue;
                            var clean = new List<DailyBatteryRecord>();
                            for (int j = 0; j < s.Days.Count; j++) {
                                var d = s.Days[j];
                                if (d != null && !String.IsNullOrEmpty(d.DateKey) && d.DateKey.Length == 10) clean.Add(d);
                            }
                            while (clean.Count > MaxDaysPerDevice) clean.RemoveAt(0);
                            if (clean.Count > 0) data[norm] = clean;
                        }
                        dirty = false;
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("daily_summary", "load_err:" + ex.GetType().Name);
            }
        }

        internal void Clear() {
            lock (gate) { data.Clear(); MarkDirtyLocked(); }
        }
    }

    internal sealed class DeviceHealthInput {
        internal string DeviceId;
        internal string Name;
        internal string Kind;
        internal int? CurrentPercent;
        internal bool Charging;
        internal bool Online;
    }

    internal sealed class DeviceHealthMetrics {
        internal string DeviceId;
        internal string Name;
        internal string Kind;
        internal int? CurrentPercent;
        internal bool Charging;
        internal bool Online;
        internal int WindowDays;
        internal int ObservedDays;
        internal double? DailyDrainPercent;
        internal double? ActiveDrainPerHour;
        internal int ChargeCount;
        internal double? EstimatedFullLifeDays;
        internal double? DaysSinceLastFull;
        internal int[] RecentDailyDrops = new int[7];
        internal bool HasAnomaly;
        internal string AnomalyReason;
        internal string HealthGrade;
        internal string Tip;
    }

    internal sealed class BatteryHealthReport {
        internal int WindowDays;
        internal DateTime GeneratedUtc;
        internal List<DeviceHealthMetrics> Devices = new List<DeviceHealthMetrics>();
        internal int TotalChargeCount;
        internal int AnomalyCount;
        internal string LongestLastingDevice;
        internal string MostActiveDevice;
    }

    internal static class BatteryHealthAnalyzer {
        internal static BatteryHealthReport Analyze(
            IList<DeviceHealthInput> inputs,
            BatteryHistoryStore history,
            BatteryDailySummaryStore dailyStore,
            DateTime utcNow,
            int windowDays) {
            int days = windowDays >= 30 ? 30 : 7;
            var report = new BatteryHealthReport {
                WindowDays = days,
                GeneratedUtc = utcNow
            };
            if (inputs == null) return report;

            double bestLife = -1;
            double maxDrain = -1;

            for (int i = 0; i < inputs.Count; i++) {
                var inp = inputs[i];
                if (inp == null || String.IsNullOrEmpty(inp.DeviceId)) continue;
                var m = new DeviceHealthMetrics {
                    DeviceId = inp.DeviceId,
                    Name = String.IsNullOrWhiteSpace(inp.Name) ? inp.DeviceId : inp.Name,
                    Kind = inp.Kind ?? "device",
                    CurrentPercent = inp.CurrentPercent,
                    Charging = inp.Charging,
                    Online = inp.Online,
                    WindowDays = days
                };

                var dailyList = dailyStore != null ? dailyStore.GetRecentDays(inp.DeviceId, utcNow, days) : new List<DailyBatteryRecord>();
                int totalDrop = 0;
                int totalCharges = 0;
                for (int d = 0; d < dailyList.Count; d++) {
                    totalDrop += Math.Max(0, dailyList[d].TotalDrop);
                    totalCharges += Math.Max(0, dailyList[d].ChargeEvents);
                }
                m.ObservedDays = dailyList.Count;
                m.ChargeCount = totalCharges;
                m.RecentDailyDrops = new int[7];
                DateTime todayUtc = utcNow.ToUniversalTime().Date;
                for (int ri = 0; ri < 7; ri++) {
                    string dk = todayUtc.AddDays(-(6 - ri)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    for (int dj = 0; dj < dailyList.Count; dj++) {
                        if (dailyList[dj] != null && String.Equals(dailyList[dj].DateKey, dk, StringComparison.Ordinal)) {
                            m.RecentDailyDrops[ri] = Math.Max(0, dailyList[dj].TotalDrop);
                            break;
                        }
                    }
                }
                // 计算距上次充满（>=98% 或 100%）的天数
                DateTime? lastFullUtc = null;
                if (dailyStore != null) {
                    var longDays = dailyStore.GetRecentDays(inp.DeviceId, utcNow, 90);
                    for (int li = longDays.Count - 1; li >= 0; li--) {
                        if (longDays[li] != null && longDays[li].MaxPercent >= 98) {
                            DateTime parsedD;
                            if (DateTime.TryParseExact(longDays[li].DateKey, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsedD)) {
                                lastFullUtc = parsedD;
                                break;
                            }
                        }
                    }
                }
                if (history != null) {
                    var hPts = history.Snapshot(inp.DeviceId, utcNow, 168);
                    for (int hp = hPts.Count - 1; hp >= 0; hp--) {
                        if (hPts[hp] != null && hPts[hp].Percent >= 98) {
                            DateTime ft = BatteryHistoryStore.FromUnixMs(hPts[hp].TimestampMs);
                            if (!lastFullUtc.HasValue || ft > lastFullUtc.Value) lastFullUtc = ft;
                            break;
                        }
                    }
                }
                if (lastFullUtc.HasValue && utcNow >= lastFullUtc.Value) {
                    m.DaysSinceLastFull = (utcNow - lastFullUtc.Value).TotalDays;
                }

                if (history != null) {
                    var pts = history.Snapshot(inp.DeviceId, utcNow, Math.Min(168, days * 24));
                    var rates = new List<double>();
                    int histCharges = 0;
                    for (int p = 1; p < pts.Count; p++) {
                        var prev = pts[p - 1];
                        var cur = pts[p];
                        if (cur.Charging && !prev.Charging) histCharges++;
                        if (cur.IsSegmentStart || prev.Charging || cur.Charging) continue;
                        double dtHours = (cur.TimestampMs - prev.TimestampMs) / 3600000.0;
                        int drop = prev.Percent - cur.Percent;
                        if (dtHours >= 0.25 && dtHours <= 6.0 && drop > 0) {
                            rates.Add(drop / dtHours);
                        }
                    }
                    if (m.ChargeCount == 0 && histCharges > 0) m.ChargeCount = histCharges;
                    if (rates.Count > 0) {
                        rates.Sort();
                        double median = rates[rates.Count / 2];
                        m.ActiveDrainPerHour = median;
                        double peak = rates[rates.Count - 1];
                        if (peak >= 20.0 && (rates.Count >= 3 && peak >= median * 2.5)) {
                            m.HasAnomaly = true;
                            m.AnomalyReason = String.Format(CultureInfo.InvariantCulture, "检测到异常掉电峰值（约 {0:0.0}%/小时，远高于常态 {1:0.0}%/小时）", peak, median);
                        }
                    }
                }

                if (m.ObservedDays >= 1 && totalDrop > 0) {
                    m.DailyDrainPercent = (double)totalDrop / m.ObservedDays;
                } else if (m.ActiveDrainPerHour.HasValue && m.ActiveDrainPerHour.Value > 0.01) {
                    m.DailyDrainPercent = Math.Min(100.0, m.ActiveDrainPerHour.Value * 4.0);
                }

                if (m.DailyDrainPercent.HasValue && m.DailyDrainPercent.Value > 0.1) {
                    m.EstimatedFullLifeDays = Math.Min(365.0, 100.0 / m.DailyDrainPercent.Value);
                }

                if (m.HasAnomaly) {
                    m.HealthGrade = "偏高耗电";
                    m.Tip = m.AnomalyReason + "；建议检查回报率、背光亮度或无线干扰。";
                } else if (!m.DailyDrainPercent.HasValue) {
                    m.HealthGrade = "样本积累中";
                    m.Tip = "持续使用 1–2 天后将自动生成精确续航与耗电评估。";
                } else if (m.DailyDrainPercent.Value <= 8.0) {
                    m.HealthGrade = "极佳";
                    m.Tip = "能耗控制优秀，满电续航表现突出。";
                } else if (m.DailyDrainPercent.Value <= 25.0) {
                    m.HealthGrade = "良好";
                    m.Tip = "处于无线外设正常耗电区间，保持常态充电即可。";
                } else {
                    m.HealthGrade = "偏高耗电";
                    m.Tip = "日均掉电偏快，可适度降低 RGB 亮度或缩短休眠等待时间。";
                }

                report.TotalChargeCount += m.ChargeCount;
                if (m.HasAnomaly) report.AnomalyCount++;
                if (m.EstimatedFullLifeDays.HasValue && m.EstimatedFullLifeDays.Value > bestLife) {
                    bestLife = m.EstimatedFullLifeDays.Value;
                    report.LongestLastingDevice = m.Name;
                }
                if (m.DailyDrainPercent.HasValue && m.DailyDrainPercent.Value > maxDrain) {
                    maxDrain = m.DailyDrainPercent.Value;
                    report.MostActiveDevice = m.Name;
                }
                report.Devices.Add(m);
            }

            return report;
        }

        internal static string FormatTextSummary(BatteryHealthReport report) {
            if (report == null) return "";
            var sb = new StringBuilder();
            sb.AppendLine("MyFinder " + BatteryEstimate.ReportTitle + "（近 " + report.WindowDays + " 天）");
            sb.AppendLine("生成时间：" + report.GeneratedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            sb.AppendLine("参与设备：" + report.Devices.Count + " 台 · 累计充电：" + report.TotalChargeCount + " 次 · 异常提醒：" + report.AnomalyCount + " 项");
            if (!String.IsNullOrEmpty(report.LongestLastingDevice)) sb.AppendLine("续航最佳：" + report.LongestLastingDevice);
            sb.AppendLine(new String('-', 40));
            for (int i = 0; i < report.Devices.Count; i++) {
                var d = report.Devices[i];
                string pct = d.CurrentPercent.HasValue ? d.CurrentPercent.Value + "%" : "—";
                string drain = d.DailyDrainPercent.HasValue ? String.Format(CultureInfo.InvariantCulture, "{0:0.0}%/天", d.DailyDrainPercent.Value) : "积累中";
                string life = d.EstimatedFullLifeDays.HasValue ? String.Format(CultureInfo.InvariantCulture, "约 {0:0.0} 天", d.EstimatedFullLifeDays.Value) : "—";
                string fullAgo = d.DaysSinceLastFull.HasValue ? (d.DaysSinceLastFull.Value < 1.0 ? "今天" : String.Format(CultureInfo.InvariantCulture, "{0:0.0} 天前", d.DaysSinceLastFull.Value)) : "暂无";
                sb.AppendLine(String.Format("{0} [{1}]  电量 {2} · 日均耗电 {3} · 满电预估 {4} · 充电 {5} 次 · 上次充满 {6}", d.Name, d.HealthGrade, pct, drain, life, d.ChargeCount, fullAgo));
                if (!String.IsNullOrEmpty(d.Tip)) sb.AppendLine("  建议：" + d.Tip);
            }
            return sb.ToString();
        }
    }
}
