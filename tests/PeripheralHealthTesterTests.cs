using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// Synthetic timestamps and a fake Raw Input API only: no real registration, device or user data is touched.
static class PeripheralHealthTesterTests {
    const int LeakCycles = 50, MaxHandleDelta = 15;
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static int checks, failures;
    static string output;

    [DllImport("user32.dll")] static extern uint GetGuiResources(IntPtr process, uint flags);

    static void Check(bool condition, string message) {
        checks++;
        if (condition) return;
        failures++;
        Console.WriteLine("FAIL " + message);
    }

    static bool Near(double actual, double expected, double tolerance) { return Math.Abs(actual - expected) <= tolerance; }

    static void Run(string name, Action test) {
        int before = failures;
        try { test(); } catch (Exception ex) { failures++; Console.WriteLine("FAIL " + name + ": " + ex); }
        if (failures == before) Console.WriteLine("PASS " + name);
    }

    // Feeds a constant rate and returns the time of the last report.
    static double Feed(MouseHealthSampler s, double fromMs, double seconds, double hz) {
        int n = (int)Math.Round(seconds * hz);
        for (int i = 1; i <= n; i++) s.AddMotion(fromMs + i * 1000.0 / hz);
        return fromMs + n * 1000.0 / hz;
    }

    // ---- mouse ----

    static void MouseRates() {
        foreach (int hz in new[] { 125, 1000, 4000, 8000 }) {
            var s = new MouseHealthSampler();
            s.AddMotion(1000);
            double end = Feed(s, 1000, 3, hz);
            string at = " at " + hz + " Hz";
            Check(Near(s.CurrentHz, hz, hz * 0.001) && Near(s.CurrentHzAt(end + 1), hz, hz * 0.001), "current rate" + at + " (" + s.CurrentHz + ")");
            Check(Near(s.AverageHz, hz, hz * 0.001), "average rate" + at + " (" + s.AverageHz + ")");
            Check(Near(s.PeakHz, hz, hz * 0.001), "peak rate" + at + " (" + s.PeakHz + ")");
            Check(Near(s.JitterMs, 0, 0.0001), "no jitter for a perfect clock" + at + " (" + s.JitterMs + ")");
            Check(Near(s.SteadyPct, 100, 0.001), "a constant rate is 100% steady" + at);
            Check(s.CurrentHzAt(end + 500) == 0, "current rate drops to zero once the mouse rests" + at);
        }
        var alternating = new MouseHealthSampler();
        double t = 0;
        alternating.AddMotion(t);
        for (int i = 0; i < 4000; i++) alternating.AddMotion(t += i % 2 == 0 ? 0.5 : 1.5);
        Check(Near(alternating.JitterMs, 0.5, 0.001) && Near(alternating.AverageHz, 1000, 2), "0.5/1.5 ms intervals give 0.5 ms jitter (" + alternating.JitterMs + ")");
    }

    static void MouseRingAndInvalidTimes() {
        var s = new MouseHealthSampler();
        s.AddMotion(0);
        double end = Feed(s, 0, 7, 1000);
        Check(s.SampleCount == MouseHealthSampler.MaxSamples && MouseHealthSampler.MaxSamples == 120, "chart is about to roll over");
        Feed(s, end, 1, 2000);
        Check(s.SampleCount == 120, "chart keeps 120 samples (" + s.SampleCount + ")");
        Check(Near(s.SampleAt(119).Hz, 2000, 2) && Near(s.SampleAt(100).Hz, 2000, 2) && Near(s.SampleAt(99).Hz, 1000, 2) && Near(s.SampleAt(0).Hz, 1000, 2), "oldest samples were replaced, newest is last");
        bool threw = false;
        try { s.SampleAt(120); } catch (ArgumentOutOfRangeException) { threw = true; }
        Check(threw, "reading outside the ring is rejected");

        var bad = new MouseHealthSampler();
        bad.AddMotion(100);
        double last = Feed(bad, 100, 1, 1000);
        double avg = bad.AverageHz, jit = bad.JitterMs;
        int count = bad.SampleCount;
        Check(!bad.AddMotion(last) && !bad.AddMotion(last - 50) && !bad.AddMotion(Double.NaN) && !bad.AddMotion(Double.PositiveInfinity), "dt <= 0 and non-finite times are refused");
        Check(bad.AverageHz == avg && bad.JitterMs == jit && bad.SampleCount == count, "refused times change nothing");
        Check(bad.AddMotion(last + 1), "a normal report still counts afterwards");
    }

