using System;
using System.Globalization;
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
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint XInputSetState14(uint dwUserIndex, ref XINPUT_VIBRATION pVibration);

        [DllImport("xinput9_1_0.dll", EntryPoint = "XInputSetState")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint XInputSetState910(uint dwUserIndex, ref XINPUT_VIBRATION pVibration);

        const uint ERROR_SUCCESS = 0;
        const uint ERROR_DEVICE_NOT_CONNECTED = 1167;

        readonly object gate = new object();
        readonly object motorLock = new object();
        readonly Action<uint, ushort, ushort> customWriter;
        readonly Func<int, bool> customSlotConnected;
        CancellationTokenSource activeCts;
        long runGeneration;
        volatile bool disposed;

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
            if (disposed) return;
            var safe = (cfg ?? new GamepadVibrationAlertSettings()).Clone();
            safe.Normalize();
            int safePause = Math.Max(0, Math.Min(5000, pauseMs));
            ushort motor = ComputeMotorSpeed(safe.IntensityPercent);
            RunPattern(safe.PulseCount, motor, safe.DurationMs, safePause, CancellationToken.None);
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
            if (token.IsCancellationRequested || IsSuperseded(myGen)) return;
            bool[] targets = new bool[4];
            bool anyTarget = false;
            for (uint slot = 0; slot < 4; slot++) {
                if (token.IsCancellationRequested || IsSuperseded(myGen)) return;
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
                // Guarantee motors always return to zero unless a newer active generation already owns them.
                if (myGen == 0 || !IsSuperseded(myGen)) {
                    SetMotors(targets, 0, 0, myGen);
                }
            }
        }

        bool IsSuperseded(long myGen) {
            lock (gate) {
                return disposed || (myGen != 0 && myGen != runGeneration);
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
                if ((left != 0 || right != 0) && IsSuperseded(myGen)) return;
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

        static uint TryNativeFallback(uint slot, ref XINPUT_VIBRATION vibe) {
            try {
                return XInputSetState910(slot, ref vibe);
            } catch (DllNotFoundException ex) {
                SafeDiagnostic.Transition("gamepad_vibe", "xinput_missing:" + ex.GetType().Name);
                return ERROR_DEVICE_NOT_CONNECTED;
            } catch (EntryPointNotFoundException ex) {
                SafeDiagnostic.Transition("gamepad_vibe", "xinput_entry:" + ex.GetType().Name);
                return ERROR_DEVICE_NOT_CONNECTED;
            } catch (BadImageFormatException ex) {
                SafeDiagnostic.Transition("gamepad_vibe", "xinput_image:" + ex.GetType().Name);
                return ERROR_DEVICE_NOT_CONNECTED;
            }
        }

        static uint TryNativeCall(uint slot, ref XINPUT_VIBRATION vibe) {
            try {
                return XInputSetState14(slot, ref vibe);
            } catch (DllNotFoundException) {
                return TryNativeFallback(slot, ref vibe);
            } catch (EntryPointNotFoundException) {
                return TryNativeFallback(slot, ref vibe);
            } catch (BadImageFormatException) {
                return TryNativeFallback(slot, ref vibe);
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
            lock (motorLock) {
                for (uint slot = 0; slot < 4; slot++) {
                    bool connected = customSlotConnected != null ? customSlotConnected((int)slot) : ProbeXInputSlot(slot);
                    if (!connected) continue;
                    if (customWriter != null) {
                        customWriter(slot, 0, 0);
                    } else {
                        TryNativeSetState(slot, 0, 0);
                    }
                }
            }
        }
    }

    internal sealed class LowBatterySoundEngine : IDisposable {
        internal const long MaxWavBytes = 4L * 1024 * 1024;
        static readonly char[] ForbiddenWavPathChars = new[] { '<', '>', '"', '|', '?', '*' };
        readonly object playerGate = new object();
        readonly Action<string, BatteryAlertSeverity> customPlayer;
        SoundPlayer activePlayer;
        MemoryStream activeStream;
        volatile bool disposed;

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

        static bool HasUnsafePathUnicode(string text) {
            for (int i = 0; i < text.Length; i++) {
                char c = text[i];
                if (Char.IsControl(c) || c == '\u2028' || c == '\u2029') return true;
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format) return true;
                if (Char.IsHighSurrogate(c)) {
                    if (i + 1 >= text.Length || !Char.IsLowSurrogate(text[i + 1])) return true;
                    i++;
                } else if (Char.IsLowSurrogate(c)) {
                    return true;
                }
            }
            return false;
        }

        static bool IsLocalDriveRooted(string text) {
            if (text == null || text.Length < 4) return false;
            char drive = text[0];
            bool isAsciiLetter = (drive >= 'A' && drive <= 'Z') || (drive >= 'a' && drive <= 'z');
            return isAsciiLetter && text[1] == ':' && (text[2] == '\\' || text[2] == '/');
        }

        static bool TryNormalizeLocalWavPath(string path, out string fullPath) {
            fullPath = null;
            if (String.IsNullOrWhiteSpace(path)) return false;
            string trimmed = path.Trim();
            if (trimmed.Length < 8 || trimmed.Length > 260) return false;
            if (!IsLocalDriveRooted(trimmed)) return false;
            if (trimmed.IndexOf(':', 2) >= 0) return false;
            if (HasUnsafePathUnicode(trimmed)) return false;
            if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
            if (trimmed.IndexOfAny(ForbiddenWavPathChars) >= 0) return false;
            if (!trimmed.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return false;
            try {
                string resolved = Path.GetFullPath(trimmed);
                if (String.IsNullOrEmpty(resolved) || resolved.Length > 260) return false;
                if (!IsLocalDriveRooted(resolved) || resolved.IndexOf(':', 2) >= 0) return false;
                if (!resolved.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return false;
                fullPath = resolved;
                return true;
            } catch (ArgumentException ex) {
                SafeDiagnostic.Transition("low_battery_sound", "wav_path:" + ex.GetType().Name);
                return false;
            } catch (NotSupportedException ex) {
                SafeDiagnostic.Transition("low_battery_sound", "wav_path:" + ex.GetType().Name);
                return false;
            } catch (PathTooLongException ex) {
                SafeDiagnostic.Transition("low_battery_sound", "wav_path:" + ex.GetType().Name);
                return false;
            }
        }

        static bool HasUnsafeReparsePointInAncestors(string fullPath) {
            string root = Path.GetPathRoot(fullPath);
            if (String.IsNullOrEmpty(root)) return true;
            string dir = Path.GetDirectoryName(fullPath);
            if (String.IsNullOrEmpty(dir)) return true;
            string current = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string rel = dir.Length > root.Length ? dir.Substring(root.Length) : String.Empty;
            string[] segments = rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < segments.Length; i++) {
                current = current + Path.DirectorySeparatorChar + segments[i];
                if (!Directory.Exists(current)) return true;
                FileAttributes attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0 && !AdaptationEvidence.IsCloudPlaceholderReparsePoint(current)) {
                    return true;
                }
            }
            return false;
        }

        static bool HasRiffWaveHeader(byte[] bytes, int length) {
            return bytes != null && length >= 12
                && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
                && bytes[8] == (byte)'W' && bytes[9] == (byte)'A' && bytes[10] == (byte)'V' && bytes[11] == (byte)'E';
        }

        static bool TryValidateAndOptionallyReadWav(string path, bool loadAllBytes, out string resolvedPath, out byte[] wavBytes) {
            resolvedPath = null;
            wavBytes = null;
            string fullPath;
            if (!TryNormalizeLocalWavPath(path, out fullPath)) return false;
            try {
                if (HasUnsafeReparsePointInAncestors(fullPath)) return false;
                var fi = new FileInfo(fullPath);
                if (!fi.Exists || (fi.Attributes & FileAttributes.Directory) != 0) return false;
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 && !AdaptationEvidence.IsCloudPlaceholderReparsePoint(fullPath)) {
                    return false;
                }
                if (fi.Length < 44 || fi.Length > MaxWavBytes) return false;
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                    if (fs.Length < 44 || fs.Length > MaxWavBytes) return false;
                    if (!loadAllBytes) {
                        byte[] header = new byte[12];
                        int n = fs.Read(header, 0, header.Length);
                        if (!HasRiffWaveHeader(header, n)) return false;
                        resolvedPath = fullPath;
                        return true;
                    }
                    int capacity = (int)fs.Length;
                    using (var ms = new MemoryStream(capacity)) {
                        byte[] buf = new byte[8192];
                        int total = 0;
                        int read;
                        while ((read = fs.Read(buf, 0, buf.Length)) > 0) {
                            total += read;
                            if (total > MaxWavBytes) return false;
                            ms.Write(buf, 0, read);
                        }
                        if (total < 44) return false;
                        byte[] all = ms.ToArray();
                        if (!HasRiffWaveHeader(all, all.Length)) return false;
                        resolvedPath = fullPath;
                        wavBytes = all;
                        return true;
                    }
                }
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

        internal static bool IsValidWavFile(string path) {
            string ignoredPath;
            byte[] ignoredBytes;
            return TryValidateAndOptionallyReadWav(path, false, out ignoredPath, out ignoredBytes);
        }

        internal bool TriggerForBatch(BatteryAlertBatch batch, LowBatterySoundAlertSettings cfg) {
            if (disposed || batch == null || batch.Items == null || cfg == null || !cfg.Enabled) return false;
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
            if (disposed) return false;
            var safe = (cfg ?? new LowBatterySoundAlertSettings()).Clone();
            safe.Normalize();
            return Play(safe, BatteryAlertSeverity.Warning);
        }

        void DisposeActivePlayerLocked() {
            if (activePlayer != null) {
                try { activePlayer.Stop(); } catch (Exception ex) { SafeDiagnostic.Transition("low_battery_sound", "stop_prev:" + ex.GetType().Name); }
                activePlayer.Dispose();
                activePlayer = null;
            }
            if (activeStream != null) {
                activeStream.Dispose();
                activeStream = null;
            }
        }

        bool Play(LowBatterySoundAlertSettings cfg, BatteryAlertSeverity severity) {
            if (disposed || cfg == null) return false;
            string mode = LowBatterySoundAlertSettings.NormalizeMode(cfg.Mode);
            string rawPath = cfg.CustomWavPath;
            if (customPlayer != null) {
                string validatedPath = null;
                byte[] ignoredBytes;
                if (mode == "custom_wav") {
                    TryValidateAndOptionallyReadWav(rawPath, false, out validatedPath, out ignoredBytes);
                }
                if (disposed) return false;
                customPlayer(validatedPath ?? "system", severity);
                return true;
            }
            byte[] wavBytes = null;
            string ignoredResolved;
            if (mode == "custom_wav") {
                TryValidateAndOptionallyReadWav(rawPath, true, out ignoredResolved, out wavBytes);
            }
            try {
                if (wavBytes != null) {
                    lock (playerGate) {
                        if (disposed) return false;
                        DisposeActivePlayerLocked();
                        // Hold both SoundPlayer and backing MemoryStream alive while async Play() completes;
                        // reading bytes once during validation eliminates the TOCTOU window on the file path.
                        var stream = new MemoryStream(wavBytes, false);
                        var next = new SoundPlayer(stream);
                        try {
                            next.Play();
                            activePlayer = next;
                            activeStream = stream;
                        } catch {
                            next.Dispose();
                            stream.Dispose();
                            throw;
                        }
                    }
                } else {
                    lock (playerGate) {
                        if (disposed) return false;
                        if (severity == BatteryAlertSeverity.Critical) {
                            SystemSounds.Hand.Play();
                        } else {
                            SystemSounds.Exclamation.Play();
                        }
                    }
                }
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("low_battery_sound", "play_err:" + ex.GetType().Name);
                try {
                    lock (playerGate) {
                        if (disposed) return false;
                        SystemSounds.Exclamation.Play();
                    }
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
                DisposeActivePlayerLocked();
            }
        }
    }
}
