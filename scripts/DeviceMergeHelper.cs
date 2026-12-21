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
        internal bool BothOnline = true;
    }

    // Pure logic for user-directed dual-connection merging (e.g. 2.4G receiver + Bluetooth).
    // Supports selecting online or offline connections, unmerging cleanly without losing separate
    // history streams, and detecting duplicate-name online pairs for a one-time gentle prompt.
    internal static class DeviceMergeHelper {
        internal const int MaxMergedPairs = 64;
        internal const int MaxDismissedPrompts = 64;
        internal const int MaxDismissedPromptKeyLength = 96;
        internal const int MaxEndpointKeyLength = 64;

        static bool IsBidiOrSeparator(char c) {
            return c == '\u061C' || c == '\u200E' || c == '\u200F' || c == '\u2028' || c == '\u2029'
                || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069');
        }

        static bool IsValidMergeEndpointKey(string normalizedKey) {
            if (String.IsNullOrEmpty(normalizedKey) || normalizedKey.Length > MaxEndpointKeyLength) return false;
            if (normalizedKey == "empty" || normalizedKey == "native:audio") return false;
            for (int i = 0; i < normalizedKey.Length; i++) {
                if (Char.IsControl(normalizedKey[i]) || IsBidiOrSeparator(normalizedKey[i])) return false;
            }
            return true;
        }

        static string TruncateSurrogateSafe(string value, int maxLen) {
            if (String.IsNullOrEmpty(value) || value.Length <= maxLen) return value;
            int take = maxLen;
            if (take > 0 && Char.IsHighSurrogate(value[take - 1])) take--;
            return value.Substring(0, take).TrimEnd();
        }

        static string CleanDisplayName(string value) {
            if (String.IsNullOrWhiteSpace(value)) return null;
            var sb = new System.Text.StringBuilder(Math.Min(128, value.Length));
            for (int i = 0; i < value.Length && sb.Length < 128; i++) {
                char c = value[i];
                if (Char.IsControl(c) || IsBidiOrSeparator(c)) continue;
                if (Char.IsHighSurrogate(c)) {
                    if (i + 1 < value.Length && Char.IsLowSurrogate(value[i + 1])) {
                        if (sb.Length + 2 > 128) break;
                        sb.Append(c);
                        sb.Append(value[i + 1]);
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

        internal static DeviceMergePair FindPairFor(AudioBindings pref, string deviceId, out bool isPrimary) {
            isPrimary = false;
            if (pref == null || pref.ManualMergedPairs == null || String.IsNullOrWhiteSpace(deviceId)) return null;
            string norm = AudioBindings.NormalizeDevicePreferenceKey(deviceId);
            if (!IsValidMergeEndpointKey(norm)) return null;
            for (int i = 0; i < pref.ManualMergedPairs.Count; i++) {
                var p = pref.ManualMergedPairs[i];
                if (p == null) continue;
                string pp = AudioBindings.NormalizeDevicePreferenceKey(p.PrimaryId);
                string ps = AudioBindings.NormalizeDevicePreferenceKey(p.SecondaryId);
                if (!IsValidMergeEndpointKey(pp) || !IsValidMergeEndpointKey(ps)
                    || String.Equals(pp, ps, StringComparison.Ordinal)) continue;
                if (String.Equals(pp, norm, StringComparison.Ordinal)) {
                    isPrimary = true;
                    return p;
                }
                if (String.Equals(ps, norm, StringComparison.Ordinal)) {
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
            if (pair == null) return norm;
            return AudioBindings.NormalizeDevicePreferenceKey(pair.PrimaryId) ?? norm;
        }

        internal static string PartnerId(AudioBindings pref, string deviceId) {
            bool isPrimary;
            var pair = FindPairFor(pref, deviceId, out isPrimary);
            if (pair == null) return null;
            return AudioBindings.NormalizeDevicePreferenceKey(isPrimary ? pair.SecondaryId : pair.PrimaryId);
        }

        internal static bool MergeDevices(AudioBindings pref, string primaryId, string secondaryId, string primaryName, string secondaryName) {
            if (pref == null) return false;
            string pid = AudioBindings.NormalizeDevicePreferenceKey(primaryId);
            string sid = AudioBindings.NormalizeDevicePreferenceKey(secondaryId);
            if (!IsValidMergeEndpointKey(pid) || !IsValidMergeEndpointKey(sid) || pid == sid) return false;
            if (pref.ManualMergedPairs == null) pref.ManualMergedPairs = new List<DeviceMergePair>();
            // Remove any prior membership involving either endpoint so each device belongs to at most one pair.
            pref.ManualMergedPairs.RemoveAll(delegate(DeviceMergePair p) {
                if (p == null) return true;
                string pp = AudioBindings.NormalizeDevicePreferenceKey(p.PrimaryId);
                string ps = AudioBindings.NormalizeDevicePreferenceKey(p.SecondaryId);
                return pp == pid || ps == pid || pp == sid || ps == sid;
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
            bool matched = false;
            pref.ManualMergedPairs.RemoveAll(delegate(DeviceMergePair p) {
                if (p == null) return true;
                string pp = AudioBindings.NormalizeDevicePreferenceKey(p.PrimaryId);
                string ps = AudioBindings.NormalizeDevicePreferenceKey(p.SecondaryId);
                if (pp == norm || ps == norm) {
                    matched = true;
                    return true;
                }
                return false;
            });
            return matched;
        }

        internal static void DismissPrompt(AudioBindings pref, string promptKey) {
            if (pref == null || String.IsNullOrWhiteSpace(promptKey)) return;
            for (int i = 0; i < promptKey.Length; i++) {
                if (Char.IsControl(promptKey[i]) || IsBidiOrSeparator(promptKey[i])) return;
            }
            string key = TruncateSurrogateSafe(promptKey.Trim(), MaxDismissedPromptKeyLength);
            if (String.IsNullOrEmpty(key)) return;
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
                // Prefer valid percentage, then direct vendor/2.4G reading over OS-cached Bluetooth, then charging, then newer confirmation/query timestamp.
                if (!primary.Percent.HasValue && secondary.Percent.HasValue) chosen = secondary;
                else if (primary.Percent.HasValue && !secondary.Percent.HasValue) chosen = primary;
                else if (primary.SystemProvided && !secondary.SystemProvided) chosen = secondary;
                else if (!primary.SystemProvided && secondary.SystemProvided) chosen = primary;
                else if (secondary.Charging && !primary.Charging) chosen = secondary;
                else if (primary.Charging && !secondary.Charging) chosen = primary;
                else if (secondary.ConfirmedAt != primary.ConfirmedAt) chosen = secondary.ConfirmedAt > primary.ConfirmedAt ? secondary : primary;
                else chosen = secondary.QueriedAt > primary.QueriedAt ? secondary : primary;
            } else {
                // Both offline/stale: prefer whichever carries a valid reading and newer confirmation/query timestamp.
                if (!primary.Percent.HasValue && secondary.Percent.HasValue) chosen = secondary;
                else if (primary.Percent.HasValue && !secondary.Percent.HasValue) chosen = primary;
                else if (secondary.ConfirmedAt != primary.ConfirmedAt) chosen = secondary.ConfirmedAt > primary.ConfirmedAt ? secondary : primary;
                else chosen = secondary.QueriedAt > primary.QueriedAt ? secondary : primary;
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
                    if (!String.IsNullOrWhiteSpace(pref.DismissedMergePromptKeys[i])) {
                        dismissed.Add(TruncateSurrogateSafe(pref.DismissedMergePromptKeys[i].Trim(), MaxDismissedPromptKeyLength));
                    }
                }
            }
            for (int i = 0; i < cards.Count; i++) {
                var a = cards[i];
                if (!IsEligibleDuplicateCard(a, pref)) continue;
                string normA = AudioBindings.NormalizeDevicePreferenceKey(a.Id);
                string stemA = WirelessLayout.NormalizeTwinStem(a.Name);
                if (stemA.Length < 3) continue;
                for (int j = i + 1; j < cards.Count; j++) {
                    var b = cards[j];
                    if (!IsEligibleDuplicateCard(b, pref)) continue;
                    string normB = AudioBindings.NormalizeDevicePreferenceKey(b.Id);
                    if (String.Equals(normA, normB, StringComparison.Ordinal)) continue;
                    if (!String.Equals(a.Kind ?? "device", b.Kind ?? "device", StringComparison.OrdinalIgnoreCase)) continue;
                    if (WirelessLayout.NormalizeTwinStem(b.Name) != stemA) continue;
                    string promptKey = TruncateSurrogateSafe((a.Kind ?? "device").ToLowerInvariant() + ":" + stemA, MaxDismissedPromptKeyLength);
                    if (dismissed.Contains(promptKey)) continue;
                    // Prefer direct (non-SystemProvided) connection as PrimaryId.
                    bool swap = a.Battery != null && a.Battery.SystemProvided && (b.Battery == null || !b.Battery.SystemProvided);
                    var pri = swap ? b : a;
                    var sec = swap ? a : b;
                    return new DuplicateOnlineMergeSuggestion {
                        PromptKey = promptKey,
                        PrimaryId = swap ? normB : normA,
                        PrimaryName = pri.Name,
                        SecondaryId = swap ? normA : normB,
                        SecondaryName = sec.Name,
                        Kind = pri.Kind ?? "device"
                    };
                }
            }
            return null;
        }

        static string StemForCrossTransport(string rawName) {
            if (String.IsNullOrWhiteSpace(rawName)) return "";
            string s = rawName.ToLowerInvariant();
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\([0-9a-f]{4}:[0-9a-f]{4}\)", " ");
            s = System.Text.RegularExpressions.Regex.Replace(s, @"(?<![a-z0-9])(2\.4\s*ghz|2\.4g|bluetooth|ble|bt|wireless|wired|dongle|receiver|usb|无线|有线|蓝牙|接收器)(?![a-z0-9])", " ");
            return WirelessLayout.NormalizeTwinStem(s);
        }

        internal static DuplicateOnlineMergeSuggestion FindDuplicateDevicePair(IList<WirelessCard> cards, AudioBindings pref) {
            var bothOnline = FindDuplicateOnlinePair(cards, pref);
            if (bothOnline != null) {
                bothOnline.BothOnline = true;
                return bothOnline;
            }
            if (cards == null || cards.Count < 2 || pref == null || !pref.SuggestDuplicateMerge) return null;
            var dismissed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (pref.DismissedMergePromptKeys != null) {
                for (int i = 0; i < pref.DismissedMergePromptKeys.Count; i++) {
                    if (!String.IsNullOrWhiteSpace(pref.DismissedMergePromptKeys[i])) {
                        dismissed.Add(TruncateSurrogateSafe(pref.DismissedMergePromptKeys[i].Trim(), MaxDismissedPromptKeyLength));
                    }
                }
            }
            for (int i = 0; i < cards.Count; i++) {
                var a = cards[i];
                if (!IsEligibleDuplicateCardAllowOffline(a, pref)) continue;
                string normA = AudioBindings.NormalizeDevicePreferenceKey(a.Id);
                string stemA = StemForCrossTransport(a.Name);
                if (stemA.Length < 3) continue;
                for (int j = i + 1; j < cards.Count; j++) {
                    var b = cards[j];
                    if (!IsEligibleDuplicateCardAllowOffline(b, pref)) continue;
                    // Exactly one online and one offline cached card from distinct transports
                    bool aFresh = a.Battery.Fresh;
                    bool bFresh = b.Battery.Fresh;
                    if (aFresh == bFresh) continue;
                    string normB = AudioBindings.NormalizeDevicePreferenceKey(b.Id);
                    if (String.Equals(normA, normB, StringComparison.Ordinal)) continue;
                    if (!String.Equals(a.Kind ?? "device", b.Kind ?? "device", StringComparison.OrdinalIgnoreCase)) continue;
                    if (StemForCrossTransport(b.Name) != stemA) continue;
                    if (!HasDistinctTransportSource(a, b)) continue;
                    string promptKey = TruncateSurrogateSafe((a.Kind ?? "device").ToLowerInvariant() + ":" + stemA, MaxDismissedPromptKeyLength);
                    if (dismissed.Contains(promptKey)) continue;
                    // Prefer the currently online card (and non-SystemProvided if ever equal) as PrimaryId
                    bool swap = !aFresh && bFresh;
                    var pri = swap ? b : a;
                    var sec = swap ? a : b;
                    return new DuplicateOnlineMergeSuggestion {
                        PromptKey = promptKey,
                        PrimaryId = swap ? normB : normA,
                        PrimaryName = pri.Name,
                        SecondaryId = swap ? normA : normB,
                        SecondaryName = sec.Name,
                        Kind = pri.Kind ?? "device",
                        BothOnline = false
                    };
                }
            }
            return null;
        }

        static bool HasDistinctTransportSource(WirelessCard a, WirelessCard b) {
            if (a == null || b == null || a.Battery == null || b.Battery == null) return false;
            if (a.Battery.SystemProvided != b.Battery.SystemProvided) return true;
            bool aNative = a.NativeMouse || a.NativeHeadset;
            bool bNative = b.NativeMouse || b.NativeHeadset;
            if (aNative != bNative) return true;
            string pA = a.Device != null ? (a.Device.Provider ?? "") : "";
            string pB = b.Device != null ? (b.Device.Provider ?? "") : "";
            if (!String.Equals(pA, pB, StringComparison.OrdinalIgnoreCase)) return true;
            string tA = a.Device != null ? (a.Device.Transport ?? "") : "";
            string tB = b.Device != null ? (b.Device.Transport ?? "") : "";
            return !String.IsNullOrEmpty(tA) && !String.IsNullOrEmpty(tB) && !String.Equals(tA, tB, StringComparison.OrdinalIgnoreCase);
        }

        static bool IsEligibleDuplicateCardAllowOffline(WirelessCard card, AudioBindings pref) {
            if (card == null || card.AudioOnly || card.ShowcaseAudio || card.Hidden) return false;
            string normId = AudioBindings.NormalizeDevicePreferenceKey(card.Id);
            if (!IsValidMergeEndpointKey(normId)) return false;
            if (AudioBindings.IsShowcaseDeviceKey(normId)) return false;
            if (card.Battery == null) return false;
            bool unused;
            if (FindPairFor(pref, normId, out unused) != null) return false;
            return true;
        }

        static bool IsEligibleDuplicateCard(WirelessCard card, AudioBindings pref) {
            if (card == null || card.AudioOnly || card.Hidden) return false;
            string normId = AudioBindings.NormalizeDevicePreferenceKey(card.Id);
            if (!IsValidMergeEndpointKey(normId)) return false;
            if (card.Battery == null || !card.Battery.Fresh) return false;
            bool unused;
            if (FindPairFor(pref, normId, out unused) != null) return false;
            return true;
        }
    }
}