    static void MouseWarmupAndSteady() {
        var s = new MouseHealthSampler();
        s.AddMotion(0);
        double t = Feed(s, 0, 0.5, 125); // slow start inside the warm-up window
        // 125 Hz closes its slices at 256 and 512 ms, so give the second one its last report.
        t = Feed(s, t, 0.016, 125);
        Check(s.MeasuredSliceCount == 0 && s.AverageHz == 0 && s.SteadyPct == 0, "the first two 250 ms slices are not measured (" + s.MeasuredSliceCount + ")");
        Check(s.SampleCount > 0, "the live chart still shows the warm-up");
        t = Feed(s, t, 2, 1000);
        Check(s.MeasuredSliceCount >= 7 && Near(s.AverageHz, 1000, 25) && s.AverageHz > 970, "warm-up does not drag the average down (" + s.AverageHz + ")");

        // A new burst after a pause gets its own warm-up.
        int before = s.MeasuredSliceCount;
        double avg = s.AverageHz;
        s.AddMotion(t + 1000);
        Feed(s, t + 1000, 0.5, 200);
        Check(s.MeasuredSliceCount == before && s.AverageHz == avg, "every burst excludes its own first 0.5 s");
        bool gap = false;
        for (int i = 1; i < s.SampleCount; i++) gap |= s.SampleAt(i).StartsBurst;
        Check(gap, "the chart breaks its line between bursts");

        var spiky = new MouseHealthSampler();
        spiky.AddMotion(0);
        t = Feed(spiky, 0, 0.5, 1000);
        for (int i = 0; i < 8; i++) t = Feed(spiky, t, 0.25, i % 4 == 3 ? 500 : 1000);
        Check(spiky.MeasuredSliceCount == 8 && Near(spiky.SteadyPct, 75, 0.001), "2 of 8 slices dropping to 500 Hz give 75% (" + spiky.SteadyPct + ")");
        Check(Near(spiky.PeakHz, 1000, 1) && Near(spiky.AverageHz, 875, 2), "peak and average of the spiky run (" + spiky.AverageHz + ")");

        var edge = new MouseHealthSampler();
        edge.AddMotion(0);
        t = Feed(edge, 0, 0.75, 1000);
        t = Feed(edge, t, 0.25, 900);
        Check(edge.MeasuredSliceCount == 2 && Near(edge.SteadyPct, 100, 0.001), "exactly 90% of the peak still counts as steady");
        Feed(edge, t, 0.25, 880);
        Check(edge.MeasuredSliceCount == 3 && Near(edge.SteadyPct, 200.0 / 3, 0.001), "88% of the peak does not (" + edge.SteadyPct + ")");
    }

    static void MouseLateReportsAndDevices() {
        // 1000 Hz mouse, the window repaints for 9 ms every 40 ms and then reads the queued reports in one go.
        var s = new MouseHealthSampler();
        s.AddMotion(0);
        for (int ms = 1; ms <= 4000; ms++) {
            int phase = ms % 40;
            bool late = phase >= 1 && phase <= 9;
            s.AddMotion(late ? ms - phase + 9 + phase * 0.01 : (double)ms, 0, !late);
        }
        double min = Double.MaxValue, max = 0;
        for (int i = 0; i < s.SampleCount; i++) { min = Math.Min(min, s.SampleAt(i).Hz); max = Math.Max(max, s.SampleAt(i).Hz); }
        Check(Near(s.JitterMs, 0, 0.001), "own repaint pauses are not reported as mouse jitter (" + s.JitterMs + ")");
        Check(min > 995 && max < 1005 && Near(s.AverageHz, 1000, 2) && s.SteadyPct == 100, "own repaint pauses do not bend the curve (" + min + ".." + max + ")");

        var two = new MouseHealthSampler();
        for (int ms = 0; ms <= 2000; ms++) { two.AddMotion(ms, 1); two.AddMotion(ms + 0.5, 2); }
        Check(Near(two.AverageHz, 1000, 2), "two mice moving together are not added up (" + two.AverageHz + ")");
        Check(two.AddMotion(3000, 2) && two.MeasuredSliceCount == 0, "another mouse starts from scratch");
    }

    static void MouseButtons() {
        Check(MouseHealthSampler.ChatterThresholdMs == 60.0 && KeyboardHealthSampler.ChatterThresholdMs == 60.0, "chatter threshold is 60 ms");
        var s = new MouseHealthSampler();
        s.AddButtonDown(MouseTestButton.Left, 0);
        Check(s.Clicks(MouseTestButton.Left) == 1 && s.TotalChatters == 0, "the first click is never chatter");
        s.AddButtonDown(MouseTestButton.Left, 60);
        Check(s.Chatters(MouseTestButton.Left) == 0, "exactly 60 ms is a normal click");
        s.AddButtonDown(MouseTestButton.Left, 119.9);
        Check(s.Clicks(MouseTestButton.Left) == 3 && s.Chatters(MouseTestButton.Left) == 1, "59.9 ms is chatter");
        s.AddButtonDown(MouseTestButton.Right, 121);
        Check(s.Chatters(MouseTestButton.Right) == 0, "buttons are judged separately");
        Check(!s.AddButtonDown(MouseTestButton.Left, 50) && s.Clicks(MouseTestButton.Left) == 3, "a time running backwards is ignored");
        foreach (var b in new[] { MouseTestButton.Middle, MouseTestButton.X1, MouseTestButton.X2 }) {
            s.AddButtonDown(b, 1000);
            s.AddButtonDown(b, 1030);
            Check(s.Clicks(b) == 2 && s.Chatters(b) == 1, b + " is tracked");
        }
        s.AddMotion(2000);
        Feed(s, 2000, 1, 1000);
        s.Reset();
        bool clean = s.TotalChatters == 0 && s.SampleCount == 0 && s.MeasuredSliceCount == 0 && s.CurrentHz == 0 && s.PeakHz == 0 && s.AverageHz == 0 && s.JitterMs == 0 && s.SteadyPct == 0;
        for (int i = 0; i < MouseHealthSampler.ButtonCount; i++) clean &= s.Clicks((MouseTestButton)i) == 0;
        Check(clean, "Reset clears the whole mouse state");
        s.AddButtonDown(MouseTestButton.Left, 130);
        Check(s.TotalChatters == 0 && s.AddMotion(1), "Reset also forgets the last times");
    }

