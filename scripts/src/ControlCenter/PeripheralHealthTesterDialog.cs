using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // Mouse & keyboard health tester. Conceptually inspired by Nuitfanee/ClickSyncMouseTester (MIT) and the
    // steady-rate idea of Qikasang/usb-checker (MIT); independently implemented, no third-party code copied.
    //
    // Privacy contract: input is only seen while this dialog is the foreground window, only aggregate counters are
    // kept in memory, nothing is logged, saved or copied, and no HID handle is opened or written.

    internal enum MouseTestButton { Left, Right, Middle, X1, X2 }

    internal struct PollingSample {
        internal readonly double Hz;
        internal readonly bool StartsBurst; // first sample after a pause: the chart does not connect it to the previous one
        internal PollingSample(double hz, bool startsBurst) { Hz = hz; StartsBurst = startsBurst; }
    }

    // Pure state machine: timestamps come from the caller in milliseconds, no clock, window or hardware involved.
    internal sealed class MouseHealthSampler {
        internal const double ChatterThresholdMs = 60.0;
        internal const int MaxSamples = 120;
        internal const double SampleWindowMs = 50.0;
        internal const double SliceMs = 250.0;
        internal const int WarmupSlices = 2;          // the first 0.5 s of every burst is not judged
        internal const double SteadyRatio = 0.9;
        internal const double BurstGapMs = 100.0;     // a longer silence means the mouse was held still
        internal const int MaxSlices = 2400;          // 10 minutes
        internal const int ButtonCount = 5;
        const int JitterWindow = 512;
        const double Epsilon = 1e-6;                  // accumulated floating point error of synthetic/QPC times

        struct Slice { internal int Intervals; internal double Ms; internal double Hz { get { return Intervals * 1000.0 / Ms; } } }

        readonly PollingSample[] samples = new PollingSample[MaxSamples];
        readonly List<Slice> slices = new List<Slice>();
        readonly double[] jitter = new double[JitterWindow];
        readonly int[] clicks = new int[ButtonCount], chatters = new int[ButtonCount];
        readonly double[] lastPress = new double[ButtonCount];
        readonly bool[] hasPress = new bool[ButtonCount];
        int sampleHead, sampleCount, jitterHead, jitterCount;
        bool hasLast, inBurst, burstStartPending, lastPunctual;
        double lastMs, sampleStart, sliceStart, currentHz, displayPeakHz;
        int sampleIntervals, sliceIntervals, slicesInBurst;
        long device;

        internal bool Paused { get; private set; }
        internal int SampleCount { get { return sampleCount; } }
        internal int MeasuredSliceCount { get { return slices.Count; } }
        internal double CurrentHz { get { return currentHz; } }

        internal double PeakHz {
            get {
                double peak = 0;
                for (int i = 0; i < slices.Count; i++) peak = Math.Max(peak, slices[i].Hz);
                return peak;
            }
        }

        // Displayed peak stays >= CurrentHz (which uses the shorter 50 ms sample window) without shifting SteadyPct's slice baseline.
        internal double DisplayPeakHz {
            get {
                double peak = Math.Max(PeakHz, displayPeakHz);
                return peak > 0 ? peak : currentHz;
            }
        }

        internal double AverageHz {
            get {
                double ms = 0, intervals = 0;
                for (int i = 0; i < slices.Count; i++) { ms += slices[i].Ms; intervals += slices[i].Intervals; }
                return ms > 0 ? intervals * 1000.0 / ms : 0;
            }
        }

        // Share (0..100) of measured slices that reach 90% of the best slice.
        internal double SteadyPct {
            get {
                if (slices.Count == 0) return 0;
                double floor = PeakHz * SteadyRatio;
                int steady = 0;
                for (int i = 0; i < slices.Count; i++) if (slices[i].Hz >= floor - Epsilon) steady++;
                return steady * 100.0 / slices.Count;
            }
        }

        // Standard deviation of the most recent report intervals.
        internal double JitterMs {
            get {
                if (jitterCount < 2) return 0;
                double mean = 0, sum = 0;
                for (int i = 0; i < jitterCount; i++) mean += jitter[i];
                mean /= jitterCount;
                for (int i = 0; i < jitterCount; i++) sum += (jitter[i] - mean) * (jitter[i] - mean);
                return Math.Sqrt(sum / jitterCount);
            }
        }

        internal double CurrentHzAt(double nowMs) {
            return inBurst && nowMs - lastMs <= BurstGapMs ? currentHz : 0;
        }

        // 0 = oldest retained sample.
        internal PollingSample SampleAt(int index) {
            if (index < 0 || index >= sampleCount) throw new ArgumentOutOfRangeException("index");
            return samples[(sampleHead - sampleCount + index + MaxSamples) % MaxSamples];
        }

        internal int Clicks(MouseTestButton button) { return clicks[(int)button]; }
        internal int Chatters(MouseTestButton button) { return chatters[(int)button]; }
        internal int TotalChatters { get { int n = 0; for (int i = 0; i < ButtonCount; i++) n += chatters[i]; return n; } }

        static bool Finite(double value) { return !Double.IsNaN(value) && !Double.IsInfinity(value); }

        // punctual = false: the caller was busy (repainting) when the report arrived, so its timestamp is late.
        // Such reports still count towards the rate, but never mark the edge of a window or feed the jitter.
        internal bool AddMotion(double ms, long sourceDevice = 0, bool punctual = true) {
            if (Paused || !Finite(ms)) return false;
            double dt = ms - lastMs;
            if (hasLast && dt <= 0) return false;
            if (hasLast && sourceDevice != device) {
                // Two mice must never be added up: finish with the moving one first, then measure the other from scratch.
                if (inBurst && dt <= BurstGapMs) return false;
                ResetRate();
            }
            device = sourceDevice;
            bool continues = hasLast && inBurst && dt <= BurstGapMs;
            bool exact = punctual && lastPunctual;
            hasLast = true;
            lastMs = ms;
            lastPunctual = punctual;
            if (!continues) { BeginBurst(ms); return true; }

            sampleIntervals++;
            sliceIntervals++;
            if (exact && slicesInBurst >= WarmupSlices) {
                jitter[jitterHead] = dt;
                jitterHead = (jitterHead + 1) % JitterWindow;
                if (jitterCount < JitterWindow) jitterCount++;
            }
            // Rates are intervals over the exact time they span, so window edges add no quantisation error.
            if (WindowDone(ms - sampleStart, SampleWindowMs, punctual)) {
                currentHz = sampleIntervals * 1000.0 / (ms - sampleStart);
                if (slicesInBurst >= WarmupSlices) displayPeakHz = Math.Max(displayPeakHz, currentHz);
                samples[sampleHead] = new PollingSample(currentHz, burstStartPending);
                sampleHead = (sampleHead + 1) % MaxSamples;
                if (sampleCount < MaxSamples) sampleCount++;
                burstStartPending = false;
                sampleStart = ms;
                sampleIntervals = 0;
            }
            if (WindowDone(ms - sliceStart, SliceMs, punctual)) {
                if (slicesInBurst >= WarmupSlices) {
                    if (slices.Count >= MaxSlices) slices.RemoveAt(0);
                    slices.Add(new Slice { Intervals = sliceIntervals, Ms = ms - sliceStart });
                }
                slicesInBurst++;
                sliceStart = ms;
                sliceIntervals = 0;
            }
            return true;
        }

        static bool WindowDone(double elapsed, double window, bool punctual) {
            return elapsed >= window - Epsilon && (punctual || elapsed >= window * 1.5);
        }

        void BeginBurst(double ms) {
            inBurst = true;
            burstStartPending = true;
            currentHz = 0;
            sampleStart = sliceStart = ms;
            sampleIntervals = sliceIntervals = slicesInBurst = 0;
        }

        internal bool AddButtonDown(MouseTestButton button, double ms) {
            int i = (int)button;
            if (Paused || !Finite(ms) || i < 0 || i >= ButtonCount) return false;
            double dt = ms - lastPress[i];
            if (hasPress[i] && dt <= 0) return false;
            clicks[i]++;
            if (hasPress[i] && dt < ChatterThresholdMs) chatters[i]++;
            hasPress[i] = true;
            lastPress[i] = ms;
            return true;
        }

        // Background windows get throttled input, so nothing measured there may count against the hardware.
        internal void Pause() {
            Paused = true;
            inBurst = false;
            Array.Clear(hasPress, 0, hasPress.Length);
        }

        internal void Resume() { Paused = false; }

        void ResetRate() {
            hasLast = inBurst = burstStartPending = false;
            lastMs = sampleStart = sliceStart = currentHz = displayPeakHz = 0;
            sampleHead = sampleCount = jitterHead = jitterCount = sampleIntervals = sliceIntervals = slicesInBurst = 0;
            device = 0;
            slices.Clear();
        }

        internal void Reset() {
            ResetRate();
            Array.Clear(clicks, 0, clicks.Length);
            Array.Clear(chatters, 0, chatters.Length);
            Array.Clear(lastPress, 0, lastPress.Length);
            Array.Clear(hasPress, 0, hasPress.Length);
        }
    }

    // Pure state machine. Keeps per-key flags and counters only; the order of key presses is never retained.
    internal sealed class KeyboardHealthSampler {
        internal const double ChatterThresholdMs = 60.0;
        internal const double KpsWindowMs = 2000.0;

        sealed class KeyState { internal bool Held, HasUp; internal double LastUp; internal int Chatters; }

        readonly Dictionary<int, KeyState> keys = new Dictionary<int, KeyState>();
        readonly Queue<double> recentPresses = new Queue<double>(); // times only, no key identity
        int held;

        internal int HeldCount { get { return held; } }
        internal int PeakHeld { get; private set; }
        internal int TestedCount { get { return keys.Count; } }

        internal bool IsHeld(int key) { KeyState s; return keys.TryGetValue(key, out s) && s.Held; }
        internal bool IsTested(int key) { return keys.ContainsKey(key); }
        internal int Chatters(int key) { KeyState s; return keys.TryGetValue(key, out s) ? s.Chatters : 0; }

        internal bool KeyDown(int key, double ms) {
            if (Double.IsNaN(ms) || Double.IsInfinity(ms)) return false;
            KeyState s;
            if (!keys.TryGetValue(key, out s)) keys.Add(key, s = new KeyState());
            if (s.Held) return false; // auto-repeat
            s.Held = true;
            held++;
            if (held > PeakHeld) PeakHeld = held;
            if (s.HasUp && ms >= s.LastUp && ms - s.LastUp < ChatterThresholdMs) s.Chatters++;
            Prune(ms);
            recentPresses.Enqueue(ms);
            return true;
        }

        internal bool KeyUp(int key, double ms) {
            KeyState s;
            if (Double.IsNaN(ms) || Double.IsInfinity(ms) || !keys.TryGetValue(key, out s) || !s.Held) return false;
            s.Held = false;
            s.HasUp = true;
            s.LastUp = ms;
            held--;
            return true;
        }

        void Prune(double nowMs) {
            while (recentPresses.Count > 0 && recentPresses.Peek() <= nowMs - KpsWindowMs) recentPresses.Dequeue();
        }

        internal double KpsAt(double nowMs) {
            Prune(nowMs);
            return recentPresses.Count * 1000.0 / KpsWindowMs;
        }

        // Most affected keys first.
        internal List<KeyValuePair<int, int>> ChatterKeys() {
            var list = new List<KeyValuePair<int, int>>();
            foreach (var pair in keys) if (pair.Value.Chatters > 0) list.Add(new KeyValuePair<int, int>(pair.Key, pair.Value.Chatters));
            list.Sort(delegate(KeyValuePair<int, int> a, KeyValuePair<int, int> b) {
                return a.Value != b.Value ? b.Value.CompareTo(a.Value) : a.Key.CompareTo(b.Key);
            });
            return list;
        }

        // Key-up events are lost while another window has focus.
        internal void ReleaseAll() {
            foreach (var s in keys.Values) { s.Held = false; s.HasUp = false; }
            held = 0;
        }

        internal void Reset() {
            keys.Clear();
            recentPresses.Clear();
            held = 0;
            PeakHeld = 0;
        }
    }

    internal sealed class TesterKeyCap {
        internal readonly int Id;
        internal readonly string Label, Name;
        internal readonly float X, Y, W, H; // in key units
        internal TesterKeyCap(int id, string label, string name, float x, float y, float w, float h) {
            Id = id; Label = label; Name = name; X = x; Y = y; W = w; H = h;
        }
    }

    // ANSI 104 layout addressed by scan code, so the picture follows the physical key and not the active language.
    internal static class TesterKeyLayout {
        internal const int Extended = 0xE000, PauseKey = 0xE11D;
        internal const float UnitsWide = 22.5f, UnitsHigh = 6.25f;
        internal static readonly TesterKeyCap[] Keys = Build();
        static readonly Dictionary<int, TesterKeyCap> ById = Index();

        static Dictionary<int, TesterKeyCap> Index() {
            var map = new Dictionary<int, TesterKeyCap>();
            foreach (var key in Keys) map.Add(key.Id, key);
            return map;
        }

        internal static string NameOf(int id) {
            TesterKeyCap key;
            return ById.TryGetValue(id, out key) ? key.Name : Localization.T("tester.keyboard.other_key", "其他键");
        }

        // Raw keyboard packet -> stable key id. False for synthetic prefix packets that are not a key of their own.
        internal static bool TryDecode(ushort makeCode, ushort flags, ushort virtualKey, out int id, out bool down) {
            id = 0;
            down = (flags & 1) == 0;
            if (virtualKey >= 0xFF || makeCode == 0 || makeCode == 0xFF) return false;
            if ((flags & 4) != 0) { id = PauseKey; return makeCode == 0x1D; }
            id = makeCode | ((flags & 2) != 0 ? Extended : 0);
            if (id == (Extended | 0x2A) || id == (Extended | 0x36)) return false; // synthetic Shift around navigation keys
            if (id == (Extended | 0x46)) id = PauseKey;           // Ctrl+Pause
            else if (id == 0x54) id = Extended | 0x37;            // Alt+PrintScreen
            return true;
        }

        static TesterKeyCap[] Build() {
            var list = new List<TesterKeyCap>();
            Action<int, string, float, float, float> key = delegate(int id, string label, float x, float y, float w) {
                list.Add(new TesterKeyCap(id, label, label, x, y, w, 1f));
            };
            Action<int, string, string, float, float, float, float> named = delegate(int id, string label, string name, float x, float y, float w, float h) {
                list.Add(new TesterKeyCap(id, label, name, x, y, w, h));
            };
            Action<int, string[], float, float> run = delegate(int firstId, string[] labels, float x, float y) {
                for (int i = 0; i < labels.Length; i++) key(firstId + i, labels[i], x + i, y, 1f);
            };
            const float r0 = 0f, r1 = 1.25f, r2 = 2.25f, r3 = 3.25f, r4 = 4.25f, r5 = 5.25f, nav = 15.25f, num = 18.5f;

            key(0x01, "Esc", 0f, r0, 1f);
            run(0x3B, new[] { "F1", "F2", "F3", "F4" }, 2f, r0);
            run(0x3F, new[] { "F5", "F6", "F7", "F8" }, 6.5f, r0);
            run(0x43, new[] { "F9", "F10" }, 11f, r0);
            run(0x57, new[] { "F11", "F12" }, 13f, r0);
            key(Extended | 0x37, "PrtSc", nav, r0, 1f);
            key(0x46, "ScrLk", nav + 1f, r0, 1f);
            key(PauseKey, "Pause", nav + 2f, r0, 1f);

            key(0x29, "`", 0f, r1, 1f);
            run(0x02, new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9", "0", "-", "=" }, 1f, r1);
            key(0x0E, "Backspace", 13f, r1, 2f);
            key(Extended | 0x52, "Ins", nav, r1, 1f);
            key(Extended | 0x47, "Home", nav + 1f, r1, 1f);
            key(Extended | 0x49, "PgUp", nav + 2f, r1, 1f);
            named(0x45, "Num", "NumLk", num, r1, 1f, 1f);
            named(Extended | 0x35, "/", "Num/", num + 1f, r1, 1f, 1f);
            named(0x37, "*", "Num*", num + 2f, r1, 1f, 1f);
            named(0x4A, "-", "Num-", num + 3f, r1, 1f, 1f);

            key(0x0F, "Tab", 0f, r2, 1.5f);
            run(0x10, new[] { "Q", "W", "E", "R", "T", "Y", "U", "I", "O", "P", "[", "]" }, 1.5f, r2);
            key(0x2B, "\\", 13.5f, r2, 1.5f);
            key(Extended | 0x53, "Del", nav, r2, 1f);
            key(Extended | 0x4F, "End", nav + 1f, r2, 1f);
            key(Extended | 0x51, "PgDn", nav + 2f, r2, 1f);
            named(0x47, "7", "Num7", num, r2, 1f, 1f);
            named(0x48, "8", "Num8", num + 1f, r2, 1f, 1f);
            named(0x49, "9", "Num9", num + 2f, r2, 1f, 1f);
            named(0x4E, "+", "Num+", num + 3f, r2, 1f, 2f);

            key(0x3A, "Caps", 0f, r3, 1.75f);
            run(0x1E, new[] { "A", "S", "D", "F", "G", "H", "J", "K", "L", ";", "'" }, 1.75f, r3);
            key(0x1C, "Enter", 12.75f, r3, 2.25f);
            named(0x4B, "4", "Num4", num, r3, 1f, 1f);
            named(0x4C, "5", "Num5", num + 1f, r3, 1f, 1f);
            named(0x4D, "6", "Num6", num + 2f, r3, 1f, 1f);

            named(0x2A, "Shift", "LShift", 0f, r4, 2.25f, 1f);
            run(0x2C, new[] { "Z", "X", "C", "V", "B", "N", "M", ",", ".", "/" }, 2.25f, r4);
            named(0x36, "Shift", "RShift", 12.25f, r4, 2.75f, 1f);
            named(Extended | 0x48, "\u2191", "Up", nav + 1f, r4, 1f, 1f);
            named(0x4F, "1", "Num1", num, r4, 1f, 1f);
            named(0x50, "2", "Num2", num + 1f, r4, 1f, 1f);
            named(0x51, "3", "Num3", num + 2f, r4, 1f, 1f);
            named(Extended | 0x1C, "Ent", "NumEnter", num + 3f, r4, 1f, 2f);

            named(0x1D, "Ctrl", "LCtrl", 0f, r5, 1.25f, 1f);
            named(Extended | 0x5B, "Win", "LWin", 1.25f, r5, 1.25f, 1f);
            named(0x38, "Alt", "LAlt", 2.5f, r5, 1.25f, 1f);
            key(0x39, "Space", 3.75f, r5, 6.25f);
            named(Extended | 0x38, "Alt", "RAlt", 10f, r5, 1.25f, 1f);
            named(Extended | 0x5C, "Win", "RWin", 11.25f, r5, 1.25f, 1f);
            key(Extended | 0x5D, "Menu", 12.5f, r5, 1.25f);
            named(Extended | 0x1D, "Ctrl", "RCtrl", 13.75f, r5, 1.25f, 1f);
            named(Extended | 0x4B, "\u2190", "Left", nav, r5, 1f, 1f);
            named(Extended | 0x50, "\u2193", "Down", nav + 1f, r5, 1f, 1f);
            named(Extended | 0x4D, "\u2192", "Right", nav + 2f, r5, 1f, 1f);
            named(0x52, "0", "Num0", num, r5, 2f, 1f);
            named(0x53, ".", "Num.", num + 2f, r5, 1f, 1f);
            return list.ToArray();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TesterRawDevice { internal ushort UsagePage, Usage; internal uint Flags; internal IntPtr Target; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TesterRawHeader { internal uint Type, Size; internal IntPtr Device, WParam; }

    // RAWMOUSE and RAWKEYBOARD share this storage.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct TesterRawBody {
        [FieldOffset(4)] internal ushort ButtonFlags;
        [FieldOffset(12)] internal int LastX;
        [FieldOffset(16)] internal int LastY;
        [FieldOffset(0)] internal ushort MakeCode;
        [FieldOffset(2)] internal ushort KeyFlags;
        [FieldOffset(6)] internal ushort VirtualKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TesterRawInput { internal TesterRawHeader Header; internal TesterRawBody Body; }

    internal class TesterRawInputApi {
        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool RegisterRawInputDevices([In] TesterRawDevice[] devices, uint count, uint size);
        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetRegisteredRawInputDevices([Out] TesterRawDevice[] devices, ref uint count, uint size);
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetRawInputData(IntPtr input, uint command, out TesterRawInput data, ref uint size, uint headerSize);
        [DllImport("user32.dll", EntryPoint = "IsWindow")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool NativeIsWindow(IntPtr window);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetQueueStatus(uint flags);

        const uint InputCommand = 0x10000003, QueuedRawInput = 0x0400;
        static readonly uint DeviceSize = (uint)Marshal.SizeOf(typeof(TesterRawDevice));
        static readonly uint HeaderSize = (uint)Marshal.SizeOf(typeof(TesterRawHeader));
        static readonly uint InputSize = (uint)Marshal.SizeOf(typeof(TesterRawInput));

        internal virtual bool Register(TesterRawDevice[] devices) {
            return RegisterRawInputDevices(devices, (uint)devices.Length, DeviceSize);
        }

        internal virtual TesterRawDevice[] Registered() {
            uint count = 0;
            if (GetRegisteredRawInputDevices(null, ref count, DeviceSize) == UInt32.MaxValue || count > 256) return null;
            if (count == 0) return new TesterRawDevice[0];
            var devices = new TesterRawDevice[count];
            uint copied = GetRegisteredRawInputDevices(devices, ref count, DeviceSize);
            if (copied == UInt32.MaxValue || copied > devices.Length) return null;
            Array.Resize(ref devices, (int)copied);
            return devices;
        }

        internal virtual bool IsWindow(IntPtr window) { return NativeIsWindow(window); }

        // True when more reports are already waiting, i.e. this thread is running behind the device.
        internal static bool Behind() { return ((GetQueueStatus(QueuedRawInput) >> 16) & QueuedRawInput) != 0; }

        internal static bool TryRead(IntPtr input, out TesterRawInput data) {
            uint size = InputSize;
            uint copied = GetRawInputData(input, InputCommand, out data, ref size, HeaderSize);
            return copied != UInt32.MaxValue && copied >= HeaderSize && copied <= InputSize;
        }
    }

    // Foreground-only (dwFlags = 0) mouse + keyboard registration for one window.
    //
    // Windows keeps a single target per usage for the whole process, and the tray's MouseActivityListener already owns
    // both. Registering here takes them over, and removing ours would leave the tray without activity wake-ups until the
    // next start. So the previous registration is remembered and handed back unchanged. This class never asks for
    // background input itself.
    internal sealed class TesterRawInputLease : IDisposable {
        internal const uint ForegroundOnly = 0, Remove = 1, InputSink = 0x100, DeviceNotify = 0x2000; // RIDEV_REMOVE / INPUTSINK / DEVNOTIFY
        internal const ushort GenericDesktop = 0x01, MouseUsage = 0x02, KeyboardUsage = 0x06;
        static readonly ushort[] Usages = { MouseUsage, KeyboardUsage };

        readonly TesterRawInputApi api;
        TesterRawDevice[] previous = new TesterRawDevice[0];
        IntPtr window;

        internal TesterRawInputLease(TesterRawInputApi api = null) { this.api = api ?? new TesterRawInputApi(); }
        internal bool Active { get { return window != IntPtr.Zero; } }

        internal static TesterRawDevice[] ForegroundRegistrations(IntPtr target) {
            return new[] {
                new TesterRawDevice { UsagePage = GenericDesktop, Usage = MouseUsage, Flags = ForegroundOnly, Target = target },
                new TesterRawDevice { UsagePage = GenericDesktop, Usage = KeyboardUsage, Flags = ForegroundOnly, Target = target }
            };
        }

        static int Find(TesterRawDevice[] devices, ushort usage) {
            for (int i = 0; i < devices.Length; i++) if (devices[i].UsagePage == GenericDesktop && devices[i].Usage == usage) return i;
            return -1;
        }

        internal bool Acquire(IntPtr target) {
            if (Active) return true;
            if (target == IntPtr.Zero) return false;
            var snapshot = api.Registered();
            if (snapshot == null) {
                SafeDiagnostic.Transition("hardware_tester", "snapshot_failed");
                return false;
            }
            previous = snapshot;
            if (!api.Register(ForegroundRegistrations(target))) {
                SafeDiagnostic.Transition("hardware_tester", "register_failed");
                previous = new TesterRawDevice[0];
                return false;
            }
            window = target;
            return true;
        }

        internal void Release() {
            if (!Active) return;
            IntPtr mine = window;
            window = IntPtr.Zero;
            var before = previous;
            previous = new TesterRawDevice[0];
            var current = api.Registered();
            foreach (ushort usage in Usages) {
                if (current != null) {
                    int now = Find(current, usage);
                    if (now < 0 || current[now].Target != mine) continue; // already removed or taken by someone else
                }
                if (!api.Register(new[] { new TesterRawDevice { UsagePage = GenericDesktop, Usage = usage, Flags = Remove, Target = IntPtr.Zero } }))
                    SafeDiagnostic.Transition("hardware_tester", "unregister_failed");
                int old = Find(before, usage);
                if (old < 0 || before[old].Target == mine || !api.IsWindow(before[old].Target)) continue;
                var restored = before[old];
                // GetRegisteredRawInputDevices omits RIDEV_DEVNOTIFY, so restoring verbatim would silence hotplug notifications.
                if ((restored.Flags & InputSink) != 0) restored.Flags |= DeviceNotify;
                if (!api.Register(new[] { restored })) SafeDiagnostic.Transition("hardware_tester", "restore_failed");
            }
        }

        public void Dispose() { Release(); }
    }

    // One self-painted page. It draws in logical units and shrinks as a whole when the screen is smaller than the design.
    internal sealed class TesterSurface : Control {
        internal const float DesignWidth = 740f, DesignHeight = 440f;
        internal Action<Graphics> PaintPage;
        internal Func<string> Summary;
        readonly ThemePalette palette;

        internal TesterSurface(ThemePalette palette) {
            this.palette = palette;
            BackColor = palette.WindowBackground;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            AccessibleRole = AccessibleRole.Chart;
        }

        internal float PageScale { get { return Math.Min(Width / DesignWidth, Height / DesignHeight); } }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            g.Clear(palette.WindowBackground);
            float scale = PageScale;
            if (PaintPage == null || scale <= 0.05f) return;
            var state = g.Save();
            try {
                g.TranslateTransform((float)Math.Floor((Width - DesignWidth * scale) / 2f), 0f);
                g.ScaleTransform(scale, scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                using (CompactRenderer.BeginControlTextSurface(g)) PaintPage(g);
            } finally { g.Restore(state); }
        }

        protected override AccessibleObject CreateAccessibilityInstance() { return new SummaryAccessibleObject(this); }

        sealed class SummaryAccessibleObject : ControlAccessibleObject {
            readonly TesterSurface surface;
            internal SummaryAccessibleObject(TesterSurface owner) : base(owner) { surface = owner; }
            public override string Value {
                get { return surface.Summary != null ? surface.Summary() : ""; }
                set { }
            }
        }
    }

    internal sealed class PeripheralHealthTesterDialog : ThemedDialog {
        internal const int MouseTab = 0, KeyboardTab = 1;
        const int WmInput = 0x00FF, WmSysCommand = 0x0112, ScKeyMenu = 0xF100;
        const int DesignClientWidth = 780, DesignClientHeight = 558;
        const int RefreshMs = 40;
        const double IdleRefreshMs = KeyboardHealthSampler.KpsWindowMs + 200.0; // lets "keys per second" run down to zero
        const float Gap = 8f;

        internal readonly MouseHealthSampler Mouse = new MouseHealthSampler();
        internal readonly KeyboardHealthSampler Keyboard = new KeyboardHealthSampler();

        readonly ThemePalette palette;
        readonly bool dark;
        readonly Color secondary, good, bad;
        readonly TesterRawInputLease lease;
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Timer refresh;
        readonly Font measureFont, measureBoldFont;
        readonly ControlCenterSegments tabs;
        readonly ControlCenterButton resetButton, closeButton;
        readonly TesterSurface surface;
        readonly Label privacy;
        Font scaledFont;
        float fontScale;
        double lastInputMs = Double.NegativeInfinity;
        bool dirty, captureFailed, inputLate;

        internal int ActiveTab { get; private set; }
        internal bool BackgroundPaused { get; private set; }
        internal bool Capturing { get { return lease.Active; } }
        internal TesterSurface Surface { get { return surface; } }

        internal PeripheralHealthTesterDialog(ThemePalette palette, bool dark, TesterRawInputApi api = null) : base(dark) {
            this.palette = palette ?? ThemePalette.Current(dark);
            this.dark = dark;
            secondary = ControlCenterTokens.SecondaryText(this.palette, dark);
            good = ThemePalette.LevelColor(90, dark);
            bad = ThemePalette.LevelColor(10, dark);
            lease = new TesterRawInputLease(api);

            Name = "PeripheralHealthTesterDialog";
            Text = Localization.T("tester.title", "键鼠硬件健康体检台");
            Padding = Padding.Empty;
            BackColor = this.palette.WindowBackground;
            StartPosition = FormStartPosition.CenterParent;
            ImeMode = ImeMode.Disable; // an input method would otherwise pop up its own window during the key test
            float large = VisualDesign.DialogScale;
            ClientSize = new Size((int)Math.Round(DesignClientWidth * large), (int)Math.Round(DesignClientHeight * large));

            measureFont = new Font("Microsoft YaHei UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel);
            measureBoldFont = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel);
            tabs = new ControlCenterSegments(
                new[] { Localization.T("tester.tab.mouse", "鼠标体检"), Localization.T("tester.tab.keyboard", "键盘体检") },
                MouseTab, SelectTab, this.palette, measureFont, measureBoldFont, 1f) { Name = "HardwareTesterTabs", BackColor = BackColor };
            resetButton = new ControlCenterButton(Localization.T("tester.reset", "清空重测"), this.palette, dark, measureFont) { Name = "HardwareTesterResetButton", BackColor = BackColor };
            resetButton.Click += delegate { ResetActive(); };
            closeButton = new ControlCenterButton(Localization.T("tester.close", "关闭"), this.palette, dark, measureFont) { Name = "HardwareTesterCloseButton", BackColor = BackColor };
            closeButton.Click += delegate { Close(); };
            surface = new TesterSurface(this.palette) { Name = "HardwareTesterSurface", PaintPage = PaintActivePage, Summary = AccessibleSummary, AccessibleName = Text };
            privacy = new Label {
                Name = "HardwareTesterPrivacyLabel",
                Text = Localization.T("tester.privacy", "只统计本窗口内的操作，不保存任何输入，关闭即清空"),
                AutoSize = false, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft,
                BackColor = BackColor, ForeColor = secondary, Font = measureFont
            };
            Controls.Add(tabs);
            Controls.Add(resetButton);
            Controls.Add(surface);
            Controls.Add(privacy);
            Controls.Add(closeButton);

            refresh = new Timer { Interval = RefreshMs };
            refresh.Tick += delegate {
                if (!dirty && clock.Elapsed.TotalMilliseconds - lastInputMs > IdleRefreshMs) return;
                dirty = false;
                surface.Invalidate();
            };
            LayoutParts();
        }

        // ---- layout ----

        void LayoutParts() {
            if (closeButton == null || IsDisposed || Disposing) return;
            float scale = ControlCenterTokens.ScaleFor(this, 1f);
            if (Math.Abs(scale - fontScale) > 0.001f) {
                var old = scaledFont;
                scaledFont = new Font("Microsoft YaHei UI", 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
                fontScale = scale;
                privacy.Font = scaledFont;
                resetButton.SetFontAndScale(scaledFont, scale);
                closeButton.SetFontAndScale(scaledFont, scale);
                if (old != null) old.Dispose();
            }
            // Always set: WinForms scales the children itself after the dialog, which would double these sizes.
            SizeButton(resetButton, scale);
            SizeButton(closeButton, scale);
            int margin = ControlCenterTokens.Px(20, scale), gap = ControlCenterTokens.Px(12, scale), edge = ControlCenterTokens.Px(14, scale);
            int width = ClientSize.Width, height = ClientSize.Height;
            int rowHeight = resetButton.Height;
            resetButton.Location = new Point(Math.Max(margin, width - margin - resetButton.Width), edge);
            tabs.Size = new Size(Math.Max(1, Math.Min((int)Math.Ceiling(tabs.NaturalWidth * scale), resetButton.Left - gap - margin)), rowHeight);
            tabs.Location = new Point(margin, edge);
            closeButton.Location = new Point(Math.Max(margin, width - margin - closeButton.Width), height - edge - rowHeight);
            privacy.Bounds = new Rectangle(margin, closeButton.Top, Math.Max(1, closeButton.Left - gap - margin), rowHeight);
            int top = edge + rowHeight + gap;
            surface.Bounds = new Rectangle(margin, top, Math.Max(1, width - margin * 2), Math.Max(1, closeButton.Top - gap - top));
        }

        void SizeButton(ControlCenterButton button, float scale) {
            int text = TextRenderer.MeasureText(button.Text, scaledFont, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;
            button.Size = new Size(Math.Max(ControlCenterTokens.Px(76, scale), text + ControlCenterTokens.Px(28, scale)), ControlCenterTokens.Px(ControlCenterTokens.ButtonHeight, scale));
        }

        // The parts set absolute sizes themselves; scaling them once more would only cause flicker and rounding drift.
        protected override void OnLayout(LayoutEventArgs e) { base.OnLayout(e); LayoutParts(); }
        protected override void OnDpiScaled(float scale) { base.OnDpiScaled(scale); LayoutParts(); }

        // ---- lifecycle & input ----

        internal void SelectTab(int tab) {
            if (tab != MouseTab && tab != KeyboardTab) return;
            tabs.SetSelectedIndex(tab);
            if (ActiveTab == tab) return;
            ActiveTab = tab;
            // Only the visible page listens, so nothing may stay "held" or "moving" on the other one.
            Keyboard.ReleaseAll();
            Mouse.Pause();
            if (!BackgroundPaused) Mouse.Resume();
            surface.Invalidate();
        }

        internal void ResetActive() {
            if (ActiveTab == MouseTab) Mouse.Reset(); else Keyboard.Reset();
            surface.Invalidate();
        }

        internal void StartCapture() {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            captureFailed = !lease.Acquire(Handle);
            BackgroundPaused = false;
            Mouse.Resume();
            refresh.Start();
            surface.Invalidate();
        }

        internal void StopCapture() {
            lease.Release();
            refresh.Stop();
            Mouse.Pause();
            Keyboard.ReleaseAll();
        }

        protected override void OnActivated(EventArgs e) { base.OnActivated(e); StartCapture(); }

        protected override void OnDeactivate(EventArgs e) {
            StopCapture();
            BackgroundPaused = true;
            if (!IsDisposed && !Disposing) surface.Invalidate();
            base.OnDeactivate(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e) {
            base.OnFormClosing(e);
            if (!e.Cancel) StopCapture();
        }

        protected override void OnHandleDestroyed(EventArgs e) { StopCapture(); base.OnHandleDestroyed(e); }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                StopCapture();
                refresh.Dispose();
                Mouse.Reset();
                Keyboard.Reset();
            }
            base.Dispose(disposing);
            if (disposing) {
                measureFont.Dispose();
                measureBoldFont.Dispose();
                if (scaledFont != null) { scaledFont.Dispose(); scaledFont = null; }
            }
        }

        protected override void WndProc(ref Message m) {
            // A lone Alt or F10 would enter the window menu and swallow the following keys.
            if (m.Msg == WmSysCommand && ActiveTab == KeyboardTab && (m.WParam.ToInt64() & 0xFFF0) == ScKeyMenu) return;
            if (m.Msg == WmInput && Capturing && (m.WParam.ToInt64() & 0xFF) == 0) {
                TesterRawInput input;
                if (TesterRawInputApi.TryRead(m.LParam, out input)) HandleRawInput(ref input, clock.Elapsed.TotalMilliseconds, !inputLate);
                inputLate = TesterRawInputApi.Behind();
            }
            base.WndProc(ref m); // DefWindowProc frees the raw input packet
        }

        internal void HandleRawInput(ref TesterRawInput input, double nowMs, bool punctual = true) {
            bool used = false;
            if (input.Header.Type == 0 && ActiveTab == MouseTab) {
                if (input.Body.LastX != 0 || input.Body.LastY != 0) used = Mouse.AddMotion(nowMs, input.Header.Device.ToInt64(), punctual);
                // Down flags are 0x01, 0x04, 0x10, 0x40, 0x100. Presses on the dialog's own buttons are not part of the test.
                if ((input.Body.ButtonFlags & 0x155) != 0 && PointerOverSurface()) {
                    for (int i = 0; i < MouseHealthSampler.ButtonCount; i++)
                        if ((input.Body.ButtonFlags & (1 << (i * 2))) != 0) used |= Mouse.AddButtonDown((MouseTestButton)i, nowMs);
                }
            } else if (input.Header.Type == 1 && ActiveTab == KeyboardTab) {
                int id;
                bool down;
                if (TesterKeyLayout.TryDecode(input.Body.MakeCode, input.Body.KeyFlags, input.Body.VirtualKey, out id, out down))
                    used = down ? Keyboard.KeyDown(id, nowMs) : Keyboard.KeyUp(id, nowMs);
            }
            if (!used) return;
            lastInputMs = nowMs;
            dirty = true;
        }

        bool PointerOverSurface() {
            return surface.IsHandleCreated && surface.RectangleToScreen(surface.ClientRectangle).Contains(Cursor.Position);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
            if ((keyData & Keys.KeyCode) == Keys.Tab && (keyData & Keys.Control) != 0) {
                SelectTab(ActiveTab == MouseTab ? KeyboardTab : MouseTab);
                return true;
            }
            if (ActiveTab == KeyboardTab) {
                // Every key belongs to the test: Space must not press a button and Esc must not close the window.
                return keyData != (Keys.Alt | Keys.F4);
            }
            if (keyData == Keys.Escape) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ---- text ----

        static string Number(double value, string format) { return value.ToString(format, CultureInfo.InvariantCulture); }
        static string HzText(double hz) { return hz > 0 ? Number(hz, "0") + " Hz" : "\u2014"; }
        double Now { get { return clock.Elapsed.TotalMilliseconds; } }

        internal static string ChatterSummary(KeyboardHealthSampler keyboard) {
            var list = keyboard.ChatterKeys();
            if (list.Count == 0) return Localization.T("tester.keyboard.chatter_none", "暂未检测到轴体连击");
            var parts = new List<string>();
            foreach (var pair in list) parts.Add(TesterKeyLayout.NameOf(pair.Key) + "(" + pair.Value.ToString(CultureInfo.InvariantCulture) + ")");
            return Localization.Format("tester.keyboard.chatter_list", "异常连击：{0}", String.Join(", ", parts.ToArray()));
        }

        internal string HintText {
            get {
                if (BackgroundPaused) return ActiveTab == MouseTab
                    ? Localization.T("tester.mouse.bg_paused", "窗口未在最前，Windows 11 会限制高回报率上报（约 125 Hz）；点击窗口继续准确测速")
                    : Localization.T("tester.keyboard.bg_paused", "窗口未在最前，已暂停检测；点击窗口继续");
                if (captureFailed) return Localization.T("tester.capture_failed", "暂时读不到键鼠输入，请关闭本窗口后重新打开");
                return ActiveTab == MouseTab
                    ? Localization.T("tester.mouse.hint", "在测试区内快速画圈查看回报率曲线，连点按键检测微动双击")
                    : Localization.T("tester.keyboard.hint", "逐个按下按键即可点亮；按 Ctrl+Tab 切回鼠标体检，按 Alt+F4 关闭窗口");
            }
        }

        string AccessibleSummary() {
            if (ActiveTab == KeyboardTab)
                return Localization.T("tester.keyboard.peak", "最多同时按下") + " " + Keyboard.PeakHeld + "; " + ChatterSummary(Keyboard) + "; " + HintText;
            return Localization.T("tester.mouse.average", "平均") + " " + HzText(Mouse.AverageHz) + "; "
                + Localization.T("tester.mouse.peak", "峰值") + " " + HzText(Mouse.DisplayPeakHz) + "; "
                + Localization.Format("tester.mouse.chatter_count", "双击异常 {0} 次", Mouse.TotalChatters) + "; " + HintText;
        }

        // ---- painting (logical units) ----

        void PaintActivePage(Graphics g) {
            inputLate = true; // reports arriving during this paint are only seen afterwards
            if (ActiveTab == MouseTab) PaintMousePage(g); else PaintKeyboardPage(g);
            bool warn = BackgroundPaused || captureFailed;
            CompactRenderer.DrawLabel(g, HintText, new RectangleF(2f, 416f, TesterSurface.DesignWidth - 4f, 22f), 12f, warn, warn ? WarningInk : secondary, StringAlignment.Near);
        }

        // Amber, darkened on light themes until it is readable as text.
        Color WarningInk {
            get {
                if (VisualDesign.HighContrast) return palette.Foreground;
                Color c = ThemePalette.LevelColor(30, dark);
                for (int i = 0; i < 14 && ControlCenterTokens.Contrast(c, palette.WindowBackground) < 4.6; i++) c = ThemePalette.Blend(c, dark ? Color.White : Color.Black, 22);
                return c;
            }
        }

        void Card(Graphics g, RectangleF r, Color fill, Color border, float width, float radius) {
            CompactRenderer.Fill(g, r, fill, radius);
            using (var path = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, radius))
            using (var pen = new Pen(border, width)) g.DrawPath(pen, path);
        }

        void Card(Graphics g, RectangleF r) {
            Card(g, r, palette.Card, VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(dark ? 115 : 130, palette.Border), 1f, ControlCenterTokens.RadiusCard);
        }

        void Metric(Graphics g, RectangleF r, string title, string value, Color ink, float valueSize = 20f) {
            Card(g, r);
            CompactRenderer.DrawLabel(g, title, new RectangleF(r.X + 12f, r.Y + 8f, r.Width - 24f, 18f), 12f, false, secondary, StringAlignment.Near);
            CompactRenderer.DrawLabel(g, value, new RectangleF(r.X + 12f, r.Y + 28f, r.Width - 20f, 28f), valueSize, true, ink, StringAlignment.Near);
        }

        static RectangleF Column(int index, int count, float y, float height) {
            float w = (TesterSurface.DesignWidth - 2f - Gap * (count - 1)) / count;
            return new RectangleF(1f + index * (w + Gap), y, w, height);
        }

        void PaintMousePage(Graphics g) {
            bool measured = Mouse.MeasuredSliceCount > 0;
            Metric(g, Column(0, 5, 1f, 64f), Localization.T("tester.mouse.current", "当前"), HzText(Mouse.CurrentHzAt(Now)), palette.Foreground);
            Metric(g, Column(1, 5, 1f, 64f), Localization.T("tester.mouse.peak", "峰值"), HzText(Mouse.DisplayPeakHz), palette.Foreground);
            Metric(g, Column(2, 5, 1f, 64f), Localization.T("tester.mouse.average", "平均"), HzText(Mouse.AverageHz), palette.Foreground);
            Metric(g, Column(3, 5, 1f, 64f), Localization.T("tester.mouse.jitter", "间隔抖动"), measured ? Number(Mouse.JitterMs, "0.00") + " ms" : "\u2014", palette.Foreground);
            Metric(g, Column(4, 5, 1f, 64f), Localization.T("tester.mouse.steady", "稳定度"), measured ? Number(Mouse.SteadyPct, "0") + "%" : "\u2014", palette.Foreground);
            PaintChart(g, new RectangleF(1f, 74f, TesterSurface.DesignWidth - 2f, 232f));
            for (int i = 0; i < MouseHealthSampler.ButtonCount; i++) PaintButtonTile(g, Column(i, 5, 315f, 92f), (MouseTestButton)i);
        }

        // Reference rates for the axis. The highest one sits just below the top of the plot.
        internal static int[] ReferenceRates(double maxHz) {
            if (maxHz <= 1100) return new[] { 125, 500, 1000 };
            if (maxHz <= 2200) return new[] { 500, 1000, 2000 };
            if (maxHz <= 4400) return new[] { 1000, 2000, 4000 };
            return new[] { 2000, 4000, 8000 };
        }

        void PaintChart(Graphics g, RectangleF card) {
            Card(g, card);
            CompactRenderer.DrawLabel(g, Localization.T("tester.mouse.chart", "回报率曲线"), new RectangleF(card.X + 12f, card.Y + 8f, 300f, 18f), 12f, true, palette.Foreground, StringAlignment.Near);
            var plot = new RectangleF(card.X + 54f, card.Y + 34f, card.Width - 70f, card.Height - 48f);
            int count = Mouse.SampleCount;
            double max = 0;
            for (int i = 0; i < count; i++) max = Math.Max(max, Mouse.SampleAt(i).Hz);
            var rates = ReferenceRates(max);
            double top = rates[rates.Length - 1] * 1.12;
            Color grid = VisualDesign.HighContrast ? palette.Foreground : ThemePalette.Blend(palette.Card, palette.Muted, dark ? 90 : 80);
            using (var pen = new Pen(grid, 1f) { DashStyle = DashStyle.Dash })
            using (var axis = new Pen(grid, 1f)) {
                foreach (int rate in rates) {
                    float y = plot.Bottom - (float)(rate / top) * plot.Height;
                    g.DrawLine(pen, plot.X, y, plot.Right, y);
                    CompactRenderer.DrawLabel(g, rate.ToString(CultureInfo.InvariantCulture), new RectangleF(card.X + 8f, y - 8f, 40f, 16f), 11f, false, secondary, StringAlignment.Far);
                }
                g.DrawLine(axis, plot.X, plot.Bottom, plot.Right, plot.Bottom);
            }
            CompactRenderer.DrawLabel(g, "Hz", new RectangleF(card.X + 8f, plot.Bottom - 8f, 40f, 16f), 11f, false, secondary, StringAlignment.Far);
            if (count == 0) {
                CompactRenderer.DrawLabel(g, Localization.T("tester.mouse.chart_empty", "快速移动鼠标开始测速"), new RectangleF(plot.X, plot.Y + plot.Height * 0.38f, plot.Width, 24f), 13f, false, secondary, StringAlignment.Center);
                return;
            }
            // Newest sample is pinned to the right edge.
            float step = plot.Width / (MouseHealthSampler.MaxSamples - 1);
            var run = new List<PointF>(count);
            PointF last = PointF.Empty;
            using (var pen = new Pen(palette.Accent, 2f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                for (int i = 0; i < count; i++) {
                    var sample = Mouse.SampleAt(i);
                    if (sample.StartsBurst) { DrawRun(g, pen, run); run.Clear(); }
                    last = new PointF(plot.Right - (count - 1 - i) * step, plot.Bottom - (float)(Math.Min(sample.Hz, top) / top) * plot.Height);
                    run.Add(last);
                }
                DrawRun(g, pen, run);
            }
            using (var ring = new SolidBrush(palette.Card)) g.FillEllipse(ring, last.X - 6f, last.Y - 6f, 12f, 12f);
            using (var dot = new SolidBrush(palette.Accent)) g.FillEllipse(dot, last.X - 4f, last.Y - 4f, 8f, 8f);
        }

        static void DrawRun(Graphics g, Pen pen, List<PointF> run) {
            if (run.Count > 1) g.DrawLines(pen, run.ToArray());
            else if (run.Count == 1) g.DrawLine(pen, run[0].X - 0.5f, run[0].Y, run[0].X + 0.5f, run[0].Y);
        }

        static string ButtonName(MouseTestButton button) {
            switch (button) {
                case MouseTestButton.Left: return Localization.T("tester.mouse.button_left", "左键");
                case MouseTestButton.Right: return Localization.T("tester.mouse.button_right", "右键");
                case MouseTestButton.Middle: return Localization.T("tester.mouse.button_middle", "中键");
                case MouseTestButton.X1: return Localization.T("tester.mouse.button_x1", "侧键（后退）");
                default: return Localization.T("tester.mouse.button_x2", "侧键（前进）");
            }
        }

        void PaintButtonTile(Graphics g, RectangleF r, MouseTestButton button) {
            int clicks = Mouse.Clicks(button), chatters = Mouse.Chatters(button);
            bool faulty = chatters > 0;
            if (faulty) Card(g, r, VisualDesign.HighContrast ? palette.Card : ThemePalette.Blend(palette.Card, bad, dark ? 38 : 22), bad, 1.8f, ControlCenterTokens.RadiusCard);
            else Card(g, r);
            float x = r.X + 12f, w = r.Width - 20f;
            CompactRenderer.DrawLabel(g, ButtonName(button), new RectangleF(x, r.Y + 8f, w, 18f), 12f, false, faulty ? palette.Foreground : secondary, StringAlignment.Near);
            CompactRenderer.DrawLabel(g, Localization.Format("tester.mouse.click_count", "{0} 次", clicks), new RectangleF(x, r.Y + 29f, w, 28f), 20f, true, palette.Foreground, StringAlignment.Near);
            string state = faulty ? Localization.Format("tester.mouse.chatter_count", "双击异常 {0} 次", chatters)
                : clicks > 0 ? Localization.T("tester.mouse.button_ok", "暂无异常") : Localization.T("tester.mouse.button_untested", "未测试");
            Color ink = faulty ? bad : clicks > 0 ? good : secondary;
            CompactRenderer.DrawLabel(g, state, new RectangleF(x, r.Y + 64f, w, 18f), 12f, faulty, ink, StringAlignment.Near);
        }

        void PaintKeyboardPage(Graphics g) {
            Metric(g, Column(0, 5, 1f, 64f), Localization.T("tester.keyboard.held", "正在按下"), Keyboard.HeldCount.ToString(CultureInfo.InvariantCulture), palette.Foreground);
            Metric(g, Column(1, 5, 1f, 64f), Localization.T("tester.keyboard.peak", "最多同时按下"), Keyboard.PeakHeld.ToString(CultureInfo.InvariantCulture), palette.Foreground);
            Metric(g, Column(2, 5, 1f, 64f), Localization.T("tester.keyboard.kps", "每秒按键"), Number(Keyboard.KpsAt(Now), "0.0"), palette.Foreground);
            var wide = RectangleF.Union(Column(3, 5, 1f, 64f), Column(4, 5, 1f, 64f));
            bool faulty = Keyboard.ChatterKeys().Count > 0;
            Metric(g, wide, Localization.T("tester.keyboard.chatter", "轴体连击"), ChatterSummary(Keyboard), faulty ? bad : palette.Foreground, 14f);

            var card = new RectangleF(1f, 74f, TesterSurface.DesignWidth - 2f, 296f);
            Card(g, card);
            float pad = 12f, unitX = (card.Width - pad * 2f) / TesterKeyLayout.UnitsWide, unitY = (card.Height - pad * 2f) / TesterKeyLayout.UnitsHigh;
            foreach (var key in TesterKeyLayout.Keys) {
                var r = new RectangleF(card.X + pad + key.X * unitX + 1.5f, card.Y + pad + key.Y * unitY + 1.5f, key.W * unitX - 3f, key.H * unitY - 3f);
                PaintKey(g, r, key.Label, Keyboard.IsHeld(key.Id), Keyboard.IsTested(key.Id), Keyboard.Chatters(key.Id) > 0);
            }
            PaintLegend(g, 378f);
        }

        void PaintKey(Graphics g, RectangleF r, string label, bool isHeld, bool tested, bool faulty) {
            bool hc = VisualDesign.HighContrast;
            Color fill = hc ? palette.Card : palette.RaisedSurface, ink = hc ? palette.Foreground : secondary, border = hc ? palette.Foreground : palette.Border;
            float width = 1f;
            if (tested) {
                ink = palette.Foreground;
                if (!hc) { fill = ThemePalette.Blend(palette.Card, good, dark ? 70 : 48); border = ThemePalette.Blend(palette.Card, good, 150); }
                else width = 2f;
            }
            if (faulty) {
                if (!hc) { fill = ThemePalette.Blend(palette.Card, bad, dark ? 64 : 40); border = bad; }
                width = hc ? 3f : 2f;
            }
            if (isHeld) { fill = palette.Selected; ink = palette.SelectedForeground; if (!faulty) border = palette.Selected; }
            Card(g, r, fill, border, width, 5f);
            // The label area is wider than the cap: GDI+ reserves side padding that would cut "Home" short.
            CompactRenderer.DrawLabel(g, label, RectangleF.Inflate(r, 4f, 0f), label.Length > 3 ? 9f : 11f, tested || isHeld, ink, StringAlignment.Center);
            // A second cue beside the colour.
            if (faulty) CompactRenderer.DrawLabel(g, "!", new RectangleF(r.Right - 9f, r.Y + 1f, 8f, 12f), 11f, true, isHeld ? ink : hc ? palette.Foreground : bad, StringAlignment.Center);
        }

        void PaintLegend(Graphics g, float y) {
            var labels = new[] {
                Localization.T("tester.keyboard.legend_idle", "未测试"),
                Localization.T("tester.keyboard.legend_held", "按住中"),
                Localization.T("tester.keyboard.legend_ok", "已通过"),
                Localization.T("tester.keyboard.legend_bad", "疑似连击")
            };
            float x = 4f;
            for (int i = 0; i < labels.Length; i++) {
                PaintKey(g, new RectangleF(x, y + 5f, 18f, 18f), "", i == 1, i >= 1, i == 3);
                float w = CompactRenderer.MeasureSingleLineWidth(g, labels[i], 12f, false) + 8f;
                CompactRenderer.DrawLabel(g, labels[i], new RectangleF(x + 24f, y + 3f, w, 22f), 12f, false, secondary, StringAlignment.Near);
                x += 24f + w + 14f;
            }
        }

        // Current state as an image, without showing the window.
        internal Bitmap RenderPreview() {
            CreateControl();
            PerformLayout();
            var bitmap = new Bitmap(Math.Max(1, ClientSize.Width), Math.Max(1, ClientSize.Height));
            using (var g = Graphics.FromImage(bitmap)) g.Clear(BackColor);
            foreach (Control part in Controls) {
                if (part.Width > 0 && part.Height > 0) part.DrawToBitmap(bitmap, part.Bounds);
            }
            return bitmap;
        }
    }
}
