using System;
using System.Collections.Generic;
using AtkBattery;

namespace AtkBatteryTray {
    public enum BatteryAlertSeverity {
        None = 0,
        Warning = 1,
        Critical = 2,
        FullCharge = 3,
        StartedCharging = 4,
        ChargeGuardTarget = 5
    }

    public sealed class BatteryAlertItem {
        public string DeviceKey;
        public string DisplayName;
        public BatteryAlertSeverity Severity;
        public int? Percent;
        public bool Approximate;
        public string Kind;
        public string Provider;
        public bool Charging;
    }

    public sealed class BatteryAlertBatch {
        public readonly List<string> CriticalMessages = new List<string>();
        public readonly List<string> WarningMessages = new List<string>();
        public readonly List<string> FullChargeMessages = new List<string>();
        public readonly List<string> ChargingStartedMessages = new List<string>();
        public readonly List<string> ChargeGuardMessages = new List<string>();
        public readonly List<BatteryAlertItem> Items = new List<BatteryAlertItem>();
        public bool LowBatteryLatchChanged;
    }

    // Unified dual-level notification engine combining:
    // - Per-device persistent mute (MutedNotificationDeviceIds) + temporary session mute (NotificationMuteTracker)
    // - Per-device custom warning threshold (DeviceThresholds) + global WarningThreshold
    // - Dual-level CriticalThreshold + CriticalBatteryNotifications (independent latch + +5% hysteresis)
    // - FullChargePolicy (startup silence, 95% reset, 5-min anti-bounce)
    // - Transition-only StartedCharging alert
    public sealed class BatteryNotifier {
        const int MaxTrackedChargingDevices = 512;
        readonly LowBatteryPolicy warningPolicy;
        readonly LowBatteryPolicy criticalPolicy = new LowBatteryPolicy();
        readonly FullChargePolicy fullChargePolicy = new FullChargePolicy();
        readonly Dictionary<string, bool> lastChargingState = new Dictionary<string, bool>(StringComparer.Ordinal);
        readonly Dictionary<string, bool> chargeGuardLatched = new Dictionary<string, bool>(StringComparer.Ordinal);
        readonly HashSet<string> chargeGuardSeen = new HashSet<string>(StringComparer.Ordinal);

        public BatteryNotifier(LowBatteryPolicy sharedWarningPolicy) {
            warningPolicy = sharedWarningPolicy ?? new LowBatteryPolicy();
        }

        public LowBatteryPolicy WarningPolicy { get { return warningPolicy; } }
        public LowBatteryPolicy CriticalPolicy { get { return criticalPolicy; } }
        public FullChargePolicy FullCharge { get { return fullChargePolicy; } }

        public bool IsMuted(string deviceKey, AudioBindings pref, NotificationMuteTracker tempMute, DateTime utcNow) {
            if (String.IsNullOrEmpty(deviceKey)) return false;
            if (pref != null && pref.IsDeviceNotificationMuted(deviceKey)) return true;
            if (tempMute != null && tempMute.IsMuted(deviceKey, utcNow)) return true;
            return false;
        }

        static bool IsBidiOrSeparator(char c) {
            return c == '\u061C' || c == '\u200E' || c == '\u200F' || c == '\u2028' || c == '\u2029'
                || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069');
        }

        static string SanitizeLabel(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return null;
            var sb = new System.Text.StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++) {
                char c = raw[i];
                if (Char.IsControl(c) || IsBidiOrSeparator(c)) continue;
                if (Char.IsHighSurrogate(c)) {
                    if (i + 1 < raw.Length && Char.IsLowSurrogate(raw[i + 1])) {
                        sb.Append(c);
                        sb.Append(raw[i + 1]);
                        i++;
                    }
                    continue;
                }
                if (Char.IsLowSurrogate(c)) continue;
                sb.Append(c);
            }
            string cleaned = sb.ToString().Trim();
            return cleaned.Length == 0 ? null : cleaned;
        }

