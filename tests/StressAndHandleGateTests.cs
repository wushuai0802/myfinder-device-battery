using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// Handle-leak and sleep/wake gates. Everything renders off screen: no window is shown or activated,
// and no sound, vibration, network request, real device or real user data is touched.
static class StressAndHandleGateTests {
    const int WarmupCycles = 25;
    const int StressCycles = 500;
    const int SampleEvery = 100;
    const int MaxHandleDelta = 15;
    const int WakeCycles = 50;
    const int WakesPerDischarge = 5;
    const uint GrGdiObjects = 0, GrUserObjects = 1;

    static int checks, failures;
    static readonly List<string> metrics = new List<string>();

    [DllImport("user32.dll")] static extern uint GetGuiResources(IntPtr process, uint flags);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr handle);

    static void Check(bool condition, string message) {
        checks++;
        if (condition) return;
        failures++;
        Console.WriteLine("FAIL " + message);
    }

    static void Run(string name, Action gate) {
        int before = failures;
        try {
            gate();
        } catch (Exception ex) {
            failures++;
            Console.WriteLine("FAIL " + name + ": " + ex);
        }
        if (failures == before) Console.WriteLine("PASS " + name);
    }

    static void Metric(string name, long value) {
        metrics.Add("\"" + name + "\": " + value.ToString(CultureInfo.InvariantCulture));
    }

    static void Metric(string name, IEnumerable<int> values) {
        metrics.Add("\"" + name + "\": [" + String.Join(", ", values) + "]");
    }

    static void Collect() {
        Application.DoEvents();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Application.DoEvents();
    }

    static int Handles(uint kind) {
        using (var process = Process.GetCurrentProcess()) return (int)GetGuiResources(process.Handle, kind);
    }

    static SupporterBadgeInfo Badge(string tier) {
        return tier == "free" ? null : new SupporterBadgeInfo("Tester-" + tier, tier == "founder" ? "crown" : "star", tier, tier, "2026-12-25");
    }

    // ---- 500-cycle handle gate ----

    static readonly string[] Tiers = { "free", "supporter", "coffee", "founder" };
    static readonly string[] Styles = { "native", "matrix", "ring" };

    static void RenderTrayPanel(TrayContext owner, bool dark) {
        var layout = WirelessLayout.Build(owner, 0, 1000);
        using (var bmp = LayeredSurface.RenderToBitmap(layout.Size, 1f, delegate(Graphics g, SizeF s) {
            CompactRenderer.PaintWireless(g, owner, layout, dark, new PanelFeedback());
        })) { }
    }

    static void RenderHonorDialog(SupporterHonorDialog dialog) {
        using (dialog) {
            // Creates the real child HWNDs without showing the dialog or taking focus.
            typeof(Control).GetMethod("CreateControl", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null)
                .Invoke(dialog, new object[] { true });
            if (!AllHandlesCreated(dialog)) throw new Exception("honor dialog child windows were not created");
            using (var bmp = new Bitmap(dialog.Width, dialog.Height)) dialog.DrawToBitmap(bmp, new Rectangle(Point.Empty, dialog.Size));
            dialog.SimulatePointerHover(0.6f, -0.4f);
            dialog.SimulateFocusLost();
        }
    }

    static bool AllHandlesCreated(Control root) {
        if (!root.IsHandleCreated) return false;
        foreach (Control child in root.Controls) if (!AllHandlesCreated(child)) return false;
        return true;
    }

    static void RenderPosters(IList<DeskSetupPosterItem> items) {
        foreach (string tier in Tiers) {
            var options = new DeskSetupPosterOptions { SupporterBadge = Badge(tier), ThemeId = tier == "free" ? "obsidian" : "gold", GeneratedAtLocal = new DateTime(2026, 12, 25) };
            string expected = tier == "founder" ? DeskSetupPosterRenderer.StampFounder : (tier == "coffee" ? DeskSetupPosterRenderer.StampCoffee : DeskSetupPosterRenderer.StampNone);
            if (DeskSetupPosterRenderer.ResolveEffectiveStampMode(options) != expected) throw new Exception("unexpected poster stamp for " + tier);
            using (DeskSetupPosterRenderer.Render(items, options, 480, 270)) { }
        }
    }

    static void RenderTaskbar(List<TaskbarOverlayRenderer.Item> items, bool dark) {
        var backdrop = BackdropColorSampler.FromSolidColor(dark ? Color.FromArgb(24, 26, 30) : Color.FromArgb(246, 247, 249));
        var palette = ThemePalette.For("graphite", dark);
        foreach (string style in Styles) {
            Size tall = TaskbarOverlayRenderer.ComputeLogicalSize(items, true, true, 62f, "standard", style);
            using (LayeredSurface.RenderToBitmap(tall, 1.5f, delegate(Graphics g, SizeF s) {
                TaskbarOverlayRenderer.Paint(g, s, items, true, palette, dark, true, backdrop, "card", 100, "tricolor", null, null, "sleep_label", style);
            })) { }
            var micro = new MicroAnimationController();
            micro.ResetImmediate(items, style, true, "standard");
            Size wide = TaskbarOverlayRenderer.ComputeLogicalSize(items, true, false, 48f, "standard", style);
            using (LayeredSurface.RenderToBitmap(wide, 1.5f, delegate(Graphics g, SizeF s) {
                micro.PaintHorizontalTaskbarPill(g, new RectangleF(0f, 0f, s.Width, s.Height), style, "tricolor", true, backdrop, "card", 100, 0.0, 0f, 0f, null, null, "standard");
            })) { }
        }
        Size row = TaskbarOverlayRenderer.ComputeLogicalSize(items, true);
        using (LayeredSurface.RenderToBitmap(row, 1.5f, delegate(Graphics g, SizeF s) { TaskbarOverlayRenderer.Paint(g, s, items, true, palette, dark); })) { }
    }

    static void StressCycle(int index, TrayContext owner, List<TaskbarOverlayRenderer.Item> taskbarItems, List<DeskSetupPosterItem> posterItems) {
        bool dark = index % 2 == 0;
        var palette = ThemePalette.Current(dark);
        RenderTrayPanel(owner, dark);
        RenderHonorDialog(new SupporterHonorDialog(palette, dark, 1f, Badge(Tiers[index / 2 % Tiers.Length]), true, null, null, null));
        RenderHonorDialog(SupporterHonorDialog.CreateOpenSourceContributorPreview(palette, dark, 1f, "contributor"));
        RenderPosters(posterItems);
        RenderTaskbar(taskbarItems, dark);
        Application.DoEvents();
    }

    static void HandleLeakGate() {
        var pref = new AudioBindings { Theme = "dark", ThemeStyle = "graphite", RememberReadings = false, PanelLayout = "ring" };
        DeviceSettings.UseTransientConfiguration(pref);
        var taskbarItems = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "stress-mouse", Name = "Mouse", Kind = "mouse", Percent = 14, Fresh = true, Charging = true, WarningThreshold = 20, CriticalThreshold = 15 },
            new TaskbarOverlayRenderer.Item { Id = "stress-headset", Name = "Headset", Kind = "headset", Percent = 78, Fresh = true, WarningThreshold = 20, CriticalThreshold = 15 }
        };
        var posterItems = new List<DeskSetupPosterItem> {
            new DeskSetupPosterItem { Key = "m", Name = "Mouse", Kind = "mouse", Percent = 82, Online = true, SpecsText = "8K / 49g" },
            new DeskSetupPosterItem { Key = "k", Name = "Keyboard", Kind = "keyboard", Percent = 54, Online = true, Charging = true },
            new DeskSetupPosterItem { Key = "h", Name = "Headset", Kind = "headset", Percent = 31, Online = true }
        };

        int soundBytes = TactileMicroSoundEngine.TotalCachedBytes;
        var firstClick = TactileMicroSoundEngine.GetWavBytes(TactileSoundId.Click);
        Check(soundBytes > 0 && soundBytes < 30720, "tactile sound cache stays below 30720 bytes (actual=" + soundBytes + ")");

        using (var owner = new TrayContext(false,
            delegate(bool force) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 82, TimestampUtc = DateTime.UtcNow } }; },
            delegate(int stage) { return null; },
            null, null, false, null, null, null, delegate { return false; }, null, null, null, null,
            delegate(AudioBindings s) { DeviceSettings.UseTransientConfiguration(s); })) {
            owner.NativeMousePresent = true;
            owner.GenericReady = true;
            owner.Current = new BatteryReading { Percent = 82, TimestampUtc = DateTime.UtcNow };
            owner.WirelessDevices = new[] {
                new WirelessDevice { Id = "stress-kb", Name = "Keyboard", Kind = "keyboard", Provider = "fixture", Percent = 54, Fresh = true, Online = true,
                    ConnectionState = "connected", MeasurementState = "current", ConfirmedAtUtc = DateTime.UtcNow.ToString("o") }
            };

            for (int i = 0; i < WarmupCycles; i++) StressCycle(i, owner, taskbarItems, posterItems);
            Collect();
            int gdiStart = Handles(GrGdiObjects), userStart = Handles(GrUserObjects);
            Check(gdiStart > 0 && userStart > 0, "handle counters are readable");

            var gdiSamples = new List<int>();
            var userSamples = new List<int>();
            var clock = Stopwatch.StartNew();
            for (int i = 1; i <= StressCycles; i++) {
                StressCycle(i, owner, taskbarItems, posterItems);
                if (i % SampleEvery != 0) continue;
                Collect();
                gdiSamples.Add(Handles(GrGdiObjects) - gdiStart);
                userSamples.Add(Handles(GrUserObjects) - userStart);
            }
            int gdiDelta = gdiSamples[gdiSamples.Count - 1], userDelta = userSamples[userSamples.Count - 1];
            Metric("handleCycles", StressCycles);
            Metric("handleSeconds", clock.ElapsedMilliseconds / 1000);
            Metric("gdiBaseline", gdiStart);
            Metric("gdiDelta", gdiDelta);
            Metric("gdiDeltaPer100Cycles", gdiSamples);
            Metric("userBaseline", userStart);
            Metric("userDelta", userDelta);
            Metric("userDeltaPer100Cycles", userSamples);
            Metric("maxHandleDelta", MaxHandleDelta);
            Metric("tactileCacheBytes", soundBytes);
            Check(gdiDelta <= MaxHandleDelta, "net GDI handle delta after " + StressCycles + " cycles <= " + MaxHandleDelta + " (actual=" + gdiDelta + ")");
            Check(userDelta <= MaxHandleDelta, "net USER handle delta after " + StressCycles + " cycles <= " + MaxHandleDelta + " (actual=" + userDelta + ")");
            Check(TactileMicroSoundEngine.TotalCachedBytes == soundBytes && ReferenceEquals(firstClick, TactileMicroSoundEngine.GetWavBytes(TactileSoundId.Click)),
                "tactile sounds are cached once, not synthesized again");
            Check(SharedMotionDriver.ActiveCount == 0 && !SharedMotionDriver.IsRunning, "no motion subscription survives the disposed dialogs");
            owner.ExitThread();
        }
    }

    // Proves the counter would catch a leak of the size the gate forbids.
    static void LeakDetectorSelfCheck() {
        const int leaked = MaxHandleDelta + 10;
        Collect();
        int before = Handles(GrGdiObjects);
        var handles = new List<IntPtr>();
        try {
            using (var bmp = new Bitmap(4, 4)) for (int i = 0; i < leaked; i++) handles.Add(bmp.GetHbitmap());
            Collect();
            int delta = Handles(GrGdiObjects) - before;
            Check(delta > MaxHandleDelta, "deliberately leaked " + leaked + " bitmaps exceed the gate (actual=" + delta + ")");
        } finally {
            foreach (var handle in handles) DeleteObject(handle);
        }
    }

    // ---- 50-cycle sleep/wake gate ----

    // Counts deliveries per channel. Sound and vibration run the real engines behind their test seams.
    // Toast and webhook have no seam, so their triggers are read from the same batch the tray hands them.
    sealed class Channels : IDisposable {
        internal int Sound, Vibration, Toast, Webhook;
        readonly LowBatterySoundEngine soundEngine;
        readonly GamepadVibrationEngine vibrationEngine;
        readonly LowBatterySoundAlertSettings soundSettings = new LowBatterySoundAlertSettings { Enabled = true };
        readonly GamepadVibrationAlertSettings vibrationSettings = new GamepadVibrationAlertSettings { Enabled = true };
        readonly WebhookAlertSettings webhookSettings = new WebhookAlertSettings { Enabled = true };

        internal Channels() {
            soundEngine = new LowBatterySoundEngine(delegate(string path, BatteryAlertSeverity severity) { Sound++; });
            vibrationEngine = new GamepadVibrationEngine(delegate(uint slot, ushort left, ushort right) { }, delegate(int slot) { return false; });
        }

        internal void Deliver(BatteryAlertBatch batch) {
            soundEngine.TriggerForBatch(batch, soundSettings);
            if (vibrationEngine.TriggerForBatch(batch, vibrationSettings)) Vibration++;
            if (batch.CriticalMessages.Count > 0 || batch.WarningMessages.Count > 0) Toast++;
            foreach (var item in batch.Items) {
                if ((item.Severity == BatteryAlertSeverity.Critical && webhookSettings.NotifyCritical)
                    || (item.Severity == BatteryAlertSeverity.Warning && webhookSettings.NotifyLow)) Webhook++;
            }
        }

        internal bool AllEqual(int expected) {
            return Sound == expected && Vibration == expected && Toast == expected && Webhook == expected;
        }

        internal string Describe() {
            return "sound=" + Sound + " vibration=" + Vibration + " toast=" + Toast + " webhook=" + Webhook;
        }

        public void Dispose() {
            soundEngine.Dispose();
            vibrationEngine.Dispose();
        }
    }

    static void Observe(BatteryNotifier notifier, AudioBindings pref, Channels channels, int percent, bool charging, DateTime confirmed, DateTime now) {
        var batch = new BatteryAlertBatch();
        var view = new BatteryView { Name = "Pad", Percent = percent, Fresh = true, Charging = charging, ConfirmedAt = confirmed, QueriedAt = confirmed };
        notifier.ObserveDevice("pad", "pad", "Pad", view, true, pref, null, now, batch, "gamepad", "xinput");
        channels.Deliver(batch);
    }

    // A wake animation must subscribe, settle, and leave the shared frame timer stopped.
    static bool MotionSettles() {
        var spring = new SpringChannel(0f, SpringParams.Snappy);
        spring.SetTarget(0.05f, true);
        SharedMotionDriver.Subscribe(spring.Step);
        if (SharedMotionDriver.ActiveCount != 1 || !SharedMotionDriver.IsRunning) return false;
        var clock = Stopwatch.StartNew();
        while (SharedMotionDriver.ActiveCount > 0 && clock.ElapsedMilliseconds < 5000) {
            Application.DoEvents();
            Thread.Sleep(1);
        }
        return spring.Settled && SharedMotionDriver.ActiveCount == 0 && !SharedMotionDriver.IsRunning;
    }

    static void SleepWakeGate() {
        var pref = new AudioBindings {
            LowBatteryNotifications = true, CriticalBatteryNotifications = true, WarningThreshold = 20, CriticalThreshold = 10,
            FullChargeNotifications = false, ChargingNotifications = false
        };
        DeviceSettings.UseTransientConfiguration(pref);
        var notifier = new BatteryNotifier(new LowBatteryPolicy());
        DateTime now = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        int expected = 0, heldEvaluations = 0, settled = 0;
        bool holdQuiet = true, staleQuiet = true, oncePerDischarge = true;

        Check(BatteryNotifier.ResumeHold == TimeSpan.FromSeconds(4), "post-wake hold is 4 seconds");
        using (var channels = new Channels()) {
            for (int wake = 0; wake < WakeCycles; wake++) {
                bool firstWakeOfDischarge = wake % WakesPerDischarge == 0;
                if (firstWakeOfDischarge) Observe(notifier, pref, channels, 80, true, now, now); // charging starts a new discharge cycle
                DateTime asleep = now.AddMinutes(5);
                DateTime resumed = asleep.AddHours(1);
                notifier.NotifyResume(resumed);
                if (wake % 3 == 0) notifier.NotifyResume(resumed); // Windows may send two resume messages for one wake

                foreach (double seconds in new[] { 0.0, 1.0, 2.5, 3.9 }) {
                    DateTime at = resumed.AddSeconds(seconds);
                    Observe(notifier, pref, channels, 8, false, asleep, at);
                    Observe(notifier, pref, channels, 8, false, at, at);
                    heldEvaluations += 2;
                }
                holdQuiet &= channels.AllEqual(expected);

                Observe(notifier, pref, channels, 8, false, asleep, resumed.AddSeconds(4.2));
                staleQuiet &= channels.AllEqual(expected);

                // First fresh reading may alert; repeats and a sensor bounce across the re-arm level may not.
                if (firstWakeOfDischarge) expected++;
                int second = 5;
                foreach (int percent in new[] { 8, 8, 16, 8, 18, 9 }) {
                    DateTime at = resumed.AddSeconds(second++);
                    Observe(notifier, pref, channels, percent, false, at, at);
                }
                oncePerDischarge &= channels.AllEqual(expected);
                if (MotionSettles()) settled++;
                now = resumed.AddMinutes(10);
            }

            Check(holdQuiet, "no channel alerts during the 4s post-wake hold");
            Check(staleQuiet, "a pre-sleep reading never alerts after the hold");
            Check(oncePerDischarge && channels.AllEqual(WakeCycles / WakesPerDischarge),
                "each channel alerts exactly once per discharge cycle (expected=" + expected + " " + channels.Describe() + ")");
            Check(settled == WakeCycles, "motion driver returns to idle after every wake (" + settled + "/" + WakeCycles + ")");
            Check(SharedMotionDriver.ActiveCount == 0 && !SharedMotionDriver.IsRunning, "no idle motion timer remains");
            Metric("wakeCycles", WakeCycles);
            Metric("heldEvaluations", heldEvaluations);
            Metric("dischargeCycles", expected);
            Metric("soundAlerts", channels.Sound);
            Metric("vibrationAlerts", channels.Vibration);
            Metric("toastAlerts", channels.Toast);
            Metric("webhookAlerts", channels.Webhook);
            Metric("motionSettledWakes", settled);
            Metric("motionActiveCount", SharedMotionDriver.ActiveCount);
        }
    }

    [STAThread]
    static int Main(string[] args) {
        string output = args.Length > 0 && !String.IsNullOrWhiteSpace(args[0]) ? Path.GetFullPath(args[0]) : Path.GetTempPath();
        string tempDir = Path.Combine(output, "wp12-stress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        NativeDisplay.EnableDpiAwareness();

        string previousDataDir = DeviceSettings.DataDirectoryOverride;
        string previousTrialPath = SupporterTrialManager.TrialFilePathOverride;
        var previousSettings = DeviceSettings.Current;
        try {
            DeviceSettings.DataDirectoryOverride = tempDir;
            SupporterTrialManager.TrialFilePathOverride = Path.Combine(tempDir, "supporter-trial.dat");
            SupporterTrialManager.ResetMemoryAnchorsForTests();
            SupporterTrialManager.ResetCacheForTests();

            Run(StressCycles + "-cycle GDI/USER handle leak gate", HandleLeakGate);
            Run("handle leak detector self-check", LeakDetectorSelfCheck);
            Run(WakeCycles + "-cycle sleep/wake debounce and dedup gate", SleepWakeGate);
        } finally {
            DeviceSettings.UseTransientConfiguration(previousSettings);
            SupporterTrialManager.TrialFilePathOverride = previousTrialPath;
            SupporterTrialManager.ResetMemoryAnchorsForTests();
            SupporterTrialManager.ResetCacheForTests();
            DeviceSettings.DataDirectoryOverride = previousDataDir;
            try { Directory.Delete(tempDir, true); }
            catch (IOException ex) { Console.WriteLine("temp cleanup skipped: " + ex.GetType().Name); }
        }

        string json = "{\n  \"passed\": " + (failures == 0 ? "true" : "false") + ",\n  \"checks\": " + checks + ",\n  \"failures\": " + failures
            + (metrics.Count > 0 ? ",\n  " + String.Join(",\n  ", metrics) : "") + "\n}\n";
        File.WriteAllText(Path.Combine(output, "stress-gate-metrics.json"), json, new UTF8Encoding(false));
        Console.WriteLine("StressAndHandleGateTests: " + (checks - failures) + "/" + checks + " passed, " + failures + " failed.");
        return failures == 0 ? 0 : 1;
    }
}
