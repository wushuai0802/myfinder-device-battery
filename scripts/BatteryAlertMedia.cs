using System;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AtkBattery;

namespace AtkBatteryTray {
    // Low-battery gamepad XInput rumble & sound alert helpers (Wave A3).
    // - Both default OFF and strictly never trigger while charging (honoring BatteryNotifier +5% hysteresis).
    // - XInput rumble runs off the UI thread and ALWAYS clears both motors to 0 in a finally block.
    internal sealed class GamepadVibrationEngine : IDisposable {
        [StructLayout(LayoutKind.Sequential)]
        struct XINPUT_VIBRATION {
            public ushort wLeftMotorSpeed;
            public ushort wRightMotorSpeed;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "XInputSetState")]
        static extern uint XInputSetState14(uint dwUserIndex, ref XINPUT_VIBRATION pVibration);

        [DllImport("xinput9_1_0.dll", EntryPoint = "XInputSetState")]
        static extern uint XInputSetState910(uint dwUserIndex, ref XINPUT_VIBRATION pVibration);

        const uint ERROR_SUCCESS = 0;

        readonly object gate = new object();
        readonly object motorLock = new object();
        readonly Action<uint, ushort, ushort> customWriter;
        readonly Func<int, bool> customSlotConnected;
        CancellationTokenSource activeCts;
        long runGeneration;
        bool disposed;

        internal GamepadVibrationEngine(Action<uint, ushort, ushort> motorWriter = null, Func<int, bool> slotConnected = null) {
            customWriter = motorWriter;
            customSlotConnected = slotConnected;
        }

        internal static ushort ComputeMotorSpeed(int intensityPercent) {
            int clamped = Math.Max(10, Math.Min(100, intensityPercent));
            return (ushort)Math.Max(0, Math.Min(65535, (int)Math.Round(65535.0 * clamped / 100.0)));
        }

        internal static bool ShouldVibrateForItem(BatteryAlertItem item, GamepadVibrationAlertSettings cfg) {
            if (item == null || cfg == null || !cfg.Enabled) return false;
            if (item.Severity != BatteryAlertSeverity.Warning && item.Severity != BatteryAlertSeverity.Critical) return false;
            if (item.Charging) return false;
            return String.Equals(item.Kind, "gamepad", StringComparison.OrdinalIgnoreCase)
                || String.Equals(item.Provider, "xinput", StringComparison.OrdinalIgnoreCase);
        }

        internal bool TriggerForBatch(BatteryAlertBatch batch, GamepadVibrationAlertSettings cfg) {
            if (disposed || batch == null || batch.Items == null || cfg == null || !cfg.Enabled) return false;
            for (int i = 0; i < batch.Items.Count; i++) {
                if (ShouldVibrateForItem(batch.Items[i], cfg)) {
                    return StartPulseAsync(cfg);
                }
            }
            return false;
        }

        internal bool TestVibrate(GamepadVibrationAlertSettings cfg) {
            if (disposed) return false;
            var safe = (cfg ?? new GamepadVibrationAlertSettings()).Clone();
            safe.Normalize();
            return StartPulseAsync(safe);
        }

        internal void ExecutePulsePatternSync(GamepadVibrationAlertSettings cfg, int pauseMs = 120) {
            var safe = (cfg ?? new GamepadVibrationAlertSettings()).Clone();
            safe.Normalize();
            ushort motor = ComputeMotorSpeed(safe.IntensityPercent);
            RunPattern(safe.PulseCount, motor, safe.DurationMs, pauseMs, CancellationToken.None);
        }

        bool StartPulseAsync(GamepadVibrationAlertSettings cfg) {
            var safe = cfg.Clone();
            safe.Normalize();
            ushort motor = ComputeMotorSpeed(safe.IntensityPercent);
            CancellationTokenSource cts;
            long myGen;
            lock (gate) {
                if (disposed) return false;
                if (activeCts != null) {
                    try { activeCts.Cancel(); } catch (ObjectDisposedException) { SafeDiagnostic.Transition("gamepad_vibe", "cancel_disposed"); }
                }
                cts = new CancellationTokenSource();
                activeCts = cts;
                myGen = ++runGeneration;
            }
            CancellationToken token = cts.Token;
            Task.Factory.StartNew(delegate {
                try {
                    RunPattern(safe.PulseCount, motor, safe.DurationMs, 120, token, myGen);
                } finally {
                    lock (gate) {
                        if (Object.ReferenceEquals(activeCts, cts)) activeCts = null;
                    }
                    try { cts.Dispose(); } catch (ObjectDisposedException) { SafeDiagnostic.Transition("gamepad_vibe", "worker_cts_disposed"); }
                }
            }, CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default);
            return true;
        }

