using System;
using System.Collections.Generic;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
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
                if (c == '\u061C' || c == '\u200E' || c == '\u200F' || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069')) return true;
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
                var fi = new FileInfo(fullPath);
                if (!fi.Exists || (fi.Attributes & FileAttributes.Directory) != 0) return false;
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 && !AdaptationEvidence.IsCloudPlaceholderReparsePoint(fullPath)) {
                    return false;
                }
                if (fi.Length < 44 || fi.Length > MaxWavBytes) return false;
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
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

    internal enum TactileSoundId {
        Click = 0,
        CeramicDetent = 1,
        MuteThud = 2,
        GlassDrop = 3,
        MechLock = 4
    }

    // Pure in-memory 16-bit mono PCM tactile micro-sound synthesizer (< 30 KB total across all 5 waveforms).
    // Zero external .wav assets; auto-mutes under minimal mode, reduced motion, high contrast, or fullscreen apps/games.
    internal sealed class TactileMicroSoundEngine : IDisposable {
        internal const int SampleRate = 22050;
        internal const short BitsPerSample = 16;
        internal const short Channels = 1;
        internal const int MaxTotalCachedBytes = 30720;

        static readonly TactileSoundId[] AllIds = new[] {
            TactileSoundId.Click,
            TactileSoundId.CeramicDetent,
            TactileSoundId.MuteThud,
            TactileSoundId.GlassDrop,
            TactileSoundId.MechLock
        };

        static readonly object CacheGate = new object();
        static Dictionary<TactileSoundId, byte[]> cachedWavs;
        static int totalCachedBytes;
        static readonly TactileMicroSoundEngine SharedInstance = new TactileMicroSoundEngine();
        static bool exitHooked;

        readonly object playerGate = new object();
        SoundPlayer activePlayer;
        MemoryStream activeStream;
        volatile bool disposed;

        internal static Func<bool> FullscreenExclusiveDetectorOverride { get; set; }
        internal static Action<TactileSoundId, byte[]> PlayObserverOverride { get; set; }

        internal static TactileMicroSoundEngine Shared { get { return SharedInstance; } }

        internal static int RequiredRank(TactileSoundId id) {
            if (id == TactileSoundId.GlassDrop || id == TactileSoundId.MechLock) return SupporterEntitlements.RankFounder;
            if (id == TactileSoundId.CeramicDetent || id == TactileSoundId.MuteThud) return SupporterEntitlements.RankCoffee;
            return SupporterEntitlements.RankFree;
        }

        internal static string DisplayName(TactileSoundId id) {
            switch (id) {
                case TactileSoundId.CeramicDetent: return "博朗陶瓷拨盘棘轮"; // hygiene:allow-cjk
                case TactileSoundId.MuteThud: return "静音键阻尼落音"; // hygiene:allow-cjk
                case TactileSoundId.GlassDrop: return "水滴玻璃提示音"; // hygiene:allow-cjk
                case TactileSoundId.MechLock: return "机械落锁大师音"; // hygiene:allow-cjk
                default: return "基础轻触音"; // hygiene:allow-cjk
            }
        }

        static void EnsureCache() {
            if (cachedWavs != null) return;
            lock (CacheGate) {
                if (cachedWavs != null) return;
                var map = new Dictionary<TactileSoundId, byte[]>(AllIds.Length);
                int sum = 0;
                for (int i = 0; i < AllIds.Length; i++) {
                    byte[] wav = SynthesizeWav(AllIds[i]);
                    map[AllIds[i]] = wav;
                    sum += wav.Length;
                }
                cachedWavs = map;
                totalCachedBytes = sum;
                if (!exitHooked) {
                    exitHooked = true;
                    Application.ApplicationExit += delegate { SharedInstance.Dispose(); };
                }
            }
        }

        internal static int TotalCachedBytes {
            get {
                EnsureCache();
                return totalCachedBytes;
            }
        }

        internal static Dictionary<TactileSoundId, byte[]> GenerateAllBytes() {
            EnsureCache();
            var copy = new Dictionary<TactileSoundId, byte[]>(cachedWavs.Count);
            foreach (var kv in cachedWavs) {
                byte[] buf = new byte[kv.Value.Length];
                Buffer.BlockCopy(kv.Value, 0, buf, 0, buf.Length);
                copy[kv.Key] = buf;
            }
            return copy;
        }

        internal static byte[] GetWavBytes(TactileSoundId id) {
            EnsureCache();
            byte[] wav;
            return cachedWavs.TryGetValue(id, out wav) ? wav : cachedWavs[TactileSoundId.Click];
        }

        static double DeterministicNoise(int index, uint seed) {
            uint x = (uint)index * 374761393u + seed * 668265263u;
            x = (x ^ (x >> 13)) * 1274126177u;
            x ^= (x >> 16);
            return ((x & 0xFFFFu) / 32767.5) - 1.0;
        }

        static byte[] SynthesizeWav(TactileSoundId id) {
            int durationMs;
            switch (id) {
                case TactileSoundId.Click: durationMs = 38; break;
                case TactileSoundId.CeramicDetent: durationMs = 62; break;
                case TactileSoundId.MuteThud: durationMs = 95; break;
                case TactileSoundId.GlassDrop: durationMs = 165; break;
                case TactileSoundId.MechLock: durationMs = 125; break;
                default: durationMs = 38; break;
            }
            int sampleCount = Math.Max(64, (SampleRate * durationMs) / 1000);
            int dataBytes = sampleCount * 2;
            byte[] wav = new byte[44 + dataBytes];

            // Standard RIFF/WAVE 16-bit mono PCM header (44 bytes)
            wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
            WriteInt32LE(wav, 4, 36 + dataBytes);
            wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';
            wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
            WriteInt32LE(wav, 16, 16); // PCM fmt chunk size
            WriteInt16LE(wav, 20, 1);  // AudioFormat = 1 (PCM)
            WriteInt16LE(wav, 22, Channels);
            WriteInt32LE(wav, 24, SampleRate);
            WriteInt32LE(wav, 28, SampleRate * Channels * (BitsPerSample / 8));
            WriteInt16LE(wav, 32, (short)(Channels * (BitsPerSample / 8)));
            WriteInt16LE(wav, 34, BitsPerSample);
            wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
            WriteInt32LE(wav, 40, dataBytes);

            double fadeOutSamples = Math.Max(16.0, SampleRate * 0.0025);
            double phaseAcc = 0.0;

            for (int i = 0; i < sampleCount; i++) {
                double t = i / (double)SampleRate;
                double s = 0.0;
                if (id == TactileSoundId.Click) {
                    // Crisp tactile switch click: dual-mode decaying sine + 2ms micro impulse
                    double attack = Math.Min(1.0, t / 0.0008);
                    double env = Math.Exp(-t * 115.0);
                    double imp = Math.Exp(-t * 420.0) * DeterministicNoise(i, 11u) * 0.28;
                    s = attack * ((Math.Sin(2.0 * Math.PI * 1850.0 * t) * 0.62
                        + Math.Sin(2.0 * Math.PI * 3420.0 * t) * 0.28) * env + imp);
                    s *= 0.62;
                } else if (id == TactileSoundId.CeramicDetent) {
                    // Braun ceramic dial ratchet: bright ceramic resonance + warm housing body + subtle 13ms double-tick
                    double env1 = Math.Exp(-t * 88.0);
                    double body = Math.Sin(2.0 * Math.PI * 960.0 * t) * Math.Exp(-t * 68.0) * 0.34;
                    double ceramic = (Math.Sin(2.0 * Math.PI * 2920.0 * t) * 0.56
                        + Math.Sin(2.0 * Math.PI * 5180.0 * t) * 0.24) * env1;
                    double bounce = 0.0;
                    if (t >= 0.013) {
                        double tb = t - 0.013;
                        bounce = Math.Sin(2.0 * Math.PI * 3350.0 * tb) * Math.Exp(-tb * 155.0) * 0.26;
                    }
                    double snap = Math.Exp(-t * 520.0) * DeterministicNoise(i, 29u) * 0.20;
                    s = (body + ceramic + bounce + snap) * 0.66;
                } else if (id == TactileSoundId.MuteThud) {
                    // Braun mute key damped thud: downward pitch sweep membrane thump + muted housing click
                    double freq = 78.0 + 128.0 * Math.Exp(-t * 52.0);
                    phaseAcc += 2.0 * Math.PI * freq / SampleRate;
                    double envLow = Math.Min(1.0, t / 0.0025) * Math.Exp(-t * 36.0);
                    double thump = Math.Sin(phaseAcc) * envLow * 0.85;
                    double shell = Math.Sin(2.0 * Math.PI * 430.0 * t) * Math.Exp(-t * 95.0) * 0.25;
                    double tap = Math.Exp(-t * 320.0) * DeterministicNoise(i, 47u) * 0.14;
                    s = (thump + shell + tap) * 0.72;
                } else if (id == TactileSoundId.GlassDrop) {
                    // Founder crystalline water-drop glass chime: rising droplet chirp + airy glass partials
                    double dropFreq = 680.0 + 820.0 * (1.0 - Math.Exp(-t * 28.0));
                    phaseAcc += 2.0 * Math.PI * dropFreq / SampleRate;
                    double envDrop = Math.Min(1.0, t / 0.004) * Math.Exp(-t * 24.0);
                    double envGlass = Math.Min(1.0, t / 0.002) * Math.Exp(-t * 17.0);
                    double droplet = Math.Sin(phaseAcc) * envDrop * 0.56;
                    double chime = (Math.Sin(2.0 * Math.PI * 2217.0 * t) * 0.34
                        + Math.Sin(2.0 * Math.PI * 3520.0 * t) * 0.16) * envGlass;
                    s = (droplet + chime) * 0.64;
                } else {
                    // Founder master mechanical lock: two-stage precision bolt detent (0ms + 38ms latch seat)
                    double stage1 = (Math.Sin(2.0 * Math.PI * 2580.0 * t) * 0.50
                        + Math.Sin(2.0 * Math.PI * 4420.0 * t) * 0.25
                        + DeterministicNoise(i, 73u) * 0.22) * Math.Exp(-t * 120.0);
                    double stage2 = 0.0;
                    if (t >= 0.038) {
                        double t2 = t - 0.038;
                        double boltLow = Math.Sin(2.0 * Math.PI * 245.0 * t2) * Math.Exp(-t2 * 44.0) * 0.58;
                        double boltMid = Math.Sin(2.0 * Math.PI * 1480.0 * t2) * Math.Exp(-t2 * 64.0) * 0.42;
                        double boltHi = Math.Sin(2.0 * Math.PI * 3140.0 * t2) * Math.Exp(-t2 * 96.0) * 0.24;
                        double boltClick = DeterministicNoise(i, 97u) * Math.Exp(-t2 * 380.0) * 0.24;
                        stage2 = Math.Min(1.0, t2 / 0.0012) * (boltLow + boltMid + boltHi + boltClick);
                    }
                    s = (stage1 + stage2) * 0.66;
                }

                // Smooth tail fade-out prevents end-of-buffer DC click
                int rem = sampleCount - 1 - i;
                if (rem < fadeOutSamples) {
                    s *= rem / fadeOutSamples;
                }

                double clamped = Math.Max(-0.98, Math.Min(0.98, s));
                short pcm = (short)Math.Round(clamped * 32767.0);
                WriteInt16LE(wav, 44 + i * 2, pcm);
            }
            return wav;
        }

        static void WriteInt32LE(byte[] buf, int offset, int value) {
            buf[offset] = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
            buf[offset + 2] = (byte)((value >> 16) & 0xFF);
            buf[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        static void WriteInt16LE(byte[] buf, int offset, short value) {
            buf[offset] = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
        }

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetForegroundWindow();

        internal static bool IsFullscreenExclusiveActive() {
            var ov = FullscreenExclusiveDetectorOverride;
            if (ov != null) return ov();
            try {
                IntPtr fgHwnd = GetForegroundWindow();
                Screen targetScreen = fgHwnd != IntPtr.Zero ? Screen.FromHandle(fgHwnd) : Screen.PrimaryScreen;
                var snap = DesktopDisplayWatch.Capture(targetScreen ?? Screen.PrimaryScreen);
                if (snap == null) return true;
                if (snap.NotificationState == 2 || snap.NotificationState == 3 || snap.NotificationState == 4) return true;
                var obs = DesktopDisplayWatch.Evaluate(snap);
                return obs == DisplayObstruction.Fullscreen || obs == DisplayObstruction.UncertainFullscreen;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("tactile_sound", "fs_detect_err:" + ex.GetType().Name);
                return true;
            }
        }

        internal static bool CanPlay(TactileSoundId id, AudioBindings pref, SupporterBadgeInfo badge, bool allowTrialExperience = true) {
            if (pref == null || !pref.EnableMicroSounds) return false;
            if (AudioBindings.NormalizeVisualTactileMode(pref.VisualTactileMode) == VisualTactilePolicy.ModeMinimal) return false;
            if (!pref.EnableMicroAnimations) return false;
            if (PopupPages.Reduced || VisualDesign.HighContrast) return false;
            if (IsFullscreenExclusiveActive()) return false;
            return VisualTactilePolicy.EffectiveRank(badge, allowTrialExperience) >= RequiredRank(id);
        }

        internal static bool TryPlay(TactileSoundId id, AudioBindings pref = null, SupporterBadgeInfo badge = null, bool allowTrialExperience = true) {
            AudioBindings cur = pref ?? DeviceSettings.Current;
            SupporterBadgeInfo curBadge = badge ?? (cur != null ? SupporterBadgeVerifier.ResolveActive(cur) : null);
            return SharedInstance.PlayInternal(id, cur, curBadge, allowTrialExperience);
        }

        internal static bool TryPlayWithFallback(TactileSoundId preferred, TactileSoundId fallback, AudioBindings pref = null, SupporterBadgeInfo badge = null, bool allowTrialExperience = true) {
            AudioBindings cur = pref ?? DeviceSettings.Current;
            SupporterBadgeInfo curBadge = badge ?? (cur != null ? SupporterBadgeVerifier.ResolveActive(cur) : null);
            if (CanPlay(preferred, cur, curBadge, allowTrialExperience)) {
                return SharedInstance.PlayInternal(preferred, cur, curBadge, allowTrialExperience);
            }
            if (preferred != fallback && CanPlay(fallback, cur, curBadge, allowTrialExperience)) {
                return SharedInstance.PlayInternal(fallback, cur, curBadge, allowTrialExperience);
            }
            return false;
        }

        internal bool PlayInternal(TactileSoundId id, AudioBindings pref, SupporterBadgeInfo badge, bool allowTrialExperience = true) {
            if (disposed || !CanPlay(id, pref, badge, allowTrialExperience)) return false;
            byte[] wav = GetWavBytes(id);
            var observer = PlayObserverOverride;
            if (observer != null) {
                observer(id, wav);
                return true;
            }
            try {
                lock (playerGate) {
                    if (disposed) return false;
                    DisposeActiveLocked();
                    var ms = new MemoryStream(wav, false);
                    var sp = new SoundPlayer(ms);
                    try {
                        sp.Play();
                        activePlayer = sp;
                        activeStream = ms;
                    } catch {
                        sp.Dispose();
                        ms.Dispose();
                        throw;
                    }
                }
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("tactile_sound", "play_err:" + ex.GetType().Name);
                return false;
            }
        }

        void DisposeActiveLocked() {
            if (activePlayer != null) {
                try { activePlayer.Stop(); }
                catch (Exception ex) { SafeDiagnostic.Transition("tactile_sound", "stop_err:" + ex.GetType().Name); }
                activePlayer.Dispose();
                activePlayer = null;
            }
            if (activeStream != null) {
                activeStream.Dispose();
                activeStream = null;
            }
        }

        public void Dispose() {
            lock (playerGate) {
                disposed = true;
                DisposeActiveLocked();
            }
        }
    }
}