    static void MousePause() {
        var s = new MouseHealthSampler();
        s.AddMotion(0);
        double t = Feed(s, 0, 2, 1000);
        s.AddButtonDown(MouseTestButton.Left, t);
        double avg = s.AverageHz, steady = s.SteadyPct;
        int samples = s.SampleCount;
        s.Pause();
        Feed(s, t, 2, 125);
        Check(!s.AddButtonDown(MouseTestButton.Left, t + 10), "paused clicks are ignored");
        Check(s.AverageHz == avg && s.SteadyPct == steady && s.SampleCount == samples && s.CurrentHzAt(t + 1) == 0, "125 Hz background reports are not counted while paused");
        s.Resume();
        s.AddMotion(t + 20);
        Feed(s, t + 20, 0.5, 125);
        Check(s.AverageHz == avg, "measuring starts with a fresh warm-up after resuming");
        s.AddButtonDown(MouseTestButton.Left, t + 30);
        Check(s.TotalChatters == 0, "a click across the pause is not chatter");
    }

    // ---- keyboard ----

    static void KeyboardChatter() {
        const int E = 0x12, Space = 0x39;
        var s = new KeyboardHealthSampler();
        Check(s.KeyDown(E, 0) && s.IsHeld(E) && s.HeldCount == 1, "a press is held");
        for (int i = 1; i <= 20; i++) Check(!s.KeyDown(E, i * 5), "auto-repeat is ignored");
        Check(s.Chatters(E) == 0 && s.HeldCount == 1, "auto-repeat never counts as chatter");
        s.KeyUp(E, 200);
        s.KeyDown(E, 260);
        Check(s.Chatters(E) == 0, "60 ms after release is a normal press");
        s.KeyUp(E, 300);
        s.KeyDown(E, 359.9);
        Check(s.Chatters(E) == 1, "59.9 ms after release is chatter");
        s.KeyUp(E, 400);
        s.KeyDown(Space, 405);
        Check(s.Chatters(Space) == 0, "another key within 60 ms is normal typing");
        s.KeyDown(E, 410);
        s.KeyUp(Space, 420);
        s.KeyDown(Space, 430);
        var keys = s.ChatterKeys();
        Check(keys.Count == 2 && keys[0].Key == E && keys[0].Value == 2 && keys[1].Key == Space && keys[1].Value == 1, "worst key is listed first");
        Check(PeripheralHealthTesterDialog.ChatterSummary(s).EndsWith("E(2), Space(1)", StringComparison.Ordinal), "summary reads " + PeripheralHealthTesterDialog.ChatterSummary(s));
        Check(!s.KeyUp(0x99, 500) && !s.IsTested(0x99), "a release without a press is ignored");
        s.ReleaseAll();
        s.KeyDown(E, 440);
        Check(s.HeldCount == 1 && s.Chatters(E) == 2, "losing focus releases keys without inventing chatter");
        s.Reset();
        Check(s.HeldCount == 0 && s.PeakHeld == 0 && s.TestedCount == 0 && s.KpsAt(441) == 0 && s.ChatterKeys().Count == 0 && !s.IsTested(E), "Reset clears the whole keyboard state");
        s.KeyDown(E, 442);
        Check(s.Chatters(E) == 0, "Reset forgets the last release");
    }

    static void KeyboardPeakAndKps() {
        var s = new KeyboardHealthSampler();
        for (int k = 1; k <= 6; k++) s.KeyDown(k, k);
        s.KeyUp(1, 10); s.KeyUp(2, 11);
        s.KeyDown(20, 100);
        Check(s.HeldCount == 5 && s.PeakHeld == 6, "peak stays at the largest chord");
        for (int k = 30; k < 36; k++) s.KeyDown(k, 200 + k);
        Check(s.HeldCount == 11 && s.PeakHeld == 11, "a larger chord raises the peak");

        var kps = new KeyboardHealthSampler();
        for (int i = 0; i < 20; i++) { kps.KeyDown(5, i * 100); kps.KeyUp(5, i * 100 + 20); }
        Check(Near(kps.KpsAt(1900), 10, 0.001), "10 presses per second over 2 s (" + kps.KpsAt(1900) + ")");
        Check(Near(kps.KpsAt(2950), 5, 0.001), "old presses leave the window (" + kps.KpsAt(2950) + ")");
        Check(kps.KpsAt(4000) == 0, "the rate returns to zero");
    }