        void RunPattern(int pulses, ushort motor, int durationMs, int pauseMs, CancellationToken token, long myGen = 0) {
            bool[] targets = new bool[4];
            bool anyTarget = false;
            for (uint slot = 0; slot < 4; slot++) {
                bool connected = customSlotConnected != null ? customSlotConnected((int)slot) : ProbeXInputSlot(slot);
                targets[slot] = connected;
                if (connected) anyTarget = true;
            }
            if (!anyTarget) return;
            try {
                for (int p = 0; p < pulses; p++) {
                    if (token.IsCancellationRequested || IsSuperseded(myGen)) break;
                    SetMotors(targets, motor, motor, myGen);
                    if (WaitOrCancelled(durationMs, token)) break;
                    SetMotors(targets, 0, 0, myGen);
                    if (p < pulses - 1 && pauseMs > 0) {
                        if (WaitOrCancelled(pauseMs, token)) break;
                    }
                }
            } finally {
                // Guarantee motors always return to zero unless a newer generation already owns them.
                if (!IsSuperseded(myGen)) {
                    SetMotors(targets, 0, 0, myGen);
                }
            }
        }

        bool IsSuperseded(long myGen) {
            if (myGen == 0) return false;
            lock (gate) {
                return disposed || myGen != runGeneration;
            }
        }

        static bool WaitOrCancelled(int ms, CancellationToken token) {
            if (token.IsCancellationRequested) return true;
            try {
                return token.WaitHandle.WaitOne(ms);
            } catch (ObjectDisposedException) {
                return true;
            }
        }

        void SetMotors(bool[] targets, ushort left, ushort right, long myGen) {
            lock (motorLock) {
                if (myGen != 0 && (left != 0 || right != 0) && IsSuperseded(myGen)) return;
                for (uint slot = 0; slot < 4; slot++) {
                    if (!targets[slot]) continue;
                    if (customWriter != null) {
                        customWriter(slot, left, right);
                    } else {
                        TryNativeSetState(slot, left, right);
                    }
                }
            }
        }

        static bool ProbeXInputSlot(uint slot) {
            var zero = new XINPUT_VIBRATION { wLeftMotorSpeed = 0, wRightMotorSpeed = 0 };
            return TryNativeCall(slot, ref zero) == ERROR_SUCCESS;
        }

        static void TryNativeSetState(uint slot, ushort left, ushort right) {
            var v = new XINPUT_VIBRATION { wLeftMotorSpeed = left, wRightMotorSpeed = right };
            TryNativeCall(slot, ref v);
        }

        static uint TryNativeCall(uint slot, ref XINPUT_VIBRATION vibe) {
            try {
                return XInputSetState14(slot, ref vibe);
            } catch (DllNotFoundException) {
                try {
                    return XInputSetState910(slot, ref vibe);
                } catch (DllNotFoundException ex) {
                    SafeDiagnostic.Transition("gamepad_vibe", "xinput_missing:" + ex.GetType().Name);
                    return 1167; // ERROR_DEVICE_NOT_CONNECTED
                } catch (EntryPointNotFoundException ex) {
                    SafeDiagnostic.Transition("gamepad_vibe", "xinput_entry:" + ex.GetType().Name);
                    return 1167;
                }
            } catch (EntryPointNotFoundException) {
                try {
                    return XInputSetState910(slot, ref vibe);
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("gamepad_vibe", "xinput_fallback:" + ex.GetType().Name);
                    return 1167;
                }
            }
        }

