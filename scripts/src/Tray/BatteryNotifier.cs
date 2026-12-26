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
        // Severities already delivered in the current discharge cycle, per latch key. Sound, gamepad vibration,
        // Toast and Webhook all read the same batch, so filtering here dedupes every channel at once.
        sealed class CycleState { public int Mask; public int Low = 101; }
        readonly Dictionary<string, CycleState> cycleFired = new Dictionary<string, CycleState>(StringComparer.Ordinal);
        readonly object resumeGate = new object();
        DateTime? resumeUtc;
        string statePath;
        Action<string, string> stateWriter;
        string lastStateText;

        public const int CycleFiredWarning = 1;
        public const int CycleFiredCritical = 2;
        // A discharge cycle ends on charging, or once the reading recovers this far above the cycle's lowest reading
        // (larger than the +5% latch hysteresis and coarse 10%-step sensor bounce).
        public const int CycleResetMargin = 15;
        // Critical alerts at or below this level still get through fullscreen/Focus Assist (unless the user muted).
        public const int UrgentCriticalPercent = 5;
        // Set per evaluation by the host: false when the user explicitly muted battery popups (scene rules).
        public bool UrgentMayBypassQuiet { get; set; }
        // After wake, Toast/sound wait this long for a first fresh read instead of trusting pre-sleep readings.
        public static readonly TimeSpan ResumeHold = TimeSpan.FromSeconds(4);
        // Within this window a reading confirmed before the resume is treated as stale for alerting.
        public static readonly TimeSpan ResumeConfirmWindow = TimeSpan.FromMinutes(2);
        static readonly System.Text.RegularExpressions.Regex StateKey = new System.Text.RegularExpressions.Regex(@"\A[A-Za-z0-9:._\-]{1,128}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        public BatteryNotifier(LowBatteryPolicy sharedWarningPolicy) {
            warningPolicy = sharedWarningPolicy ?? new LowBatteryPolicy();
        }

        public LowBatteryPolicy WarningPolicy { get { return warningPolicy; } }
        public LowBatteryPolicy CriticalPolicy { get { return criticalPolicy; } }
        public FullChargePolicy FullCharge { get { return fullChargePolicy; } }

        // Opt-in persistence of the critical latch and per-cycle delivery record, so a restart within the same
        // discharge cycle does not re-fire the same critical alert. Writer is typically SnapshotWriter.Enqueue.
        public void EnablePersistence(string path, Action<string, string> writer) {
            statePath = String.IsNullOrWhiteSpace(path) ? null : path;
            stateWriter = writer;
            lastStateText = null;
            if (statePath == null) return;
            try {
                if (System.IO.File.Exists(statePath) && !ReadingCache.HasReparsePointInPath(statePath) && new System.IO.FileInfo(statePath).Length < 65536) {
                    RestoreState(System.IO.File.ReadAllText(statePath));
                }
            } catch (System.IO.IOException ex) {
                SafeDiagnostic.Transition("battery_alert_state", "restore:" + ex.GetType().Name);
            } catch (UnauthorizedAccessException ex) {
                SafeDiagnostic.Transition("battery_alert_state", "restore:" + ex.GetType().Name);
            }
        }

        public int CycleFiredMask(string latchKey) {
            CycleState state;
            return !String.IsNullOrEmpty(latchKey) && cycleFired.TryGetValue(latchKey, out state) ? state.Mask : 0;
        }

        public string SerializeState() {
            var lines = new List<string>();
            var keys = new List<string>(cycleFired.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (var key in keys) {
                var state = cycleFired[key];
                if (state.Mask != 0) lines.Add("f|" + key + "=" + state.Mask + "," + Math.Max(0, Math.Min(100, state.Low)));
            }
            foreach (var key in criticalLatchKeys) if (criticalPolicy.IsLatched(key)) lines.Add("c|" + key + "=1");
            lines.Sort(StringComparer.Ordinal);
            return String.Join("\n", lines.ToArray());
        }

        public void RestoreState(string text) {
            if (String.IsNullOrEmpty(text)) return;
            int count = 0;
            foreach (var raw in text.Split('\n')) {
                if (++count > MaxTrackedChargingDevices * 2) break;
                string line = raw.Trim();
                if (line.Length < 5 || line[1] != '|') continue;
                int eq = line.LastIndexOf('=');
                if (eq <= 2) continue;
                string key = line.Substring(2, eq - 2);
                string[] parts = line.Substring(eq + 1).Split(',');
                int value, low = 100;
                if (!StateKey.IsMatch(key) || parts.Length > 2 || !ParseSmall(parts[0], out value)) continue;
                if (parts.Length == 2 && (!ParseSmall(parts[1], out low) || low > 100)) continue;
                if (line[0] == 'c' && value == 1 && parts.Length == 1) {
                    criticalPolicy.Restore(key, true);
                    TrackCriticalKey(key);
                } else if (line[0] == 'f' && value > 0 && value <= (CycleFiredWarning | CycleFiredCritical)) {
                    if (cycleFired.Count < MaxTrackedChargingDevices) cycleFired[key] = new CycleState { Mask = value, Low = low };
                }
            }
            lastStateText = SerializeState();
        }

        static bool ParseSmall(string text, out int value) {
            value = 0;
            return text != null && text.Length > 0 && text.Length <= 3 && Int32.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        readonly List<string> criticalLatchKeys = new List<string>();
        void TrackCriticalKey(string key) {
            if (String.IsNullOrEmpty(key) || criticalLatchKeys.Contains(key)) return;
            if (criticalLatchKeys.Count >= MaxTrackedChargingDevices) criticalLatchKeys.RemoveAt(0);
            criticalLatchKeys.Add(key);
        }

        void PersistIfChanged() {
            if (statePath == null || stateWriter == null) return;
            string text = SerializeState();
            if (text == lastStateText) return;
            lastStateText = text;
            try { stateWriter(statePath, text); } catch (Exception ex) { SafeDiagnostic.Transition("battery_alert_state", "save:" + ex.GetType().Name); }
        }

        // Called on PBT_APMRESUME*. The UI keeps showing readings immediately; only alert delivery waits.
        public void NotifyResume(DateTime utcNow) {
            lock (resumeGate) resumeUtc = utcNow;
        }

        public DateTime? ResumeHoldUntil {
            get { lock (resumeGate) return resumeUtc.HasValue ? (DateTime?)(resumeUtc.Value + ResumeHold) : null; }
        }

        internal bool IsResumeHeld(BatteryView view, DateTime utcNow) {
            DateTime resumed;
            lock (resumeGate) {
                if (!resumeUtc.HasValue) return false;
                resumed = resumeUtc.Value;
                // Clock rolled back or the confirmation window has passed: stop gating.
                if (utcNow < resumed.AddSeconds(-5) || utcNow >= resumed + ResumeConfirmWindow) { resumeUtc = null; return false; }
            }
            if (utcNow < resumed + ResumeHold) return true;
            return view != null && view.ConfirmedAt != DateTime.MinValue && view.ConfirmedAt < resumed;
        }

        void UpdateCycle(string latchKey, BatteryView view) {
            if (view == null || view.Unconfirmed || view.SystemProvided || !view.Fresh || !view.Percent.HasValue) return;
            CycleState state;
            if (!cycleFired.TryGetValue(latchKey, out state)) return;
            int pct = view.Percent.Value;
            if (view.Charging || view.ExternalChargeSpike || pct >= Math.Min(100, state.Low + CycleResetMargin)) { cycleFired.Remove(latchKey); return; }
            if (pct < state.Low) state.Low = pct;
        }

        // Returns true if this severity is new for the current discharge cycle (and records it).
        bool ClaimCycle(string latchKey, int bit, int? percent) {
            CycleState state;
            if (!cycleFired.TryGetValue(latchKey, out state)) {
                if (cycleFired.Count >= MaxTrackedChargingDevices) cycleFired.Clear();
                state = new CycleState();
                cycleFired[latchKey] = state;
            }
            if (percent.HasValue && percent.Value < state.Low) state.Low = Math.Max(0, percent.Value);
            if ((state.Mask & bit) != 0) return false;
            state.Mask |= bit;
            return true;
        }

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
            // Fullscreen/Focus Assist (systemMayNotify=false) and the post-wake hold defer alerts: policies stay
            // unlatched so the alert fires on the first evaluation after the quiet period, not lost.
            bool resumeHeld = IsResumeHeld(view, utcNow);
            bool quiet = !systemMayNotify || resumeHeld;
            bool allowed = !quiet && !muted;
            // A nearly dead device still warns during a fullscreen game, but never on stale post-wake data.
            bool urgent = !allowed && !muted && !resumeHeld && UrgentMayBypassQuiet && !view.Approximate
                && view.Percent.HasValue && view.Percent.Value <= UrgentCriticalPercent;

            bool beforeWarn = warningPolicy.IsLatched(latchKey);
            bool beforeCrit = criticalPolicy.IsLatched(latchKey);
            int warnThresh = pref.EffectiveWarningThreshold(prefKey);
            bool critEnabled = pref.LowBatteryNotifications && pref.CriticalBatteryNotifications;
            int critThresh = pref.EffectiveCriticalThreshold(prefKey);
            // 4-level approximate devices only report 0/33/67/100; lift only the warning floor to 34%
            // so 33% raises a normal warning instead of staying silent until 0% or firing critical.
            if (view.Approximate && !view.ExternalChargeSpike && warnThresh < 34) warnThresh = 34;

            // Always evaluate both warning and critical latches so rearming on recharge stays consistent.
            UpdateCycle(latchKey, view);
            bool critFired = criticalPolicy.Observe(latchKey, view, (allowed || urgent) && critEnabled, critThresh);
            bool warnFired = warningPolicy.Observe(latchKey, view, allowed && pref.LowBatteryNotifications, warnThresh);
            if (criticalPolicy.IsLatched(latchKey)) TrackCriticalKey(latchKey);
            if (batch != null && (beforeWarn != warningPolicy.IsLatched(latchKey) || beforeCrit != criticalPolicy.IsLatched(latchKey))) batch.LowBatteryLatchChanged = true;
            // Hysteresis bounces (e.g. 9% -> 15% -> 9%) re-arm the latches; deliver each severity once per cycle.
            if (critFired && !ClaimCycle(latchKey, CycleFiredCritical, view.Percent)) critFired = false;
            if (warnFired && !ClaimCycle(latchKey, CycleFiredWarning, view.Percent)) warnFired = false;
            if (critFired) ClaimCycle(latchKey, CycleFiredWarning, view.Percent);
            PersistIfChanged();

            string pctLabel = safeLabel + "剩余 " + (view.Approximate ? "约" : "") + (view.Percent.HasValue ? view.Percent.Value + "%" : "--");
            if (critFired) {
                if (batch != null) {
                    batch.CriticalMessages.Add(pctLabel);
                    batch.Items.Add(new BatteryAlertItem { DeviceKey = prefKey, DisplayName = safeLabel, Severity = BatteryAlertSeverity.Critical, Percent = view.Percent, Approximate = view.Approximate, Kind = deviceKind, Provider = deviceProvider, Charging = view.Charging });
                }
                ObserveChargeTransitions(prefKey, safeLabel, view, allowed, pref, utcNow, batch, deviceKind, deviceProvider, quiet);
                return BatteryAlertSeverity.Critical;
            }
            if (warnFired) {
                if (batch != null) {
                    batch.WarningMessages.Add(pctLabel);
                    batch.Items.Add(new BatteryAlertItem { DeviceKey = prefKey, DisplayName = safeLabel, Severity = BatteryAlertSeverity.Warning, Percent = view.Percent, Approximate = view.Approximate, Kind = deviceKind, Provider = deviceProvider, Charging = view.Charging });
                }
                ObserveChargeTransitions(prefKey, safeLabel, view, allowed, pref, utcNow, batch, deviceKind, deviceProvider, quiet);
                return BatteryAlertSeverity.Warning;
            }
            return ObserveChargeTransitions(prefKey, safeLabel, view, allowed, pref, utcNow, batch, deviceKind, deviceProvider, quiet);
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
            string deviceProvider = null,
            bool quiet = false) {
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
                ObserveChargeGuard(prefKey, displayLabel, view, allowed, pref, batch, deviceKind, deviceProvider, quiet);
                return BatteryAlertSeverity.StartedCharging;
            }
            if (ObserveChargeGuard(prefKey, displayLabel, view, allowed, pref, batch, deviceKind, deviceProvider, quiet)) {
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
            string deviceProvider,
            bool quiet) {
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
                // Fullscreen/Focus Assist/post-wake: keep the reminder pending instead of consuming it silently.
                if (quiet) return false;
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