        public BatteryAlertSeverity ObserveDevice(
            string latchKey,
            string preferenceKey,
            string displayLabel,
            BatteryView view,
            bool systemMayNotify,
            AudioBindings pref,
            NotificationMuteTracker tempMute,
            DateTime utcNow,
            BatteryAlertBatch batch,
            string deviceKind = null,
            string deviceProvider = null) {
            if (String.IsNullOrWhiteSpace(latchKey) || view == null || pref == null) return BatteryAlertSeverity.None;
            string prefKey = String.IsNullOrWhiteSpace(preferenceKey) ? latchKey : preferenceKey;
            string safeLabel = SanitizeLabel(displayLabel) ?? SanitizeLabel(view.Name) ?? "无线设备";
            bool muted = IsMuted(prefKey, pref, tempMute, utcNow);
            bool allowed = systemMayNotify && !muted;

            bool beforeWarn = warningPolicy.IsLatched(latchKey);
            bool beforeCrit = criticalPolicy.IsLatched(latchKey);
            int warnThresh = pref.EffectiveWarningThreshold(prefKey);
            bool critEnabled = pref.LowBatteryNotifications && pref.CriticalBatteryNotifications;
            int critThresh = pref.EffectiveCriticalThreshold(prefKey);
            // 4-level approximate devices only report 0/33/67/100; lift only the warning floor to 34%
            // so 33% raises a normal warning instead of staying silent until 0% or firing critical.
            if (view.Approximate && !view.ExternalChargeSpike && warnThresh < 34) warnThresh = 34;

            // Always evaluate both warning and critical latches so rearming on recharge stays consistent.
            bool critFired = criticalPolicy.Observe(latchKey, view, allowed && critEnabled, critThresh);
            bool warnFired = warningPolicy.Observe(latchKey, view, allowed && pref.LowBatteryNotifications, warnThresh);
            if (batch != null && (beforeWarn != warningPolicy.IsLatched(latchKey) || beforeCrit != criticalPolicy.IsLatched(latchKey))) batch.LowBatteryLatchChanged = true;

            string pctLabel = safeLabel + "剩余 " + (view.Approximate ? "约" : "") + (view.Percent.HasValue ? view.Percent.Value + "%" : "--");
            if (critFired) {
                if (batch != null) {
                    batch.CriticalMessages.Add(pctLabel);
                    batch.Items.Add(new BatteryAlertItem { DeviceKey = prefKey, DisplayName = safeLabel, Severity = BatteryAlertSeverity.Critical, Percent = view.Percent, Approximate = view.Approximate, Kind = deviceKind, Provider = deviceProvider, Charging = view.Charging });
                }
                ObserveChargeTransitions(prefKey, safeLabel, view, allowed, pref, utcNow, batch, deviceKind, deviceProvider);
                return BatteryAlertSeverity.Critical;
            }
            if (warnFired) {
                if (batch != null) {
                    batch.WarningMessages.Add(pctLabel);
                    batch.Items.Add(new BatteryAlertItem { DeviceKey = prefKey, DisplayName = safeLabel, Severity = BatteryAlertSeverity.Warning, Percent = view.Percent, Approximate = view.Approximate, Kind = deviceKind, Provider = deviceProvider, Charging = view.Charging });
                }
                ObserveChargeTransitions(prefKey, safeLabel, view, allowed, pref, utcNow, batch, deviceKind, deviceProvider);
                return BatteryAlertSeverity.Warning;
            }
            return ObserveChargeTransitions(prefKey, safeLabel, view, allowed, pref, utcNow, batch, deviceKind, deviceProvider);
        }

        BatteryAlertSeverity ObserveChargeTransitions(
            string prefKey,
            string displayLabel,
            BatteryView view,
            bool allowed,
            AudioBindings pref,
            DateTime utcNow,
            BatteryAlertBatch batch,
            string deviceKind = null,
            string deviceProvider = null) {
            bool fullFired = fullChargePolicy.Observe(prefKey, view, allowed && pref.FullChargeNotifications, utcNow);
            if (fullFired) {
                if (batch != null) {
                    batch.FullChargeMessages.Add(displayLabel);
                    batch.Items.Add(new BatteryAlertItem { DeviceKey = prefKey, DisplayName = displayLabel, Severity = BatteryAlertSeverity.FullCharge, Percent = view.Percent, Approximate = view.Approximate, Kind = deviceKind, Provider = deviceProvider, Charging = view.Charging });
                }
                UpdateChargingTrack(prefKey, view);
                return BatteryAlertSeverity.FullCharge;
            }
            bool startedFired = ObserveStartedCharging(prefKey, view, allowed && pref.ChargingNotifications);
            if (startedFired) {
                if (batch != null) {
                    string pct = view.Percent.HasValue ? ((view.Approximate ? "约" : "") + view.Percent.Value + "%") : "--";
                    batch.ChargingStartedMessages.Add(displayLabel + " (" + pct + ")");
                    batch.Items.Add(new BatteryAlertItem { DeviceKey = prefKey, DisplayName = displayLabel, Severity = BatteryAlertSeverity.StartedCharging, Percent = view.Percent, Approximate = view.Approximate, Kind = deviceKind, Provider = deviceProvider, Charging = view.Charging });
                }
                ObserveChargeGuard(prefKey, displayLabel, view, allowed, pref, batch, deviceKind, deviceProvider);
                return BatteryAlertSeverity.StartedCharging;
            }
            if (ObserveChargeGuard(prefKey, displayLabel, view, allowed, pref, batch, deviceKind, deviceProvider)) {
                return BatteryAlertSeverity.ChargeGuardTarget;
            }
            return BatteryAlertSeverity.None;
        }