        public void Dispose() {
            CancellationTokenSource toCancel = null;
            bool shouldStopMotors = false;
            lock (gate) {
                if (disposed) return;
                disposed = true;
                runGeneration++;
                toCancel = activeCts;
                activeCts = null;
                shouldStopMotors = toCancel != null;
            }
            if (toCancel != null) {
                try { toCancel.Cancel(); } catch (ObjectDisposedException) { SafeDiagnostic.Transition("gamepad_vibe", "dispose_cancel"); }
            }
            if (!shouldStopMotors) return;
            // Ensure no connected XInput controller is left vibrating on app exit (both real XInput and test seams).
            bool[] targets = new bool[4];
            bool anyTarget = false;
            for (uint slot = 0; slot < 4; slot++) {
                bool connected = customSlotConnected != null ? customSlotConnected((int)slot) : ProbeXInputSlot(slot);
                targets[slot] = connected;
                if (connected) anyTarget = true;
            }
            if (anyTarget) SetMotors(targets, 0, 0, 0);
        }
    }

    internal sealed class LowBatterySoundEngine : IDisposable {
        internal const long MaxWavBytes = 4L * 1024 * 1024;
        readonly object playerGate = new object();
        readonly Action<string, BatteryAlertSeverity> customPlayer;
        SoundPlayer activePlayer;
        bool disposed;

        internal LowBatterySoundEngine(Action<string, BatteryAlertSeverity> playerOverride = null) {
            customPlayer = playerOverride;
        }

        internal static bool ShouldPlayForItem(BatteryAlertItem item, LowBatterySoundAlertSettings cfg) {
            if (item == null || cfg == null || !cfg.Enabled) return false;
            if (item.Charging) return false;
            if (item.Severity == BatteryAlertSeverity.Critical) return cfg.TriggerAtCritical;
            if (item.Severity == BatteryAlertSeverity.Warning) return cfg.TriggerAtWarning;
            return false;
        }

        internal static bool IsValidWavFile(string path) {
            if (String.IsNullOrWhiteSpace(path)) return false;
            string trimmed = path.Trim();
            if (trimmed.Length < 6 || trimmed.Length > 260) return false;
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal)) return false;
            for (int i = 0; i < trimmed.Length; i++) {
                if (Char.IsControl(trimmed[i])) return false;
            }
            if (!trimmed.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return false;
            try {
                var fi = new FileInfo(trimmed);
                if (!fi.Exists || (fi.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
                if (fi.Length < 44 || fi.Length > MaxWavBytes) return false;
                byte[] header = new byte[12];
                using (var fs = File.OpenRead(trimmed)) {
                    int n = fs.Read(header, 0, header.Length);
                    if (n < 12) return false;
                }
                return header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F'
                    && header[8] == (byte)'W' && header[9] == (byte)'A' && header[10] == (byte)'V' && header[11] == (byte)'E';
            } catch (IOException ex) {
                SafeDiagnostic.Transition("low_battery_sound", "wav_io:" + ex.GetType().Name);
                return false;
            } catch (UnauthorizedAccessException ex) {
                SafeDiagnostic.Transition("low_battery_sound", "wav_auth:" + ex.GetType().Name);
                return false;
            } catch (ArgumentException ex) {
                SafeDiagnostic.Transition("low_battery_sound", "wav_path:" + ex.GetType().Name);
                return false;
            } catch (NotSupportedException ex) {
                SafeDiagnostic.Transition("low_battery_sound", "wav_path:" + ex.GetType().Name);
                return false;
            }
        }

        internal bool TriggerForBatch(BatteryAlertBatch batch, LowBatterySoundAlertSettings cfg) {
            if (batch == null || batch.Items == null || cfg == null || !cfg.Enabled) return false;
            BatteryAlertSeverity highest = BatteryAlertSeverity.None;
            for (int i = 0; i < batch.Items.Count; i++) {
                var it = batch.Items[i];
                if (!ShouldPlayForItem(it, cfg)) continue;
                if (it.Severity == BatteryAlertSeverity.Critical) {
                    highest = BatteryAlertSeverity.Critical;
                    break;
                }
                if (it.Severity == BatteryAlertSeverity.Warning) {
                    highest = BatteryAlertSeverity.Warning;
                }
            }
            if (highest == BatteryAlertSeverity.None) return false;
            return Play(cfg, highest);
        }

        internal bool TestPlay(LowBatterySoundAlertSettings cfg) {
            var safe = (cfg ?? new LowBatterySoundAlertSettings()).Clone();
            safe.Normalize();
            return Play(safe, BatteryAlertSeverity.Warning);
        }

        bool Play(LowBatterySoundAlertSettings cfg, BatteryAlertSeverity severity) {
            if (disposed) return false;
            string mode = LowBatterySoundAlertSettings.NormalizeMode(cfg.Mode);
            string wav = mode == "custom_wav" && IsValidWavFile(cfg.CustomWavPath) ? cfg.CustomWavPath.Trim() : null;
            if (customPlayer != null) {
                customPlayer(wav ?? "system", severity);
                return true;
            }
            try {
                if (wav != null) {
                    lock (playerGate) {
                        if (disposed) return false;
                        if (activePlayer != null) {
                            try { activePlayer.Stop(); } catch (Exception ex) { SafeDiagnostic.Transition("low_battery_sound", "stop_prev:" + ex.GetType().Name); }
                            activePlayer.Dispose();
                            activePlayer = null;
                        }
                        // Hold SoundPlayer alive while async Play() completes; disposed on next Play() or Dispose().
                        var next = new SoundPlayer(wav);
                        try {
                            next.Play();
                            activePlayer = next;
                        } catch {
                            next.Dispose();
                            throw;
                        }
                    }
                } else if (severity == BatteryAlertSeverity.Critical) {
                    SystemSounds.Hand.Play();
                } else {
                    SystemSounds.Exclamation.Play();
                }
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("low_battery_sound", "play_err:" + ex.GetType().Name);
                try {
                    SystemSounds.Exclamation.Play();
                    return true;
                } catch (Exception ex2) {
                    SafeDiagnostic.Transition("low_battery_sound", "fallback_err:" + ex2.GetType().Name);
                    return false;
                }
            }
        }

        public void Dispose() {
            lock (playerGate) {
                disposed = true;
                if (activePlayer != null) {
                    try { activePlayer.Stop(); } catch (Exception ex) { SafeDiagnostic.Transition("low_battery_sound", "dispose_stop:" + ex.GetType().Name); }
                    activePlayer.Dispose();
                    activePlayer = null;
                }
            }
        }
    }
}