    static void KeyLayoutAndDecoding() {
        var ids = new HashSet<int>();
        var keys = TesterKeyLayout.Keys;
        Check(keys.Length == 104, "full ANSI layout has 104 keys (" + keys.Length + ")");
        for (int i = 0; i < keys.Length; i++) {
            var a = keys[i];
            Check(ids.Add(a.Id), "unique key id " + a.Name);
            Check(a.X >= 0 && a.Y >= 0 && a.X + a.W <= TesterKeyLayout.UnitsWide && a.Y + a.H <= TesterKeyLayout.UnitsHigh, a.Name + " lies inside the board");
            for (int j = i + 1; j < keys.Length; j++) {
                var b = keys[j];
                bool overlap = a.X < b.X + b.W - 0.001f && b.X < a.X + a.W - 0.001f && a.Y < b.Y + b.H - 0.001f && b.Y < a.Y + a.H - 0.001f;
                if (overlap) Check(false, a.Name + " overlaps " + b.Name);
            }
        }
        int id; bool down;
        Check(TesterKeyLayout.TryDecode(0x1E, 0, 0x41, out id, out down) && down && TesterKeyLayout.NameOf(id) == "A", "A press");
        Check(TesterKeyLayout.TryDecode(0x1E, 1, 0x41, out id, out down) && !down, "A release");
        Check(TesterKeyLayout.TryDecode(0x1D, 2, 0x11, out id, out down) && TesterKeyLayout.NameOf(id) == "RCtrl", "right Ctrl differs from left Ctrl");
        Check(TesterKeyLayout.TryDecode(0x1C, 2, 0x0D, out id, out down) && TesterKeyLayout.NameOf(id) == "NumEnter", "keypad Enter differs from Enter");
        Check(TesterKeyLayout.TryDecode(0x36, 0, 0x10, out id, out down) && TesterKeyLayout.NameOf(id) == "RShift", "right Shift");
        Check(TesterKeyLayout.TryDecode(0x1D, 4, 0x13, out id, out down) && TesterKeyLayout.NameOf(id) == "Pause", "Pause uses the E1 prefix");
        Check(TesterKeyLayout.TryDecode(0x45, 0, 0x90, out id, out down) && TesterKeyLayout.NameOf(id) == "NumLk", "NumLock");
        Check(!TesterKeyLayout.TryDecode(0x45, 0, 0xFF, out id, out down) && !TesterKeyLayout.TryDecode(0x2A, 2, 0x10, out id, out down)
            && !TesterKeyLayout.TryDecode(0x36, 2, 0x10, out id, out down) && !TesterKeyLayout.TryDecode(0xFF, 0, 0x41, out id, out down), "synthetic packets are not keys");
        Check(TesterKeyLayout.TryDecode(0x73, 0, 0xC1, out id, out down) && TesterKeyLayout.NameOf(id) == Localization.T("tester.keyboard.other_key", "其他键"), "keys outside the picture still count");
    }

    // ---- raw input ----

    sealed class FakeApi : TesterRawInputApi {
        internal readonly List<TesterRawDevice> Table = new List<TesterRawDevice>();
        internal readonly List<TesterRawDevice> Calls = new List<TesterRawDevice>();
        internal bool Fail, FailSnapshot, WindowsAlive = true;

        internal override bool Register(TesterRawDevice[] devices) {
            Calls.AddRange(devices);
            if (Fail) return false;
            foreach (var d in devices) {
                Table.RemoveAll(delegate(TesterRawDevice x) { return x.UsagePage == d.UsagePage && x.Usage == d.Usage; });
                if ((d.Flags & TesterRawInputLease.Remove) == 0) Table.Add(d);
            }
            return true;
        }
        internal override TesterRawDevice[] Registered() {
            if (FailSnapshot) return null;
            // Match Win32 GetRegisteredRawInputDevices: RIDEV_DEVNOTIFY (0x2000) is omitted on read-back.
            var snapshot = new TesterRawDevice[Table.Count];
            for (int i = 0; i < Table.Count; i++) {
                snapshot[i] = Table[i];
                snapshot[i].Flags &= ~TesterRawInputLease.DeviceNotify;
            }
            return snapshot;
        }
        internal override bool IsWindow(IntPtr window) { return WindowsAlive; }
        internal TesterRawDevice Get(ushort usage) { return Table.Find(delegate(TesterRawDevice d) { return d.UsagePage == 1 && d.Usage == usage; }); }
        internal int Removes { get { return Calls.FindAll(delegate(TesterRawDevice d) { return d.Flags == TesterRawInputLease.Remove; }).Count; } }
    }

