using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class MotionTactileTests {
    static int failures;
    static int checks;

    static void Check(bool condition, string message) {
        checks++;
        if (!condition) {
            failures++;
            Console.WriteLine("FAIL " + message);
        }
    }

    static Control FindByName(Control root, string name) {
        if (root == null) return null;
        if (root.Name == name) return root;
        foreach (Control child in root.Controls) {
            var found = FindByName(child, name);
            if (found != null) return found;
        }
        return null;
    }

    static SupporterBadgeInfo MakeBadge(string tierCode) {
        return new SupporterBadgeInfo(
            "Tester-" + tierCode,
            tierCode == "founder" ? "crown" : "star",
            tierCode,
            tierCode,
            "2026-12-25");
    }

    static void ResetIsolatedTrial(string trialPath) {
        try { if (!String.IsNullOrEmpty(trialPath) && File.Exists(trialPath)) File.Delete(trialPath); } catch (IOException) { }
        SupporterTrialManager.ResetMemoryAnchorsForTests();
        SupporterTrialManager.ResetCacheForTests();
    }

    static void TestSettingsPersistenceAndNormalization(string tempDir) {
        var origPref = DeviceSettings.Current.Clone();
        try {
            var def = new AudioBindings();
            Check(def.VisualTactileMode == "standard", "default VisualTactileMode is standard");
            Check(!def.EnableMicroSounds, "default EnableMicroSounds is false");

            Check(AudioBindings.NormalizeVisualTactileMode("MINIMAL") == "minimal", "normalize minimal");
            Check(AudioBindings.NormalizeVisualTactileMode("Vivid") == "vivid", "normalize vivid");
            Check(AudioBindings.NormalizeVisualTactileMode("invalid_mode") == "standard", "normalize invalid -> standard");
            Check(AudioBindings.NormalizeVisualTactileMode(null) == "standard", "normalize null -> standard");

            string cfgPath = Path.Combine(tempDir, "wp09-settings.json");
            var pref = new AudioBindings {
                VisualTactileMode = "vivid",
                EnableMicroSounds = true,
                EnableMicroAnimations = true
            };
            DeviceSettings.SaveBindings(cfgPath, pref);
            var loaded = DeviceSettings.LoadBindings(cfgPath);
            Check(loaded.VisualTactileMode == "vivid", "VisualTactileMode round-trips through JSON");
            Check(loaded.EnableMicroSounds, "EnableMicroSounds round-trips through JSON");

            // Minimal mode disables SharedMotionDriver.MotionEnabled and reduces PopupPages transitions
            var minPref = new AudioBindings { VisualTactileMode = "minimal", EnableMicroAnimations = true, ReducedMotion = false };
            DeviceSettings.UseTransientConfiguration(minPref);
            Check(!SharedMotionDriver.MotionEnabled, "minimal mode disables SharedMotionDriver.MotionEnabled");
            Check(!VisualTactilePolicy.AreMicroAnimationsEnabled(minPref), "minimal mode disables unified micro animations");
            if (PopupPages.ReducedOverride == null) {
                Check(VisualTactilePolicy.AreTransitionsReduced(minPref), "minimal mode reduces unified transitions");
            }

            // ReducedMotion overrides VisualTactileMode=vivid for unified policy
            var reducedVividPref = new AudioBindings { VisualTactileMode = "vivid", EnableMicroAnimations = true, ReducedMotion = true };
            Check(!VisualTactilePolicy.AreMicroAnimationsEnabled(reducedVividPref), "ReducedMotion disables unified micro animations even in vivid mode");
            Check(VisualTactilePolicy.AreTransitionsReduced(reducedVividPref), "ReducedMotion reduces unified transitions even in vivid mode");

            var stdPref = new AudioBindings { VisualTactileMode = "standard", EnableMicroAnimations = true, ReducedMotion = false };
            DeviceSettings.UseTransientConfiguration(stdPref);
            if (!PopupPages.Reduced && !VisualDesign.HighContrast) {
                Check(SharedMotionDriver.MotionEnabled, "standard mode enables SharedMotionDriver.MotionEnabled");
                Check(VisualTactilePolicy.AreMicroAnimationsEnabled(stdPref), "standard mode enables unified micro animations");
            }

            // Malformed JSON field types do not break settings load
            string malformedPath = Path.Combine(tempDir, "wp09-malformed.json");
            File.WriteAllText(malformedPath, "{\"SchemaVersion\":1,\"VisualTactileMode\":999,\"EnableMicroSounds\":\"yes\"}");
            var recovered = DeviceSettings.LoadBindings(malformedPath);
            Check(recovered.VisualTactileMode == "standard" && !recovered.EnableMicroSounds,
                "malformed VisualTactileMode/EnableMicroSounds recover safely to defaults");

            Console.WriteLine("PASS settings persistence & normalization");
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void TestPcmMicroSoundEngineAndGuardrails(string tempDir) {
        var origPref = DeviceSettings.Current.Clone();
        var prevFsOverride = TactileMicroSoundEngine.FullscreenExclusiveDetectorOverride;
        var prevPlayObserver = TactileMicroSoundEngine.PlayObserverOverride;
        string prevTrialPath = SupporterTrialManager.TrialFilePathOverride;
        string trialPath = Path.Combine(tempDir, "trial-pcm.dat");
        try {
            SupporterTrialManager.TrialFilePathOverride = trialPath;
            ResetIsolatedTrial(trialPath);

            var all = TactileMicroSoundEngine.GenerateAllBytes();
            Check(all.Count == 5, "synthesizes all 5 tactile waveforms");
            int totalBytes = TactileMicroSoundEngine.TotalCachedBytes;
            Console.WriteLine("INFO TactileMicroSoundEngine.TotalCachedBytes = " + totalBytes + " bytes (limit " + TactileMicroSoundEngine.MaxTotalCachedBytes + ")");
            Check(totalBytes > 4000 && totalBytes < TactileMicroSoundEngine.MaxTotalCachedBytes,
                "total cached PCM bytes < 30720 (" + totalBytes + ")");

            int sum = 0;
            foreach (var kv in all) {
                byte[] wav = kv.Value;
                sum += wav.Length;
                Check(wav.Length > 44, kv.Key + " has payload beyond 44-byte header");
                Check(wav[0] == (byte)'R' && wav[1] == (byte)'I' && wav[2] == (byte)'F' && wav[3] == (byte)'F'
                    && wav[8] == (byte)'W' && wav[9] == (byte)'A' && wav[10] == (byte)'V' && wav[11] == (byte)'E',
                    kv.Key + " has valid RIFF/WAVE header");
                short audioFmt = BitConverter.ToInt16(wav, 20);
                short channels = BitConverter.ToInt16(wav, 22);
                int sampleRate = BitConverter.ToInt32(wav, 24);
                short bits = BitConverter.ToInt16(wav, 34);
                int dataLen = BitConverter.ToInt32(wav, 40);
                Check(audioFmt == 1 && channels == 1 && sampleRate == 22050 && bits == 16 && dataLen == wav.Length - 44,
                    kv.Key + " is valid 22050Hz 16-bit mono PCM");
                int peak = 0;
                for (int off = 44; off + 1 < wav.Length; off += 2) {
                    int amp = Math.Abs((int)BitConverter.ToInt16(wav, off));
                    if (amp > peak) peak = amp;
                }
                Check(peak > 1500, kv.Key + " has non-silent synthesized waveform (peak=" + peak + ")");
            }
            Check(sum == totalBytes, "GenerateAllBytes sum matches TotalCachedBytes");

            var played = new List<TactileSoundId>();
            TactileMicroSoundEngine.PlayObserverOverride = delegate(TactileSoundId id, byte[] wav) {
                played.Add(id);
            };
            TactileMicroSoundEngine.FullscreenExclusiveDetectorOverride = delegate { return false; };

            var pref = new AudioBindings {
                VisualTactileMode = "vivid",
                EnableMicroAnimations = true,
                EnableMicroSounds = true,
                ReducedMotion = false
            };
            DeviceSettings.UseTransientConfiguration(pref);

            // Guardrail 1: EnableMicroSounds = false -> muted
            pref.EnableMicroSounds = false;
            Check(!TactileMicroSoundEngine.TryPlay(TactileSoundId.Click, pref, null, false), "muted when EnableMicroSounds is false");

            // Guardrail 2: minimal mode -> muted even with EnableMicroSounds = true
            pref.EnableMicroSounds = true;
            pref.VisualTactileMode = "minimal";
            Check(!TactileMicroSoundEngine.TryPlay(TactileSoundId.Click, pref, MakeBadge("founder"), false), "minimal mode 100% mutes micro sounds");

            // Guardrail 3: ReducedMotion -> muted
            pref.VisualTactileMode = "vivid";
            pref.ReducedMotion = true;
            DeviceSettings.UseTransientConfiguration(pref);
            Check(!TactileMicroSoundEngine.TryPlay(TactileSoundId.Click, pref, MakeBadge("founder"), false), "ReducedMotion 100% mutes micro sounds");

            // Guardrail 4: Fullscreen exclusive -> 100% muted
            pref.ReducedMotion = false;
            DeviceSettings.UseTransientConfiguration(pref);
            TactileMicroSoundEngine.FullscreenExclusiveDetectorOverride = delegate { return true; };
            Check(!TactileMicroSoundEngine.TryPlay(TactileSoundId.Click, pref, MakeBadge("founder"), false), "fullscreen exclusive 100% mutes micro sounds");

            // Entitlement gating across all 4 tiers
            TactileMicroSoundEngine.FullscreenExclusiveDetectorOverride = delegate { return false; };
            if (!PopupPages.Reduced && !VisualDesign.HighContrast) {
                played.Clear();
                Check(TactileMicroSoundEngine.TryPlay(TactileSoundId.Click, pref, null, false), "free plays Click");
                Check(!TactileMicroSoundEngine.TryPlay(TactileSoundId.CeramicDetent, pref, null, false), "free blocked from CeramicDetent");
                Check(!TactileMicroSoundEngine.TryPlay(TactileSoundId.MuteThud, pref, MakeBadge("supporter"), false), "supporter blocked from MuteThud");
                Check(TactileMicroSoundEngine.TryPlay(TactileSoundId.CeramicDetent, pref, MakeBadge("coffee"), false), "coffee unlocks CeramicDetent");
                Check(TactileMicroSoundEngine.TryPlay(TactileSoundId.MuteThud, pref, MakeBadge("coffee"), false), "coffee unlocks MuteThud");
                Check(!TactileMicroSoundEngine.TryPlay(TactileSoundId.GlassDrop, pref, MakeBadge("coffee"), false), "coffee blocked from GlassDrop");
                Check(!TactileMicroSoundEngine.TryPlay(TactileSoundId.MechLock, pref, MakeBadge("coffee"), false), "coffee blocked from MechLock");
                Check(TactileMicroSoundEngine.TryPlay(TactileSoundId.GlassDrop, pref, MakeBadge("founder"), false), "founder unlocks GlassDrop");
                Check(TactileMicroSoundEngine.TryPlay(TactileSoundId.MechLock, pref, MakeBadge("founder"), false), "founder unlocks MechLock");
                Check(played.Count == 5, "exactly 5 entitled sounds observed");

                // Fallback plays Click for free when requesting CeramicDetent
                played.Clear();
                Check(TactileMicroSoundEngine.TryPlayWithFallback(TactileSoundId.CeramicDetent, TactileSoundId.Click, pref, null, false),
                    "TryPlayWithFallback falls back to Click for free user");
                Check(played.Count == 1 && played[0] == TactileSoundId.Click, "fallback emitted Click");
            }

            Console.WriteLine("PASS PCM micro sound engine (<30 KB) & mute guardrails");
        } finally {
            TactileMicroSoundEngine.FullscreenExclusiveDetectorOverride = prevFsOverride;
            TactileMicroSoundEngine.PlayObserverOverride = prevPlayObserver;
            SupporterTrialManager.TrialFilePathOverride = prevTrialPath;
            ResetIsolatedTrial(trialPath);
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void TestFourTierEntitlementsAndTrialIsolation(string tempDir) {
        string prevTrialPath = SupporterTrialManager.TrialFilePathOverride;
        string trialPath = Path.Combine(tempDir, "trial-tier.dat");
        try {
            SupporterTrialManager.TrialFilePathOverride = trialPath;
            ResetIsolatedTrial(trialPath);

            var freeBadge = (SupporterBadgeInfo)null;
            var supBadge = MakeBadge("supporter");
            var cofBadge = MakeBadge("coffee");
            var fndBadge = MakeBadge("founder");

            Check(VisualTactilePolicy.PermanentRank(freeBadge) == SupporterEntitlements.RankFree, "free rank == 0");
            Check(VisualTactilePolicy.PermanentRank(supBadge) == SupporterEntitlements.RankSupporter, "supporter rank == 1");
            Check(VisualTactilePolicy.PermanentRank(cofBadge) == SupporterEntitlements.RankCoffee, "coffee rank == 2");
            Check(VisualTactilePolicy.PermanentRank(fndBadge) == SupporterEntitlements.RankFounder, "founder rank == 3");

            Check(!VisualTactilePolicy.CanPersistMode("vivid", freeBadge), "free cannot persist vivid");
            Check(VisualTactilePolicy.CanPersistMode("standard", freeBadge), "free can persist standard");
            Check(VisualTactilePolicy.CanPersistMode("minimal", freeBadge), "free can persist minimal");
            Check(VisualTactilePolicy.CanPersistMode("vivid", supBadge), "supporter can persist vivid");

            Check(!VisualTactilePolicy.CanUseChargingPulse(freeBadge, false), "free has no charging pulse");
            Check(VisualTactilePolicy.CanUseChargingPulse(supBadge, false), "supporter unlocks charging pulse");
            Check(!VisualTactilePolicy.CanUseChargingParticles(supBadge, false), "supporter has no particle stream");
            Check(VisualTactilePolicy.CanUseChargingParticles(cofBadge, false), "coffee unlocks particle stream");
            Check(!VisualTactilePolicy.CanUseFounderFullChargeFireworks(cofBadge, false), "coffee has no founder fireworks");
            Check(VisualTactilePolicy.CanUseFounderFullChargeFireworks(fndBadge, false), "founder unlocks 18K gold fireworks");

            // Trial experience allows temporary vivid/particles/fireworks WITHOUT unlocking permanent ownership
            string trialMsg;
            bool started = SupporterTrialManager.TryStartTrial("gold", out trialMsg);
            Check(started && SupporterTrialManager.IsTrialActive, "isolated trial starts cleanly in temp directory");
            Check(VisualTactilePolicy.CanExperienceMode("vivid", freeBadge, true), "trial allows temporary vivid experience");
            Check(VisualTactilePolicy.CanUseChargingParticles(freeBadge, true), "trial allows temporary charging particles");
            Check(VisualTactilePolicy.CanUseFounderFullChargeFireworks(freeBadge, true), "trial allows temporary founder fireworks");
            Check(!VisualTactilePolicy.CanPersistMode("vivid", freeBadge), "trial NEVER elevates permanent vivid persistence");
            Check(VisualTactilePolicy.PermanentRank(freeBadge) == SupporterEntitlements.RankFree, "trial NEVER elevates PermanentRank");

            ResetIsolatedTrial(trialPath);
            Check(!SupporterTrialManager.IsTrialActive, "trial cleaned up");
            Check(!VisualTactilePolicy.CanExperienceMode("vivid", freeBadge, true), "free reverts after trial ends");

            Console.WriteLine("PASS 4-tier entitlements & isolated trial non-persistence");
        } finally {
            SupporterTrialManager.TrialFilePathOverride = prevTrialPath;
            ResetIsolatedTrial(trialPath);
        }
    }

    static void TestXiaXiaControlsAndHonorDialog() {
        var origPref = DeviceSettings.Current.Clone();
        var prevPlayObserver = TactileMicroSoundEngine.PlayObserverOverride;
        var prevFsOverride = TactileMicroSoundEngine.FullscreenExclusiveDetectorOverride;
        try {
            TactileMicroSoundEngine.FullscreenExclusiveDetectorOverride = delegate { return false; };
            var observedSounds = new List<TactileSoundId>();
            TactileMicroSoundEngine.PlayObserverOverride = delegate(TactileSoundId id, byte[] wav) { observedSounds.Add(id); };

            var pref = new AudioBindings { VisualTactileMode = "standard", EnableMicroAnimations = true, EnableMicroSounds = true, ReducedMotion = false };
            DeviceSettings.UseTransientConfiguration(pref);
            var pal = ThemePalette.Current(true);

            // 1. 33-slider-snap: ONLY DPI stages & LowBatteryThreshold; drag previews only, release commits ONCE
            bool threwOnInvalidPurpose = false;
            try {
                using (var bad = new MagneticSnapSlider((MagneticSnapPurpose)99, new[] { 0, 50, 100 }, 50, "%", pal, true, 1f)) { }
            } catch (ArgumentOutOfRangeException) {
                threwOnInvalidPurpose = true;
            }
            Check(threwOnInvalidPurpose, "MagneticSnapSlider rejects non-DPI/threshold purposes (volume excluded)");

            float nearStop = MagneticSnapSlider.ComputeMagneticVisualRatio(0.06f, 5);
            Check(nearStop < 0.06f && nearStop >= 0f, "33-slider-snap magnetically pulls near-stop position toward detent 0");

            var dpiSlider = new MagneticSnapSlider(MagneticSnapPurpose.DpiStage, new[] { 400, 800, 1600, 3200 }, 800, " DPI", pal, true, 1f);
            using (dpiSlider) {
                var previews = new List<int>();
                var commits = new List<int>();
                dpiSlider.PreviewChanged += delegate(object s, int val) { previews.Add(val); };
                dpiSlider.Committed += delegate(object s, int val) { commits.Add(val); };

                dpiSlider.SimulateDragStart(0.33f);
                dpiSlider.SimulateDragToRatio(0.66f); // 1600
                dpiSlider.SimulateDragToRatio(1.00f); // 3200
                dpiSlider.SimulateDragToRatio(0.00f); // 400
                dpiSlider.SimulateDragToRatio(0.66f); // 1600
                Check(previews.Count >= 3, "drag emits live preview changes (" + previews.Count + ")");
                Check(commits.Count == 0, "drag NEVER commits before mouse release");
                Check(dpiSlider.CommittedValue == 800 && dpiSlider.PreviewValue == 1600, "committed value unchanged during drag");

                dpiSlider.SimulateDragRelease();
                Check(commits.Count == 1 && commits[0] == 1600 && dpiSlider.CommittedValue == 1600,
                    "release commits exactly once with snapped stop value");

                // P2-3: cancel on capture/focus loss does NOT commit and restores preview to committed value
                commits.Clear();
                dpiSlider.SimulateDragStart(0.66f);
                dpiSlider.SimulateDragToRatio(1.00f); // preview 3200
                Check(dpiSlider.PreviewValue == 3200 && dpiSlider.CommittedValue == 1600, "drag preview moved to 3200 before cancel");
                dpiSlider.SimulateDragCancel();
                Check(commits.Count == 0 && !dpiSlider.IsDragging && dpiSlider.PreviewValue == 1600 && dpiSlider.CommittedValue == 1600,
                    "P2-3 drag cancel on focus/capture loss never commits and snaps preview back to committed stop");

                // P2-3: keyboard input is ignored while dragging
                dpiSlider.SimulateDragStart(0.66f);
                var keyDownMethod = typeof(MagneticSnapSlider).GetMethod("OnKeyDown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                keyDownMethod.Invoke(dpiSlider, new object[] { new KeyEventArgs(Keys.Right) });
                Check(commits.Count == 0 && dpiSlider.CommittedValue == 1600, "P2-3 keyboard submission ignored while dragging");

                // P2-3: MouseUp resamples release coordinate before committing once
                var mouseUpMethod = typeof(MagneticSnapSlider).GetMethod("OnMouseUp", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                mouseUpMethod.Invoke(dpiSlider, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 200, 16, 0) });
                Check(commits.Count == 1 && commits[0] == 3200 && dpiSlider.CommittedValue == 3200,
                    "P2-3 MouseUp resamples release X coordinate before committing once (" + (commits.Count > 0 ? commits[0].ToString() : "none") + ")");
            }

            // 2. 26-switch-apple: press micro-stretch & minimal-mode zero-idle
            using (var toggle = new ControlCenterToggle(pal, true, 1f)) {
                DeviceSettings.UseTransientConfiguration(new AudioBindings { VisualTactileMode = "minimal", EnableMicroAnimations = false });
                toggle.SimulatePressStateForTest(true);
                Check(!toggle.IsAnimating, "ControlCenterToggle has zero motion subscription in minimal mode");
                toggle.SimulatePressStateForTest(false);
                Check(toggle.KnobStretchPixels < 0.01f, "ControlCenterToggle stretch snaps to 0 on release in minimal mode");
            }

            // 2b. ControlCenterSegments: hover pill and ink fade together and snap without a live handle
            DeviceSettings.UseTransientConfiguration(pref);
            using (var seg = new ControlCenterSegments(new[] { "A", "B", "C" }, 0, null, pal, SystemFonts.MessageBoxFont, SystemFonts.MessageBoxFont, 1f)) {
                var segRects = (RectangleF[])typeof(ControlCenterSegments).GetField("rects", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(seg);
                var segOnMove = typeof(ControlCenterSegments).GetMethod("OnMouseMove", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var segOnLeave = typeof(ControlCenterSegments).GetMethod("OnMouseLeave", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Check(seg.HoverProgressForTest(0) == 0f && seg.HoverProgressForTest(1) == 0f, "segmented hover starts at rest");
                int cx = (int)Math.Round(segRects[1].X + segRects[1].Width / 2f);
                int cy = (int)Math.Round(segRects[1].Y + segRects[1].Height / 2f);
                segOnMove.Invoke(seg, new object[] { new MouseEventArgs(MouseButtons.None, 0, cx, cy, 0) });
                Check(Math.Abs(seg.HoverProgressForTest(1) - 1f) < 0.001f && seg.HoverProgressForTest(0) == 0f, "segment hover snaps to the discrete state without a live handle");
                Check(seg.SelectedIndex == 0, "hovering a segment never changes selection");
                segOnLeave.Invoke(seg, new object[] { EventArgs.Empty });
                Check(seg.HoverProgressForTest(1) == 0f, "segment hover clears on leave");
                segOnMove.Invoke(seg, new object[] { new MouseEventArgs(MouseButtons.None, 0, cx, cy, 0) });
                seg.Enabled = false;
                Check(seg.HoverProgressForTest(1) == 0f, "disabling segments clears hover progress");
            }

            // 3. 28-volume-braun: damped mute sink & recovery + P1-6 non-optimistic click & readback update
            DeviceSettings.UseTransientConfiguration(pref);
            using (var muteBtn = new BraunTactileMuteButton("麦克风开", false, pal, true, 1f)) {
                int toggleCalls = 0;
                muteBtn.MutedToggled += delegate { toggleCalls++; };
                muteBtn.SimulatePressForTest(true);
                Check(muteBtn.PressDepthPixels >= 1.5f, "BraunTactileMuteButton sinks under press");
                muteBtn.SimulatePressForTest(false);
                Check(muteBtn.PressDepthPixels <= 0.1f, "BraunTactileMuteButton recovers on release");
                // P1-6: clicking must NOT optimistically flip Muted; enters Pending until real readback arrives
                muteBtn.SimulateClickForTest();
                Check(!muteBtn.Muted && muteBtn.Pending && toggleCalls == 1,
                    "P1-6 BraunTactileMuteButton does not optimistically flip Muted on click and enters Pending waiting state");
                // Real audio readback confirms mute
                muteBtn.ApplyConfirmedState(true, "已静音");
                Check(muteBtn.Muted && !muteBtn.Pending && muteBtn.Text == "已静音",
                    "P1-6 real audio readback clears Pending and updates Muted/Text");
                // Disabled button ignores clicks
                muteBtn.Enabled = false;
                muteBtn.SimulateClickForTest();
                Check(toggleCalls == 1 && !muteBtn.Pending, "P1-6 disabled BraunTactileMuteButton ignores clicks");
                using (var bmp = new Bitmap(120, 40)) {
                    muteBtn.DrawToBitmap(bmp, new Rectangle(0, 0, muteBtn.Width, muteBtn.Height));
                }
            }

            // 4. 21-diffuse-pass: SupporterHonorDialog 3D parallax + coffee/founder sheen + immediate stop-clock on leave/blur
            using (var coffeeDlg = new SupporterHonorDialog(pal, true, 1f, MakeBadge("coffee"), true, null, null, null)) {
                Check(coffeeDlg.EffectiveHoloTierRank == SupporterEntitlements.RankCoffee, "coffee honor card gets silver-gold holo rank");
            }
            using (var founderDlg = new SupporterHonorDialog(pal, true, 1f, MakeBadge("founder"), true, null, null, null)) {
                Check(founderDlg.EffectiveHoloTierRank == SupporterEntitlements.RankFounder, "founder honor card gets 18K gold crown holo rank");
                founderDlg.SimulatePointerHover(0.8f, -0.5f);
                if (!PopupPages.Reduced && !VisualDesign.HighContrast) {
                    Check(Math.Abs(founderDlg.CurrentTiltX) > 0.1f || founderDlg.IsAnimating, "focused hover activates 3D tilt");
                }
                founderDlg.SimulatePointerLeave();
                Check(!founderDlg.IsAnimating && founderDlg.CurrentTiltX == 0f && founderDlg.CurrentTiltY == 0f,
                    "pointer leave immediately stops honor card timer (0% CPU)");

                founderDlg.TriggerCardCelebration(new PointF(80f, 80f));
                founderDlg.SimulateFocusLost();
                Check(!founderDlg.IsAnimating && founderDlg.ActiveParticleCount == 0 && !founderDlg.IsDialogFocused,
                    "focus lost immediately stops timer and clears particles (0% CPU)");
            }

            Console.WriteLine("PASS XiaXia tactile widgets (33-slider-snap, 26-switch-apple, 28-volume-braun, 21-diffuse-pass)");
        } finally {
            TactileMicroSoundEngine.PlayObserverOverride = prevPlayObserver;
            TactileMicroSoundEngine.FullscreenExclusiveDetectorOverride = prevFsOverride;
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void TestDesktopWidgetFreezeAndMicroAnimRender(string tempDir) {
        var origPref = DeviceSettings.Current.Clone();
        string prevTrialPath = SupporterTrialManager.TrialFilePathOverride;
        string trialPath = Path.Combine(tempDir, "trial-widget.dat");
        try {
            SupporterTrialManager.TrialFilePathOverride = trialPath;
            ResetIsolatedTrial(trialPath);

            var pref = new AudioBindings {
                VisualTactileMode = "vivid",
                EnableMicroAnimations = true,
                EnableMicroSounds = false,
                ReducedMotion = false
            };
            DeviceSettings.UseTransientConfiguration(pref);

            var entries = new List<DesktopWidgetEntry> {
                new DesktopWidgetEntry { Id = "mouse:1", Name = "ATK A9", Kind = "mouse", Percent = 14, Fresh = true, Charging = true, Subtitle = "充电中" },
                new DesktopWidgetEntry { Id = "kb:1", Name = "G98 Pro", Kind = "keyboard", Percent = 100, Fresh = true, Charging = true, Subtitle = "已充满" }
            };
            var audio = new DesktopWidgetAudioState { SpeakerAvailable = true, HeadsetAvailable = true, MicrophoneAvailable = true, MicrophoneMuted = false, ActiveOutput = "speaker" };
            var micro = new DesktopWidgetMicroAnimState();
            micro.RecordEntries(entries, 0, true);
            micro.TriggerFirstAdapted("mouse:1", 100, true);

            var pal = ThemePalette.Current(true);
            var cfg = new DesktopWidgetSettings { Style = "capsule", BackgroundOpacityPercent = 100 };
            using (var bmp = new Bitmap(320, 260))
            using (var g = Graphics.FromImage(bmp)) {
                foreach (string mode in VisualTactilePolicy.AllModes) {
                    pref.VisualTactileMode = mode;
                    DeviceSettings.UseTransientConfiguration(pref);
                    DesktopWidgetRenderer.Paint(g, new SizeF(180, 38), entries, pal, true, cfg, false, false, false, audio, DesktopWidgetExpandedHit.Empty, false, null, "tricolor", micro, 500, 0f);
                    DesktopWidgetRenderer.Paint(g, new SizeF(254, 220), entries, pal, true, cfg, true, false, false, audio, DesktopWidgetExpandedHit.Empty, false, null, "tricolor", micro, 500, 1.5f);
                }
            }

            // Fullscreen freeze test on DesktopWidgetForm
            pref.VisualTactileMode = "standard";
            DeviceSettings.UseTransientConfiguration(pref);
            var owner = new TrayContext(false,
                delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 80, TimestampUtc = DateTime.UtcNow } }; },
                delegate(int st) { return new DpiConfig(); },
                null, null, false, null, null, null, null, null, null, null, null,
                delegate(AudioBindings s) { DeviceSettings.UseTransientConfiguration(s); });
            try {
                using (var widget = new DesktopWidgetForm(owner)) {
                    // P2-5: unsettled micMutePressDepth keeps shared micro-animation alive across SyncMicroAnimations
                    var depthField = typeof(DesktopWidgetForm).GetField("micMutePressDepth", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    var syncMicroMethod = typeof(DesktopWidgetForm).GetMethod("SyncMicroAnimations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    var spring = (SpringChannel)depthField.GetValue(widget);
                    spring.Snap(1f);
                    spring.SetTarget(0f, true);
                    syncMicroMethod.Invoke(widget, new object[] { entries });
                    if (!PopupPages.Reduced && !VisualDesign.HighContrast) {
                        Check(widget.MicroAnimTimerRunning, "P2-5 SyncMicroAnimations keeps shared motion alive while micMutePressDepth is unsettled");
                    }
                    spring.Snap(0f);

                    widget.ApplyFullscreenFreezeForTest(true);
                    Check(widget.IsMicroAnimationFrozen, "DesktopWidgetForm reports frozen during fullscreen");
                    Check(!widget.MicroAnimTimerRunning, "DesktopWidgetForm stops micro-anim timer during fullscreen (0% CPU)");
                    widget.NotifyFirstAdapted("mouse:1");
                    Check(!widget.MicroAnimTimerRunning, "NotifyFirstAdapted stays 100% frozen while fullscreen");
                }

                // Settings page wires all WP-09 controls and blocks over-tier vivid persistence for free user
                owner.ShowControlCenter(ControlCenterPage.Settings);
                var cc = owner.ActiveControlCenter;
                Check(cc != null, "ControlCenterForm opened on Settings");
                if (cc != null) {
                    Check(FindByName(cc, "VisualTactileModeSegments") != null, "Settings exposes VisualTactileModeSegments");
                    Check(FindByName(cc, "EnableMicroSoundsToggle") != null, "Settings exposes EnableMicroSoundsToggle");
                    Check(FindByName(cc, "LowBatteryThresholdSnapSlider") != null, "Settings exposes LowBatteryThresholdSnapSlider");
                    var micBtn = FindByName(cc, "BraunMicMuteButton");
                    Check(micBtn != null && !micBtn.Enabled, "P1-6 Settings disables BraunMicMuteButton when no microphone is available");
                    Check(FindByName(cc, "AllowCompanionAudioControlToggle") != null, "P1-1 Settings exposes AllowCompanionAudioControlToggle");
                    Check(FindByName(cc, "MicroSoundPreview_Click") != null, "Settings exposes MicroSoundPreview_Click");
                    cc.Close();
                }
            } finally {
                owner.Dispose();
            }

            // MicroAnimationEngine founder full-charge fireworks render smoke
            using (var bmp = new Bitmap(260, 40))
            using (var g = Graphics.FromImage(bmp)) {
                MicroAnimationEngine.DrawSupporterChargePulse(g, new RectangleF(10, 8, 18, 18), 420.0, Color.FromArgb(52, 211, 153), 1f);
                MicroAnimationEngine.DrawFounderGoldFireworks(g, 24f, 20f, 12f, 0.45f, 1f);
            }

            Console.WriteLine("PASS DesktopWidget fullscreen freeze, Settings UI wiring & 4-tier micro-anim rendering");
        } finally {
            SupporterTrialManager.TrialFilePathOverride = prevTrialPath;
            ResetIsolatedTrial(trialPath);
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void TestThirdPartyNoticesAndPackageScript(string repoRoot) {
        if (String.IsNullOrEmpty(repoRoot)) return;
        string noticesPath = Path.Combine(repoRoot, "THIRD_PARTY_NOTICES.md");
        string pkgPath = Path.Combine(repoRoot, "scripts\\Package.ps1");
        Check(File.Exists(noticesPath), "THIRD_PARTY_NOTICES.md exists");
        if (File.Exists(noticesPath)) {
            string text = File.ReadAllText(noticesPath);
            Check(text.IndexOf("xiaxia-motion/xiaxia-motion-library", StringComparison.OrdinalIgnoreCase) >= 0,
                "THIRD_PARTY_NOTICES.md attributes xiaxia-motion/xiaxia-motion-library");
            Check(text.IndexOf("MIT", StringComparison.Ordinal) >= 0 && text.IndexOf("AGPL-3.0", StringComparison.Ordinal) >= 0,
                "THIRD_PARTY_NOTICES.md notes MIT attribution within AGPL-3.0 project");
        }
        Check(File.Exists(pkgPath), "scripts/Package.ps1 exists");
        if (File.Exists(pkgPath)) {
            string pkg = File.ReadAllText(pkgPath);
            Check(pkg.IndexOf("THIRD_PARTY_NOTICES.md", StringComparison.Ordinal) >= 0,
                "Package.ps1 includes THIRD_PARTY_NOTICES.md in release stage & manifest check");
        }
        Console.WriteLine("PASS MIT attribution notice & Package.ps1 verification");
    }

    [STAThread]
    static int Main(string[] args) {
        string tempDir = args.Length > 0 && !String.IsNullOrWhiteSpace(args[0])
            ? Path.Combine(args[0], "wp09-motion-tactile-" + Guid.NewGuid().ToString("N"))
            : Path.Combine(Path.GetTempPath(), "wp09-motion-tactile-" + Guid.NewGuid().ToString("N"));
        string repoRoot = args.Length > 1 ? args[1] : Directory.GetCurrentDirectory();
        Directory.CreateDirectory(tempDir);
        string prevDataDir = DeviceSettings.DataDirectoryOverride;
        DeviceSettings.DataDirectoryOverride = tempDir;
        try {
            TestSettingsPersistenceAndNormalization(tempDir);
            TestPcmMicroSoundEngineAndGuardrails(tempDir);
            TestFourTierEntitlementsAndTrialIsolation(tempDir);
            TestXiaXiaControlsAndHonorDialog();
            TestDesktopWidgetFreezeAndMicroAnimRender(tempDir);
            TestThirdPartyNoticesAndPackageScript(repoRoot);
        } finally {
            DeviceSettings.DataDirectoryOverride = prevDataDir;
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch (IOException) { }
        }
        Console.WriteLine("MotionTactileTests: " + (checks - failures) + "/" + checks + " passed, " + failures + " failed.");
        return failures == 0 ? 0 : 1;
    }
}
