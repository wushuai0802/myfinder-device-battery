using System;
using System.Collections.Generic;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class SceneTransitionAction {
        internal bool Changed;
        internal string ActiveSceneId;
        internal string ActiveSceneName;
        internal string TargetAudioOutput; // null=no change, "headset"/"speaker"
        internal int? TargetMouseDpi;      // null=no change
        internal bool MuteBatteryPopups;
        internal bool HideDesktopOverlays;
        internal bool IsRestoring;
        internal bool RestoreDevices;      // only meaningful while IsRestoring: the scene allows undoing its writes
    }

    // One DPI change made by a scene. It is the only authority for undoing that change: the restore
    // goes back to this exact unit, and only while the unit still shows the value the scene wrote.
    internal sealed class SceneDpiRecord {
        internal bool Native;
        internal string DeviceKey;         // native receiver key or wireless device id
        internal string PhysicalId;
        internal string Provider;
        internal int Generation;           // native epoch or reader generation the evidence belongs to
        internal int OriginalDpi;
        internal int? OriginalStage;
        internal int WrittenDpi;
        internal int? WrittenStage;
        internal bool Confirmed;           // the device read back the scene value
        internal object Request;           // the write that is still queued or running
        internal DateTime RestoreUntilUtc = DateTime.MinValue;
        internal bool RestoreWanted { get { return RestoreUntilUtc != DateTime.MinValue; } }

        internal bool SameUnit(bool native, string deviceKey, string physicalId, string provider) {
            return Native == native && !String.IsNullOrEmpty(deviceKey)
                && String.Equals(DeviceKey, deviceKey, StringComparison.Ordinal)
                && String.Equals(PhysicalId, physicalId, StringComparison.Ordinal)
                && String.Equals(Provider, provider, StringComparison.Ordinal);
        }
        internal bool StillWritten(int? currentDpi, int? currentStage) {
            return currentDpi == WrittenDpi
                && (!WrittenStage.HasValue || !currentStage.HasValue || WrittenStage.Value == currentStage.Value);
        }
        internal bool MayRestore(bool native, string deviceKey, string physicalId, string provider, int generation, int? currentDpi, int? currentStage) {
            return Confirmed && Generation == generation && SameUnit(native, deviceKey, physicalId, provider)
                && StillWritten(currentDpi, currentStage);
        }
    }

    // Pure testable state machine for Game / Meeting / Focus automatic scene switching.
    // Includes a 3-second exit debounce so brief Alt+Tab switches never thrash audio output or mouse DPI.
    internal sealed class SceneAutomationEngine {
        internal const double ExitDebounceSeconds = 3.0;

        string activeSceneId;
        string activeSceneName;
        bool activeWasManual;
        bool activeMutePopups;
        bool activeHideOverlays;
        bool activeRestoreOnExit = true;
        // A value is remembered only when a scene really replaces it, next to the value the scene wrote.
        string savedAudioOutput, writtenAudioOutput;
        int? savedMouseDpi, writtenMouseDpi;
        DateTime? pendingExitSinceUtc;

        internal string ActiveSceneId { get { return activeSceneId; } }
        internal string ActiveSceneName { get { return activeSceneName; } }
        internal bool MuteBatteryPopups { get { return activeMutePopups; } }
        internal bool HideDesktopOverlays { get { return activeHideOverlays; } }

        internal static bool MatchesProcessList(string processList, string foregroundExeName) {
            if (String.IsNullOrWhiteSpace(processList) || String.IsNullOrWhiteSpace(foregroundExeName)) return false;
            string fg = foregroundExeName.Trim();
            string[] tokens = processList.Split(new[] { ',', ';', '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++) {
                string t = tokens[i].Trim();
                if (t.Length == 0) continue;
                if (String.Equals(t, fg, StringComparison.OrdinalIgnoreCase)) return true;
                if (!t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(t + ".exe", fg, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        internal static ScenePresetRule FindBestMatchingScene(SceneAutomationSettings cfg, string foregroundExeName, bool isFullscreen) {
            if (cfg == null || !cfg.Enabled || cfg.Presets == null || cfg.Presets.Count == 0) return null;
            // 1. Manual override takes highest priority
            if (!String.IsNullOrWhiteSpace(cfg.ActiveManualSceneId)) {
                for (int i = 0; i < cfg.Presets.Count; i++) {
                    var p = cfg.Presets[i];
                    if (p != null && String.Equals(p.Id, cfg.ActiveManualSceneId, StringComparison.OrdinalIgnoreCase)) return p;
                }
            }
            // 2. Process-specific automatic match beats generic fullscreen rule
            for (int i = 0; i < cfg.Presets.Count; i++) {
                var p = cfg.Presets[i];
                if (p == null || !p.Enabled || !p.AutoTrigger) continue;
                if (MatchesProcessList(p.ProcessNames, foregroundExeName)) return p;
            }
            // 3. Fullscreen automatic match
            if (isFullscreen) {
                for (int i = 0; i < cfg.Presets.Count; i++) {
                    var p = cfg.Presets[i];
                    if (p != null && p.Enabled && p.AutoTrigger && p.TriggerOnFullscreen) return p;
                }
            }
            return null;
        }

        internal SceneTransitionAction Evaluate(
            SceneAutomationSettings cfg,
            string foregroundExeName,
            bool isFullscreen,
            string currentAudioOutput,
            int? currentMouseDpi,
            DateTime utcNow) {
            var desired = FindBestMatchingScene(cfg, foregroundExeName, isFullscreen);
            bool desiredIsManual = desired != null && cfg != null && !String.IsNullOrWhiteSpace(cfg.ActiveManualSceneId)
                && String.Equals(desired.Id, cfg.ActiveManualSceneId, StringComparison.OrdinalIgnoreCase);

            if (desired == null) {
                if (activeSceneId == null) {
                    pendingExitSinceUtc = null;
                    return new SceneTransitionAction { Changed = false, MuteBatteryPopups = false };
                }
                // Manual deactivation exits immediately; automatic exit waits 3s to prevent Alt+Tab flicker
                if (!activeWasManual) {
                    if (!pendingExitSinceUtc.HasValue) {
                        pendingExitSinceUtc = utcNow;
                        return new SceneTransitionAction {
                            Changed = false,
                            ActiveSceneId = activeSceneId,
                            ActiveSceneName = activeSceneName,
                            MuteBatteryPopups = activeMutePopups,
                            HideDesktopOverlays = activeHideOverlays
                        };
                    }
                    if ((utcNow - pendingExitSinceUtc.Value).TotalSeconds < ExitDebounceSeconds) {
                        return new SceneTransitionAction {
                            Changed = false,
                            ActiveSceneId = activeSceneId,
                            ActiveSceneName = activeSceneName,
                            MuteBatteryPopups = activeMutePopups,
                            HideDesktopOverlays = activeHideOverlays
                        };
                    }
                }
                return ForceExit(currentAudioOutput, currentMouseDpi);
            }

            // Desired scene matches the currently active one -> cancel any pending exit
            if (String.Equals(activeSceneId, desired.Id, StringComparison.OrdinalIgnoreCase)) {
                pendingExitSinceUtc = null;
                activeWasManual = desiredIsManual;
                activeSceneName = desired.Name;
                activeMutePopups = desired.MuteBatteryPopups;
                activeHideOverlays = desired.HideDesktopOverlays;
                activeRestoreOnExit = desired.RestoreOnExit;
                return new SceneTransitionAction {
                    Changed = false,
                    ActiveSceneId = activeSceneId,
                    ActiveSceneName = activeSceneName,
                    MuteBatteryPopups = activeMutePopups,
                    HideDesktopOverlays = activeHideOverlays
                };
            }

            // Take a baseline only for what this scene changes. A value the user changed since the previous
            // scene wrote it is the user's, so it becomes the new baseline.
            if (desired.TargetAudioOutput != null) {
                bool ownsAudio = savedAudioOutput != null && currentAudioOutput == writtenAudioOutput;
                if (!ownsAudio) savedAudioOutput = (currentAudioOutput == "headset" || currentAudioOutput == "speaker")
                    && currentAudioOutput != desired.TargetAudioOutput ? currentAudioOutput : null;
                writtenAudioOutput = savedAudioOutput == null ? null : desired.TargetAudioOutput;
            }
            if (desired.TargetDpi.HasValue) {
                bool ownsDpi = savedMouseDpi.HasValue && currentMouseDpi == writtenMouseDpi;
                if (!ownsDpi) savedMouseDpi = currentMouseDpi != desired.TargetDpi ? currentMouseDpi : null;
                writtenMouseDpi = savedMouseDpi.HasValue ? desired.TargetDpi : null;
            }
            pendingExitSinceUtc = null;
            activeSceneId = desired.Id;
            activeSceneName = desired.Name;
            activeWasManual = desiredIsManual;
            activeMutePopups = desired.MuteBatteryPopups;
            activeHideOverlays = desired.HideDesktopOverlays;
            activeRestoreOnExit = desired.RestoreOnExit;
            return new SceneTransitionAction {
                Changed = true,
                ActiveSceneId = activeSceneId,
                ActiveSceneName = activeSceneName,
                TargetAudioOutput = desired.TargetAudioOutput,
                TargetMouseDpi = desired.TargetDpi,
                MuteBatteryPopups = activeMutePopups,
                HideDesktopOverlays = activeHideOverlays
            };
        }

        // Leaves the active scene now, whatever the exit debounce says. Used when the feature is switched
        // off: the watch timer is gone by then, so a pending exit would never be evaluated again.
        internal SceneTransitionAction ForceExit(string currentAudioOutput, int? currentMouseDpi) {
            if (activeSceneId == null) {
                pendingExitSinceUtc = null;
                return new SceneTransitionAction { Changed = false };
            }
            var action = new SceneTransitionAction {
                Changed = true,
                IsRestoring = true,
                RestoreDevices = activeRestoreOnExit,
                MuteBatteryPopups = false,
                HideDesktopOverlays = false,
                TargetAudioOutput = activeRestoreOnExit && savedAudioOutput != null && currentAudioOutput == writtenAudioOutput ? savedAudioOutput : null,
                TargetMouseDpi = activeRestoreOnExit && savedMouseDpi.HasValue && currentMouseDpi == writtenMouseDpi ? savedMouseDpi : null
            };
            ResetInternal();
            return action;
        }

        void ResetInternal() {
            activeSceneId = null;
            activeSceneName = null;
            activeWasManual = false;
            activeMutePopups = false;
            activeHideOverlays = false;
            activeRestoreOnExit = true;
            savedAudioOutput = null;
            writtenAudioOutput = null;
            savedMouseDpi = null;
            writtenMouseDpi = null;
            pendingExitSinceUtc = null;
        }
    }
}