    static void RawInputLease() {
        Check(Marshal.SizeOf(typeof(TesterRawDevice)) == 16 && Marshal.SizeOf(typeof(TesterRawHeader)) == 24 && Marshal.SizeOf(typeof(TesterRawInput)) == 48, "native structure sizes match Win32 x64");
        var target = new IntPtr(0x1234);
        var regs = TesterRawInputLease.ForegroundRegistrations(target);
        Check(regs.Length == 2 && regs[0].UsagePage == 1 && regs[0].Usage == 2 && regs[1].UsagePage == 1 && regs[1].Usage == 6
            && regs[0].Flags == 0 && regs[1].Flags == 0 && regs[0].Target == target, "mouse and keyboard are requested with dwFlags = 0");

        var api = new FakeApi();
        var lease = new TesterRawInputLease(api);
        lease.Release();
        Check(api.Calls.Count == 0, "releasing without a registration does nothing");
        Check(lease.Acquire(target) && lease.Active && lease.Acquire(target) && api.Calls.Count == 2, "acquiring twice registers once");
        lease.Release(); lease.Release(); lease.Dispose();
        Check(api.Table.Count == 0 && api.Removes == 2, "both usages are removed exactly once");
        Check(!lease.Acquire(IntPtr.Zero), "a missing window is refused");

        // The tray's own activity listener must get its registration back.
        var tray = MouseActivityNative.RegistrationsFor(new IntPtr(0x99), false);
        foreach (var r in tray) api.Table.Add(new TesterRawDevice { UsagePage = r.UsagePage, Usage = r.Usage, Flags = r.Flags, Target = r.Target });
        lease.Acquire(target);
        Check(api.Get(2).Target == target && api.Get(6).Target == target && api.Get(2).Flags == 0, "the tester listens in the foreground only");
        lease.Release();
        Check(api.Get(2).Target == new IntPtr(0x99) && api.Get(6).Target == new IntPtr(0x99) && api.Get(2).Flags == tray[0].Flags && api.Get(6).Flags == tray[1].Flags, "the tray registration is restored unchanged");

        lease.Acquire(target);
        api.WindowsAlive = false;
        lease.Release();
        Check(api.Table.Count == 0, "a dead window is not registered again");

        api.WindowsAlive = true;
        lease.Acquire(target);
        api.Table.Clear();
        api.Table.Add(new TesterRawDevice { UsagePage = 1, Usage = 2, Flags = 0, Target = new IntPtr(0x77) });
        lease.Release();
        Check(api.Table.Count == 1 && api.Get(2).Target == new IntPtr(0x77), "a registration taken over by someone else is left alone");

        api.Fail = true;
        Check(!lease.Acquire(new IntPtr(5)) && !lease.Active, "a refused registration is reported");
        api.Fail = false;
        api.FailSnapshot = true;
        Check(!lease.Acquire(new IntPtr(6)) && !lease.Active, "a failed snapshot refuses to steal Raw Input");
        api.FailSnapshot = false;

        // DisplayPeakHz never falls below CurrentHz even when a short 50 ms window peaks slightly above 250 ms slices.
        var sampler = new MouseHealthSampler();
        double t = 0;
        for (int i = 0; i < 400; i++) { t += 1.0; sampler.AddMotion(t, 1, true); }
        for (int i = 0; i < 1600; i++) { t += 0.25 + ((i % 7 == 0) ? 0.035 : ((i % 11 == 0) ? -0.025 : 0.0)); sampler.AddMotion(t, 1, true); }
        Check(sampler.DisplayPeakHz >= sampler.CurrentHz && sampler.DisplayPeakHz >= sampler.PeakHz, "DisplayPeakHz stays >= CurrentHz and PeakHz");
    }

    static TesterRawInput MouseInput(int dx, ushort buttons) {
        return new TesterRawInput { Header = new TesterRawHeader { Type = 0, Device = new IntPtr(1) }, Body = new TesterRawBody { LastX = dx, ButtonFlags = buttons } };
    }
    static TesterRawInput KeyInput(ushort make, ushort flags) {
        return new TesterRawInput { Header = new TesterRawHeader { Type = 1, Device = new IntPtr(2) }, Body = new TesterRawBody { MakeCode = make, KeyFlags = flags, VirtualKey = 0x41 } };
    }

    static void Invoke(Form dialog, string method, params object[] args) {
        dialog.GetType().GetMethod(method, Private).Invoke(dialog, args);
    }

    static void DialogLifecycle() {
        var api = new FakeApi();
        using (var d = new PeripheralHealthTesterDialog(ThemePalette.Current(true), true, api)) {
            d.CreateControl();
            var handle = d.Handle;
            Check(!d.Capturing && api.Calls.Count == 0, "nothing is registered before the window is active");
            Invoke(d, "OnActivated", EventArgs.Empty);
            Check(d.Capturing && api.Get(2).Target == handle && api.Get(6).Target == handle, "activation registers this window");

            var motion = MouseInput(3, 0);
            for (int i = 0; i <= 2000; i++) d.HandleRawInput(ref motion, i);
            var press = KeyInput(0x1E, 0);
            d.HandleRawInput(ref press, 2001);
            Check(Near(d.Mouse.AverageHz, 1000, 1) && d.Keyboard.TestedCount == 0, "the mouse page counts mouse input only");
            string normalHint = d.HintText;

            Invoke(d, "OnDeactivate", EventArgs.Empty);
            Check(!d.Capturing && api.Table.Count == 0 && d.BackgroundPaused && d.Mouse.Paused, "losing the foreground unregisters and pauses");
            Check(d.HintText != normalHint && d.HintText.Contains("125 Hz") && d.HintText.Contains("Windows 11"), "the pause explains the Windows 11 limit");
            Invoke(d, "OnActivated", EventArgs.Empty);
            Check(d.Capturing && !d.BackgroundPaused && !d.Mouse.Paused && d.HintText == normalHint, "coming back resumes");

            d.SelectTab(PeripheralHealthTesterDialog.KeyboardTab);
            d.HandleRawInput(ref press, 3000);
            d.HandleRawInput(ref motion, 3001);
            Check(d.ActiveTab == 1 && d.Keyboard.HeldCount == 1 && Near(d.Mouse.AverageHz, 1000, 1), "the keyboard page counts keys only");
            object[] escape = { new Message(), Keys.Escape };
            Check((bool)typeof(PeripheralHealthTesterDialog).GetMethod("ProcessCmdKey", Private).Invoke(d, escape) && !d.IsDisposed, "Esc is a testable key on the keyboard page");
            object[] altF4 = { new Message(), Keys.Alt | Keys.F4 };
            Check(!(bool)typeof(PeripheralHealthTesterDialog).GetMethod("ProcessCmdKey", Private).Invoke(d, altF4), "Alt+F4 stays available");
            d.SelectTab(PeripheralHealthTesterDialog.MouseTab);
            Check(d.Keyboard.HeldCount == 0 && d.Keyboard.IsTested(0x1E), "leaving the page releases held keys but keeps results");
            Invoke(d, "ResetActive");
            Check(d.Mouse.SampleCount == 0 && d.Keyboard.IsTested(0x1E), "the reset button clears the visible page");

            Invoke(d, "OnFormClosing", new FormClosingEventArgs(CloseReason.UserClosing, false));
            Check(!d.Capturing && api.Table.Count == 0, "closing unregisters");
            Invoke(d, "OnActivated", EventArgs.Empty);
        }
        Check(api.Table.Count == 0 && api.Removes == 6, "disposing unregisters exactly once (" + api.Removes + ")");

        api.Fail = true;
        using (var d = new PeripheralHealthTesterDialog(ThemePalette.Current(false), false, api)) {
            if (d.Handle == IntPtr.Zero) throw new Exception("no window");
            string normal = d.HintText;
            Invoke(d, "OnActivated", EventArgs.Empty);
            Check(!d.Capturing && d.HintText != normal, "a failed registration is shown to the user");
        }
    }

