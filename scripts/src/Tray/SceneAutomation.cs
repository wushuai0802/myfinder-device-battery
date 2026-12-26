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
        string savedAudioOutput;
        int? savedMouseDpi;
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
                var exitAct = new SceneTransitionAction {
                    Changed = true,
                    IsRestoring = true,
                    MuteBatteryPopups = false,
                    HideDesktopOverlays = false,
                    TargetAudioOutput = activeRestoreOnExit ? savedAudioOutput : null,
                    TargetMouseDpi = activeRestoreOnExit ? savedMouseDpi : null
                };
                ResetInternal();
                return exitAct;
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

            // Entering a brand-new scene (capture restore snapshot only when entering from idle)
            if (activeSceneId == null) {
                savedAudioOutput = (currentAudioOutput == "headset" || currentAudioOutput == "speaker") ? currentAudioOutput : null;
                savedMouseDpi = currentMouseDpi;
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

        void ResetInternal() {
            activeSceneId = null;
            activeSceneName = null;
            activeWasManual = false;
            activeMutePopups = false;
            activeHideOverlays = false;
            activeRestoreOnExit = true;
            savedAudioOutput = null;
            savedMouseDpi = null;
            pendingExitSinceUtc = null;
        }
    }
}
