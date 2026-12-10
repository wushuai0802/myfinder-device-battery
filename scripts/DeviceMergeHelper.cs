using System;
using System.Collections.Generic;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class MergeCandidateInfo {
        internal string DeviceId;
        internal string Name;
        internal string Kind;
        internal string Transport;
        internal bool Online;
    }

    internal sealed class DuplicateOnlineMergeSuggestion {
        internal string PromptKey;
        internal string PrimaryId;
        internal string PrimaryName;
        internal string SecondaryId;
        internal string SecondaryName;
        internal string Kind;
    }

    // Pure logic for user-directed dual-connection merging (e.g. 2.4G receiver + Bluetooth).
    // Supports selecting online or offline connections, unmerging cleanly without losing separate
    // history streams, and detecting duplicate-name online pairs for a one-time gentle prompt.
    internal static class DeviceMergeHelper {
        internal const int MaxMergedPairs = 64;
        internal const int MaxDismissedPrompts = 128;

        static string CleanDisplayName(string value) {
            if (String.IsNullOrWhiteSpace(value)) return null;
            var sb = new System.Text.StringBuilder(Math.Min(128, value.Length));
            for (int i = 0; i < value.Length && sb.Length < 128; i++) {
                if (!Char.IsControl(value[i])) sb.Append(value[i]);
            }
            string cleaned = sb.ToString().Trim();
            return cleaned.Length == 0 ? null : cleaned;
        }

        internal static DeviceMergePair FindPairFor(AudioBindings pref, string deviceId, out bool isPrimary) {
            isPrimary = false;
            if (pref == null || pref.ManualMergedPairs == null || String.IsNullOrWhiteSpace(deviceId)) return null;
            string norm = AudioBindings.NormalizeDevicePreferenceKey(deviceId);
            if (norm == null) return null;
            for (int i = 0; i < pref.ManualMergedPairs.Count; i++) {
                var p = pref.ManualMergedPairs[i];
                if (p == null || String.IsNullOrEmpty(p.PrimaryId) || String.IsNullOrEmpty(p.SecondaryId)
                    || String.Equals(p.PrimaryId, p.SecondaryId, StringComparison.Ordinal)) continue;
                if (String.Equals(p.PrimaryId, norm, StringComparison.Ordinal)) {
                    isPrimary = true;
                    return p;
                }
                if (String.Equals(p.SecondaryId, norm, StringComparison.Ordinal)) {
                    isPrimary = false;
                    return p;
                }
            }
            return null;
        }

        internal static string CanonicalId(AudioBindings pref, string deviceId) {
            string norm = AudioBindings.NormalizeDevicePreferenceKey(deviceId);
            if (norm == null) return deviceId;
            bool isPrimary;
            var pair = FindPairFor(pref, norm, out isPrimary);
            return pair != null ? pair.PrimaryId : norm;
        }

        internal static string PartnerId(AudioBindings pref, string deviceId) {
            bool isPrimary;
            var pair = FindPairFor(pref, deviceId, out isPrimary);
            if (pair == null) return null;
            return isPrimary ? pair.SecondaryId : pair.PrimaryId;
        }

        internal static bool MergeDevices(AudioBindings pref, string primaryId, string secondaryId, string primaryName, string secondaryName) {
            if (pref == null) return false;
            string pid = AudioBindings.NormalizeDevicePreferenceKey(primaryId);
            string sid = AudioBindings.NormalizeDevicePreferenceKey(secondaryId);
            if (String.IsNullOrEmpty(pid) || String.IsNullOrEmpty(sid) || pid == sid) return false;
            if (pid == "empty" || sid == "empty" || pid == "native:audio" || sid == "native:audio") return false;
            if (pref.ManualMergedPairs == null) pref.ManualMergedPairs = new List<DeviceMergePair>();
            // Remove any prior membership involving either endpoint so each device belongs to at most one pair.
            pref.ManualMergedPairs.RemoveAll(delegate(DeviceMergePair p) {
                return p == null || p.PrimaryId == pid || p.SecondaryId == pid || p.PrimaryId == sid || p.SecondaryId == sid;
            });
            if (pref.ManualMergedPairs.Count >= MaxMergedPairs) return false;
            pref.ManualMergedPairs.Add(new DeviceMergePair {
                PrimaryId = pid,
                SecondaryId = sid,
                PrimaryName = CleanDisplayName(primaryName),
                SecondaryName = CleanDisplayName(secondaryName)
            });
            return true;
        }

        internal static bool UnmergeDevice(AudioBindings pref, string deviceId) {
            if (pref == null || pref.ManualMergedPairs == null) return false;
            string norm = AudioBindings.NormalizeDevicePreferenceKey(deviceId);
            if (String.IsNullOrEmpty(norm)) return false;
            int removed = pref.ManualMergedPairs.RemoveAll(delegate(DeviceMergePair p) {
                return p == null || p.PrimaryId == norm || p.SecondaryId == norm;
            });
            return removed > 0;
        }

        internal static void DismissPrompt(AudioBindings pref, string promptKey) {
            if (pref == null || String.IsNullOrWhiteSpace(promptKey)) return;
            for (int i = 0; i < promptKey.Length; i++) {
                if (Char.IsControl(promptKey[i])) return;
            }
            string key = promptKey.Trim();
            if (key.Length == 0 || key.Length > 256) return;
            if (pref.DismissedMergePromptKeys == null) pref.DismissedMergePromptKeys = new List<string>();
            for (int i = 0; i < pref.DismissedMergePromptKeys.Count; i++) {
                if (String.Equals(pref.DismissedMergePromptKeys[i], key, StringComparison.OrdinalIgnoreCase)) return;
            }
            while (pref.DismissedMergePromptKeys.Count >= MaxDismissedPrompts) {
                pref.DismissedMergePromptKeys.RemoveAt(0);
            }
            pref.DismissedMergePromptKeys.Add(key);
        }

        internal static BatteryView SelectBestView(BatteryView primary, BatteryView secondary, string displayName) {
            if (primary == null && secondary == null) return new BatteryView { Name = displayName };
            if (secondary == null) return CloneViewWithName(primary, displayName);
            if (primary == null) return CloneViewWithName(secondary, displayName);

            bool pFresh = primary.Fresh;
            bool sFresh = secondary.Fresh;
            BatteryView chosen;
            if (pFresh && !sFresh) {
                chosen = primary;
            } else if (sFresh && !pFresh) {
                chosen = secondary;
            } else if (pFresh && sFresh) {
                // Prefer direct vendor/2.4G reading over OS-cached Bluetooth property; if tied, prefer charging or newer reading.
                if (primary.SystemProvided && !secondary.SystemProvided) chosen = secondary;
                else if (!primary.SystemProvided && secondary.SystemProvided) chosen = primary;
                else if (secondary.Charging && !primary.Charging) chosen = secondary;
                else if (primary.Charging && !secondary.Charging) chosen = primary;
                else chosen = secondary.ConfirmedAt > primary.ConfirmedAt ? secondary : primary;
            } else {
                // Both offline/stale: prefer whichever carries a valid reading and newer confirmation timestamp.
                if (!primary.Percent.HasValue && secondary.Percent.HasValue) chosen = secondary;
                else if (primary.Percent.HasValue && !secondary.Percent.HasValue) chosen = primary;
                else chosen = secondary.ConfirmedAt > primary.ConfirmedAt ? secondary : primary;
            }
            return CloneViewWithName(chosen, displayName);
        }

        static BatteryView CloneViewWithName(BatteryView src, string displayName) {
            if (src == null) return new BatteryView { Name = displayName };
            return new BatteryView {
                Name = String.IsNullOrWhiteSpace(displayName) ? src.Name : displayName,
                Percent = src.Percent,
                Fresh = src.Fresh,
                Charging = src.Charging,
                WiredCharging = src.WiredCharging,
                ConfirmedAt = src.ConfirmedAt,
                Approximate = src.Approximate,
                Unconfirmed = src.Unconfirmed,
                ExternalChargeSpike = src.ExternalChargeSpike,
                SystemProvided = src.SystemProvided,
                QueriedAt = src.QueriedAt
            };
        }

        internal static DuplicateOnlineMergeSuggestion FindDuplicateOnlinePair(IList<WirelessCard> cards, AudioBindings pref) {
            if (cards == null || cards.Count < 2 || pref == null || !pref.SuggestDuplicateMerge) return null;
            var dismissed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (pref.DismissedMergePromptKeys != null) {
                for (int i = 0; i < pref.DismissedMergePromptKeys.Count; i++) {
                    if (!String.IsNullOrWhiteSpace(pref.DismissedMergePromptKeys[i])) dismissed.Add(pref.DismissedMergePromptKeys[i].Trim());
                }
            }
            for (int i = 0; i < cards.Count; i++) {
                var a = cards[i];
                if (!IsEligibleDuplicateCard(a, pref)) continue;
                string stemA = WirelessLayout.NormalizeTwinStem(a.Name);
                if (stemA.Length < 3) continue;
                for (int j = i + 1; j < cards.Count; j++) {
                    var b = cards[j];
                    if (!IsEligibleDuplicateCard(b, pref)) continue;
                    if (String.Equals(a.Id, b.Id, StringComparison.Ordinal)) continue;
                    if (!String.Equals(a.Kind ?? "device", b.Kind ?? "device", StringComparison.OrdinalIgnoreCase)) continue;
                    if (WirelessLayout.NormalizeTwinStem(b.Name) != stemA) continue;
                    string promptKey = (a.Kind ?? "device").ToLowerInvariant() + ":" + stemA;
                    if (dismissed.Contains(promptKey)) continue;
                    // Prefer direct (non-SystemProvided) connection as PrimaryId.
                    bool swap = a.Battery != null && a.Battery.SystemProvided && (b.Battery == null || !b.Battery.SystemProvided);
                    var pri = swap ? b : a;
                    var sec = swap ? a : b;
                    return new DuplicateOnlineMergeSuggestion {
                        PromptKey = promptKey,
                        PrimaryId = pri.Id,
                        PrimaryName = pri.Name,
                        SecondaryId = sec.Id,
                        SecondaryName = sec.Name,
                        Kind = pri.Kind ?? "device"
                    };
                }
            }
            return null;
        }

        static bool IsEligibleDuplicateCard(WirelessCard card, AudioBindings pref) {
            if (card == null || card.AudioOnly || card.Hidden || card.Id == "empty") return false;
            if (card.Battery == null || !card.Battery.Fresh) return false;
            bool unused;
            if (FindPairFor(pref, card.Id, out unused) != null) return false;
            return true;
        }
    }
}