    // ---- rendering ----

    static void FillSamples(PeripheralHealthTesterDialog d) {
        d.Mouse.AddMotion(0);
        double t = Feed(d.Mouse, 0, 2, 1000);
        t = Feed(d.Mouse, t, 0.5, 700);
        t = Feed(d.Mouse, t, 1, 1000);
        d.Mouse.AddMotion(t + 400);
        Feed(d.Mouse, t + 400, 2, 950);
        for (int i = 0; i < 12; i++) d.Mouse.AddButtonDown(MouseTestButton.Left, i * 200);
        d.Mouse.AddButtonDown(MouseTestButton.Left, 2230);
        d.Mouse.AddButtonDown(MouseTestButton.Right, 100);
        foreach (int key in new[] { 0x10, 0x11, 0x12, 0x13, 0x1E, 0x1F, 0x20, 0x39, 0x3B, 0x4C }) { d.Keyboard.KeyDown(key, 0); d.Keyboard.KeyUp(key, 20); }
        d.Keyboard.KeyDown(0x12, 40); d.Keyboard.KeyUp(0x12, 60); d.Keyboard.KeyDown(0x12, 80); d.Keyboard.KeyUp(0x12, 100);
        d.Keyboard.KeyDown(0x39, 50); d.Keyboard.KeyUp(0x39, 70);
        d.Keyboard.KeyDown(0x1E, 500); d.Keyboard.KeyDown(0x2A, 500); d.Keyboard.KeyDown(0x4E, 500);
    }

    static int Colors(Bitmap bmp, Rectangle area) {
        var seen = new HashSet<int>();
        area.Intersect(new Rectangle(Point.Empty, bmp.Size));
        for (int y = area.Top; y < area.Bottom; y += 2) for (int x = area.Left; x < area.Right; x += 2) seen.Add(bmp.GetPixel(x, y).ToArgb());
        return seen.Count;
    }