        bool ObserveChargeGuard(
            string prefKey,
            string displayLabel,
            BatteryView view,
            bool allowed,
            AudioBindings pref,
            BatteryAlertBatch batch,
            string deviceKind,
            string deviceProvider) {
            int target = pref != null ? AudioBindings.NormalizeChargeGuardTargetPercent(pref.ChargeGuardTargetPercent) : 0;
            if (target <= 0) {
                chargeGuardLatched.Remove(prefKey);
                return false;
            }
            if (view == null || view.Unconfirmed || view.SystemProvided || !view.Fresh || !view.Percent.HasValue) {
                return false;
            }
            int pct = view.Percent.Value;
            // 启动首帧静默记录基准状态，避免软件启动时对已在 85% 充电的设备误报
            if (chargeGuardSeen.Add(prefKey)) {
                if (view.Charging && pct >= target) chargeGuardLatched[prefKey] = true;
                return false;
            }
            if (!view.Charging || pct <= target - 5) {
                chargeGuardLatched.Remove(prefKey);
                return false;
            }
            if (pct >= target && pct < 100) {
                bool latched;
                if (chargeGuardLatched.TryGetValue(prefKey, out latched) && latched) return false;
                if (chargeGuardLatched.Count >= MaxTrackedChargingDevices) chargeGuardLatched.Clear();
                chargeGuardLatched[prefKey] = true;
                if (!allowed) return false;
                if (batch != null) {
                    batch.ChargeGuardMessages.Add(displayLabel + " (" + pct + "%)");
                    batch.Items.Add(new BatteryAlertItem {
                        DeviceKey = prefKey,
                        DisplayName = displayLabel,
                        Severity = BatteryAlertSeverity.ChargeGuardTarget,
                        Percent = view.Percent,
                        Approximate = view.Approximate,
                        Kind = deviceKind,
                        Provider = deviceProvider,
                        Charging = view.Charging
                    });
                }
                return true;
            }
            return false;
        }

        void SetChargingTrack(string prefKey, bool charging) {
            if (!lastChargingState.ContainsKey(prefKey) && lastChargingState.Count >= MaxTrackedChargingDevices) {
                lastChargingState.Clear();
            }
            lastChargingState[prefKey] = charging;
        }

        void UpdateChargingTrack(string prefKey, BatteryView view) {
            if (view == null || !view.Fresh || !view.Percent.HasValue) {
                lastChargingState.Remove(prefKey);
                return;
            }
            SetChargingTrack(prefKey, view.Charging);
        }

        bool ObserveStartedCharging(string prefKey, BatteryView view, bool allowed) {
            if (view == null || view.Unconfirmed || view.SystemProvided || !view.Fresh || !view.Percent.HasValue) {
                lastChargingState.Remove(prefKey);
                return false;
            }
            bool prev;
            if (!lastChargingState.TryGetValue(prefKey, out prev)) {
                SetChargingTrack(prefKey, view.Charging);
                return false;
            }
            SetChargingTrack(prefKey, view.Charging);
            return !prev && view.Charging && allowed;
        }

        public void ClearTransient() {
            fullChargePolicy.Clear();
            lastChargingState.Clear();
            chargeGuardLatched.Clear();
            chargeGuardSeen.Clear();
        }
    }
}