    static void CheckLayout(PeripheralHealthTesterDialog d, float scale, string at) {
        var client = d.ClientRectangle;
        var parts = new List<Control>();
        foreach (Control c in d.Controls) parts.Add(c);
        Check(parts.Count == 5, "five parts" + at);
        for (int i = 0; i < parts.Count; i++) {
            Check(client.Contains(parts[i].Bounds) && parts[i].Width > 0 && parts[i].Height > 0, parts[i].Name + " is inside the window" + at + " " + parts[i].Bounds + " in " + client);
            for (int j = i + 1; j < parts.Count; j++) Check(!parts[i].Bounds.IntersectsWith(parts[j].Bounds), parts[i].Name + " and " + parts[j].Name + " do not overlap" + at);
        }
        using (var font = new Font("Microsoft YaHei UI", 12f * scale, FontStyle.Bold, GraphicsUnit.Pixel)) {
            foreach (string name in new[] { "HardwareTesterResetButton", "HardwareTesterCloseButton" }) {
                var button = d.Controls[name];
                var need = TextRenderer.MeasureText(button.Text, font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                Check(button.Width >= need.Width + 12 * scale && button.Width <= need.Width + 60 * scale, name + " width suits its text" + at + " (" + button.Size + ")");
                Check(Near(button.Height, 30 * scale, 1), name + " height scales once" + at + " (" + button.Size + ")");
            }
            var tabs = (ControlCenterSegments)d.Controls["HardwareTesterTabs"];
            Check(Near(tabs.Width, tabs.NaturalWidth * scale, 1) && Near(tabs.Height, 30 * scale, 1), "tabs scale once" + at + " (" + tabs.Size + ")");
        }
        var privacy = d.Controls["HardwareTesterPrivacyLabel"];
        Check(TextRenderer.MeasureText(privacy.Text, privacy.Font).Width <= privacy.Width, "privacy note fits" + at);
    }

    // No label drawn on the page may be cut off.
    static void CheckPageText(PeripheralHealthTesterDialog d, string at) {
        var labels = new List<DrawnLabel>();
        CompactRenderer.LabelObserver = delegate(DrawnLabel l) { labels.Add(l); };
        try { using (d.RenderPreview()) { } } finally { CompactRenderer.LabelObserver = null; }
        Check(labels.Count > 20, "page text is drawn" + at);
        using (var bmp = new Bitmap(8, 8)) using (var g = Graphics.FromImage(bmp)) {
            foreach (var l in labels) {
                if (String.IsNullOrEmpty(l.Text)) continue;
                using (var font = new Font(l.Family, l.FontSize, l.Bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel)) {
                    // Same padding as the real drawing: beyond this the text would end in an ellipsis.
                    float w = g.MeasureString(l.Text, font).Width;
                    Check(w <= l.LogicalRect.Width + 0.5f, "'" + l.Text + "' fits" + at + " (" + w + " > " + l.LogicalRect.Width + ")");
                }
            }
        }
    }

    static void Rendering() {
        var prevDpi = DialogDpi.DeviceDpiReader;
        var prevArea = ThemedDialog.WorkingAreaProvider;
        var prevHc = VisualDesign.HighContrastOverride;
        try {
            ThemedDialog.WorkingAreaProvider = delegate { return new Rectangle(0, 0, 3840, 2160); };
            foreach (string theme in new[] { "dark", "light", "contrast" }) foreach (int dpi in new[] { 96, 144, 192 }) {
                bool dark = theme == "dark";
                VisualDesign.HighContrastOverride = theme == "contrast";
                DialogDpi.DeviceDpiReader = delegate { return dpi; };
                using (var d = new PeripheralHealthTesterDialog(ThemePalette.Current(dark), dark, new FakeApi())) {
                    d.Opacity = 0;
                    d.Show();
                    Application.DoEvents();
                    float scale = dpi / 96f;
                    Size trackMax = SystemInformation.MaxWindowTrackSize;
                    int maxClientW = trackMax.Width - Math.Max(0, d.Width - d.ClientSize.Width);
                    int maxClientH = trackMax.Height - Math.Max(0, d.Height - d.ClientSize.Height);
                    bool clampedW = 780 * scale > maxClientW - 16;
                    bool clampedH = 558 * scale > maxClientH - 16;
                    bool okW = clampedW ? (d.ClientSize.Width > 780 && d.ClientSize.Width >= maxClientW - 24 && d.ClientSize.Width <= maxClientW + 24) : Near(d.ClientSize.Width, 780 * scale, 2);
                    bool okH = clampedH ? (d.ClientSize.Height > 558 && d.ClientSize.Height >= maxClientH - 24 && d.ClientSize.Height <= maxClientH + 24) : Near(d.ClientSize.Height, 558 * scale, 2);
                    Check(okW && okH, "window scales with " + dpi + " DPI (" + d.ClientSize + ", trackMax=" + trackMax + ")");
                    FillSamples(d);
                    for (int tab = 0; tab < 2; tab++) {
                        d.SelectTab(tab);
                        string at = " (" + theme + ", " + (tab == 0 ? "mouse" : "keyboard") + ", " + dpi + " DPI)";
                        var until = DateTime.UtcNow.AddMilliseconds(450); // let the tab highlight finish gliding
                        while (DateTime.UtcNow < until) { Application.DoEvents(); System.Threading.Thread.Sleep(5); }
                        CheckLayout(d, scale, at);
                        CheckPageText(d, at);
                        using (var bmp = d.RenderPreview()) {
                            Check(bmp.Size == d.ClientSize && Colors(bmp, d.Surface.Bounds) > (theme == "contrast" ? 8 : 30), "page has visible content" + at);
                            if (output != null) bmp.Save(Path.Combine(output, "tester-" + theme + "-" + (tab == 0 ? "mouse" : "keyboard") + "-" + dpi + ".png"), ImageFormat.Png);
                        }
                    }
                    // Tested keys use the wider bold face.
                    foreach (var key in TesterKeyLayout.Keys) d.Keyboard.KeyDown(key.Id, 10000);
                    CheckPageText(d, " (" + theme + ", all keys held, " + dpi + " DPI)");
                    d.Close();
                }
            }

            // Paused hint, empty state and a small screen at 200%.
            VisualDesign.HighContrastOverride = false;
            DialogDpi.DeviceDpiReader = delegate { return 192; };
            ThemedDialog.WorkingAreaProvider = delegate { return new Rectangle(0, 0, 1366, 768); };
            using (var d = new PeripheralHealthTesterDialog(ThemePalette.Current(false), false, new FakeApi())) {
                d.Opacity = 0;
                d.Show();
                Application.DoEvents();
                Check(d.Width <= 1366 && d.Height <= 768, "the window fits a small screen at 200% (" + d.Size + ")");
                CheckLayout(d, 2f, " (small screen)");
                Invoke(d, "OnDeactivate", EventArgs.Empty);
                for (int tab = 0; tab < 2; tab++) { d.SelectTab(tab); CheckPageText(d, " (paused, empty, tab " + tab + ")"); }
                d.SelectTab(0);
                using (var bmp = d.RenderPreview()) {
                    Check(Colors(bmp, d.Surface.Bounds) > 30, "the empty page still renders");
                    if (output != null) bmp.Save(Path.Combine(output, "tester-light-paused-small.png"), ImageFormat.Png);
                }
                d.Close();
            }
            Check(PeripheralHealthTesterDialog.ReferenceRates(0)[2] == 1000 && PeripheralHealthTesterDialog.ReferenceRates(1000)[0] == 125
                && PeripheralHealthTesterDialog.ReferenceRates(4000)[2] == 4000 && PeripheralHealthTesterDialog.ReferenceRates(8000)[2] == 8000, "the chart scale follows the rate up to 8000 Hz");
            // Key caps: the glyphs themselves stay inside the cap.
            float unit = (TesterSurface.DesignWidth - 26f) / TesterKeyLayout.UnitsWide;
            using (var bmp = new Bitmap(8, 8)) using (var g = Graphics.FromImage(bmp)) foreach (var key in TesterKeyLayout.Keys)
                using (var font = new Font("Segoe UI", key.Label.Length > 3 ? 9f : 11f, FontStyle.Bold, GraphicsUnit.Pixel)) {
                    float w = g.MeasureString(key.Label, font, PointF.Empty, StringFormat.GenericTypographic).Width;
                    Check(w <= key.W * unit - 4f, "cap label " + key.Name + " fits its key (" + w + ")");
                }
        } finally {
            DialogDpi.DeviceDpiReader = prevDpi;
            ThemedDialog.WorkingAreaProvider = prevArea;
            VisualDesign.HighContrastOverride = prevHc;
        }
    }

    static void EntryCard() {
        using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot(); }, delegate(int s) { return new DpiConfig(); }, null, null, false, null, null, null, delegate { return false; }))
        using (var form = new ControlCenterForm(owner, ControlCenterPage.Diagnostics, delegate { }, delegate { })) {
            form.Opacity = 0;
            form.Size = new Size(1000, 760);
            form.Show();
            Application.DoEvents();
            var cards = form.Controls.Find("DiagnosticsHardwareTesterCard", true);
            var buttons = form.Controls.Find("OpenHardwareTesterButton", true);
            var support = form.Controls.Find("SupportDonationCard", true);
            Check(cards.Length == 1 && buttons.Length == 1 && support.Length == 1, "the entry card is on the diagnostics page");
            if (cards.Length == 1 && buttons.Length == 1 && support.Length == 1) {
                Check(cards[0].Top < 120 && cards[0].Bottom < support[0].Top, "the entry card is near the top (" + cards[0].Bounds + ")");
                var inCard = cards[0].RectangleToClient(buttons[0].RectangleToScreen(buttons[0].ClientRectangle));
                Check(cards[0].ClientRectangle.Contains(inCard), "the button is fully visible inside the card");
                if (output != null) using (var bmp = new Bitmap(form.Width, form.Height)) {
                    form.DrawToBitmap(bmp, new Rectangle(Point.Empty, form.Size));
                    bmp.Save(Path.Combine(output, "tester-entry-card.png"), ImageFormat.Png);
                }
            }
            form.Close();
        }
    }

    // ---- leak gate ----

    static int Handles(uint kind) {
        Application.DoEvents();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Application.DoEvents();
        using (var process = Process.GetCurrentProcess()) return (int)GetGuiResources(process.Handle, kind);
    }

    static void Cycle(int i, FakeApi api) {
        bool dark = i % 2 == 0;
        using (var d = new PeripheralHealthTesterDialog(ThemePalette.Current(dark), dark, api)) {
            // An invisible form does not create its window by itself.
            if (d.Handle == IntPtr.Zero) throw new Exception("no window");
            Invoke(d, "OnActivated", EventArgs.Empty);
            if (!d.Capturing) throw new Exception("not registered");
            FillSamples(d);
            for (int tab = 1; tab >= 0; tab--) { d.SelectTab(tab); using (d.RenderPreview()) { } }
        }
        Application.DoEvents();
    }

    static void HandleLeaks() {
        var api = new FakeApi();
        for (int i = 0; i < 10; i++) Cycle(i, api);
        int gdi = Handles(0), user = Handles(1);
        Check(gdi > 0 && user > 0, "handle counters are readable");
        for (int i = 0; i < LeakCycles; i++) Cycle(i, api);
        int gdiDelta = Handles(0) - gdi, userDelta = Handles(1) - user;
        Console.WriteLine("handle delta after " + LeakCycles + " cycles: GDI " + gdiDelta + ", USER " + userDelta);
        Check(gdiDelta <= MaxHandleDelta, "GDI delta <= " + MaxHandleDelta + " (" + gdiDelta + ")");
        Check(userDelta <= MaxHandleDelta, "USER delta <= " + MaxHandleDelta + " (" + userDelta + ")");
        Check(api.Table.Count == 0, "no registration survives the dialogs");
    }

    [STAThread]
    static int Main(string[] args) {
        output = args.Length > 0 ? args[0] : null;
        Application.EnableVisualStyles();
        DeviceSettings.UseTransientConfiguration(new AudioBindings { Theme = "dark", ThemeStyle = "ocean", RememberReadings = false, AutoCheckUpdates = false, Language = "zh-CN" });
        Run("mouse rates 125-8000 Hz", MouseRates);
        Run("mouse ring buffer and invalid times", MouseRingAndInvalidTimes);
        Run("mouse warm-up and steadiness", MouseWarmupAndSteady);
        Run("mouse late reports and second mouse", MouseLateReportsAndDevices);
        Run("mouse button chatter and reset", MouseButtons);
        Run("mouse background pause", MousePause);
        Run("keyboard chatter and reset", KeyboardChatter);
        Run("keyboard peak and keys per second", KeyboardPeakAndKps);
        Run("keyboard layout and decoding", KeyLayoutAndDecoding);
        Run("raw input registration", RawInputLease);
        Run("dialog lifecycle", DialogLifecycle);
        Run("dialog rendering", Rendering);
        Run("diagnostics entry card", EntryCard);
        Run("handle leak gate", HandleLeaks);
        Console.WriteLine(checks + " checks, " + failures + " failed");
        return failures == 0 ? 0 : 1;
    }
}
