using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class BackdropAndMicroAnimTests {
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

    static Color[] MakeSolidColors(int count, byte r, byte g, byte b) {
        var arr = new Color[count];
        var c = Color.FromArgb(255, r, g, b);
        for (int i = 0; i < count; i++) arr[i] = c;
        return arr;
    }

    static Color[] MakeCheckerColors(int width, int height) {
        var arr = new Color[width * height];
        for (int y = 0; y < height; y++) {
            for (int x = 0; x < width; x++) {
                bool light = ((x + y) % 2) == 0;
                byte v = light ? (byte)250 : (byte)12;
                arr[y * width + x] = Color.FromArgb(255, v, v, v);
            }
        }
        return arr;
    }

    static void TestBackdropSamplerMathAndModes() {
        double lumBlack = BackdropColorSampler.ComputeRelativeLuminance(Color.Black);
        double lumWhite = BackdropColorSampler.ComputeRelativeLuminance(Color.White);
        Check(lumBlack < 0.001, "black luminance near 0");
        Check(lumWhite > 0.999, "white luminance near 1");
        double cr = BackdropColorSampler.ComputeContrastRatio(Color.White, Color.Black);
        Check(cr > 20.5 && cr <= 21.1, "white/black WCAG contrast ~21:1");

        var darkSample = BackdropColorSampler.AnalyzePixels(MakeSolidColors(16 * 8, 22, 24, 30), true, false);
        Check(darkSample.IsDarkBackdrop, "dark solid detected as dark backdrop");
        Check(!darkSample.IsHighVariance, "dark solid has low variance");

        var lightSample = BackdropColorSampler.AnalyzePixels(MakeSolidColors(16 * 8, 240, 242, 246), true, false);
        Check(!lightSample.IsDarkBackdrop, "light solid detected as light backdrop");
        Check(!lightSample.IsHighVariance, "light solid has low variance");

        var noisySample = BackdropColorSampler.AnalyzePixels(MakeCheckerColors(16, 8), true, false);
        Check(noisySample.IsHighVariance, "checker pattern detected as high variance");

        var blendAutoDark = BackdropColorSampler.ComputeBlendedPlate(darkSample, "auto_blend", 100, false);
        Check(!blendAutoDark.DarkInk, "dark backdrop yields light ink");
        Check(blendAutoDark.PlateFill.A > 0, "auto_blend dark produces subtle plate");

        var blendAuto50 = BackdropColorSampler.ComputeBlendedPlate(darkSample, "auto_blend", 50, false);
        var blendAuto25 = BackdropColorSampler.ComputeBlendedPlate(darkSample, "auto_blend", 25, false);
        var blendAuto0 = BackdropColorSampler.ComputeBlendedPlate(darkSample, "auto_blend", 0, false);
        Check(blendAuto25.PlateFill.A > 0 && blendAuto25.PlateFill.A < blendAuto50.PlateFill.A && blendAuto50.PlateFill.A < blendAutoDark.PlateFill.A,
            "auto_blend mode scales plate alpha proportionally with opacity percent");
        Check(blendAuto0.PlateFill.A == 0, "auto_blend at 0% opacity falls back to true transparent plate");
        Check(blendAuto25.NeedsTextScrim, "auto_blend at low opacity enables protective scrim");

        var blendAutoLight = BackdropColorSampler.ComputeBlendedPlate(lightSample, "auto_blend", 100, false);
        Check(blendAutoLight.DarkInk, "light backdrop yields dark ink");

        var blendNoisy = BackdropColorSampler.ComputeBlendedPlate(noisySample, "auto_blend", 100, false);
        Check(blendNoisy.NeedsTextScrim, "high variance enables WCAG protective scrim");
        Check(blendNoisy.PlateFill.A >= 145, "high variance raises auto_blend plate protection alpha");
        var blendNoisyTrans = BackdropColorSampler.ComputeBlendedPlate(noisySample, "transparent", 100, false);
        Check(blendNoisyTrans.NeedsTextScrim && blendNoisyTrans.ScrimColor.A >= 140, "high variance transparent mode enables strong scrim alpha");

        var blendTransparent = BackdropColorSampler.ComputeBlendedPlate(darkSample, "transparent", 100, false);
        Check(blendTransparent.PlateFill.A == 0, "transparent mode hides plate background");

        var stripBounds = new Rectangle(0, 0, 1920, 1080);
        Check(BackdropColorSampler.ComputeAdjacentStripRect(Rectangle.Empty, stripBounds, false).IsEmpty,
            "ComputeAdjacentStripRect returns Empty for empty target rect");
        Check(BackdropColorSampler.ComputeAdjacentStripRect(new Rectangle(100, 100, -50, 40), stripBounds, false).IsEmpty,
            "ComputeAdjacentStripRect returns Empty for negative target width");
        Check(BackdropColorSampler.ComputeAdjacentStripRect(new Rectangle(100, 100, 50, 0), stripBounds, true).IsEmpty,
            "ComputeAdjacentStripRect returns Empty for zero target height");
        var hugeBounds = new Rectangle(Int32.MaxValue - 10, 0, 200, 200);
        var hugeTarget = new Rectangle(Int32.MaxValue - 10, 50, 4, 40);
        Check(BackdropColorSampler.ComputeAdjacentStripRect(hugeTarget, hugeBounds, false).IsEmpty,
            "ComputeAdjacentStripRect avoids int overflow when candidate strip exceeds Int32.MaxValue");
        var samplerPInvokes = typeof(BackdropColorSampler).GetMethods(
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        int checkedPInvokes = 0;
        for (int i = 0; i < samplerPInvokes.Length; i++) {
            var dllImp = Attribute.GetCustomAttribute(samplerPInvokes[i], typeof(System.Runtime.InteropServices.DllImportAttribute));
            if (dllImp == null) continue;
            checkedPInvokes++;
            var sp = (System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute)Attribute.GetCustomAttribute(
                samplerPInvokes[i], typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute));
            Check(sp != null && sp.Paths == System.Runtime.InteropServices.DllImportSearchPath.System32,
                "BackdropColorSampler P/Invoke " + samplerPInvokes[i].Name + " restricts DLL search order to System32");
        }
        Check(checkedPInvokes == 12, "BackdropColorSampler has all 12 expected Win32 P/Invokes hardened");

        var blendCard50 = BackdropColorSampler.ComputeBlendedPlate(darkSample, "card", 50, false);
        var blendCard100 = BackdropColorSampler.ComputeBlendedPlate(darkSample, "card", 100, false);
        Check(blendCard50.PlateFill.A > 0 && blendCard50.PlateFill.A < blendCard100.PlateFill.A, "card mode respects opacity percent");

        var blendHc = BackdropColorSampler.ComputeBlendedPlate(darkSample, "transparent", 0, true);
        Check(blendHc.PlateFill == SystemColors.Window, "high contrast forces system window surface");

        var bounds = new Rectangle(0, 0, 1920, 1080);
        var winBottom = new Rectangle(1500, 1044, 160, 28);
        var stripBottom = BackdropColorSampler.ComputeAdjacentStripRect(winBottom, bounds, true);
        Check(!stripBottom.IntersectsWith(winBottom) && bounds.Contains(stripBottom), "adjacent strip near bottom does not overlap window");

        var winTopLeft = new Rectangle(0, 0, 160, 28);
        var stripTopLeft = BackdropColorSampler.ComputeAdjacentStripRect(winTopLeft, bounds, true);
        Check(!stripTopLeft.IntersectsWith(winTopLeft) && bounds.Contains(stripTopLeft), "adjacent strip at top-left corner stays inside bounds and non-overlapping");

        // Targets outside bounds on any side must never return out-of-bounds strip rects
        foreach (var offscreen in new[] {
            new Rectangle(2200, 500, 160, 28),
            new Rectangle(500, 1400, 160, 28),
            new Rectangle(500, -300, 160, 28),
            new Rectangle(-400, 500, 160, 28),
            new Rectangle(Int32.MinValue + 2, 100, 100, 20),
            new Rectangle(Int32.MaxValue - 10, 100, 100, 20)
        }) {
            var s = BackdropColorSampler.ComputeAdjacentStripRect(offscreen, bounds, false);
            Check(s.IsEmpty || (bounds.Contains(s) && !s.IntersectsWith(offscreen)), "offscreen target produces empty or strictly in-bounds strip");
        }

        // Small NTP clock rollback (<= 5s) preserves live taskbar cache; larger rollback expires cleanly
        var sampleTime = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        BackdropColorSampler.InvalidateTaskbarCache();
        BackdropColorSampler.PublishTaskbarSample(lightSample, sampleTime);
        Check(!BackdropColorSampler.ResolveTaskbarDarkForTray(true, sampleTime.AddSeconds(-3)), "cached taskbar sample survives -3s NTP jitter");
        Check(BackdropColorSampler.ResolveTaskbarDarkForTray(true, sampleTime.AddSeconds(-10)), "cached taskbar sample expires on -10s clock jump");
        BackdropColorSampler.InvalidateTaskbarCache();

        var debouncer = new BackdropSampleDebouncer(300);
        var t0 = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        debouncer.Request(t0);
        Check(debouncer.Pending, "debouncer marks pending after request");
        Check(!debouncer.TryConsume(t0.AddMilliseconds(150)), "debouncer coalesces within 300ms");
        debouncer.Request(t0.AddMilliseconds(200));
        Check(!debouncer.TryConsume(t0.AddMilliseconds(400)), "second request extends debounce deadline");
        Check(debouncer.TryConsume(t0.AddMilliseconds(510)), "debouncer fires after quiet window");
        Check(!debouncer.TryConsume(t0.AddMilliseconds(600)), "debouncer clears after consumption");

        BackdropColorSampler.InvalidateTaskbarCache();
        Check(BackdropColorSampler.ResolveTaskbarDarkForTray(true), "tray dark fallback true when cache cleared");
        Check(!BackdropColorSampler.ResolveTaskbarDarkForTray(false), "tray dark fallback false when cache cleared");
        BackdropColorSampler.PublishTaskbarSample(lightSample);
        Check(!BackdropColorSampler.ResolveTaskbarDarkForTray(true), "tray adapts to live sampled light taskbar");
        BackdropColorSampler.InvalidateTaskbarCache();

        // Luminance hysteresis prevents mid-gray wallpaper jitter (>=0.52 / <0.44)
        Check(BackdropColorSampler.ResolveIsDarkWithHysteresis(0.48, true), "hysteresis keeps dark at mid-gray 0.48");
        Check(!BackdropColorSampler.ResolveIsDarkWithHysteresis(0.53, true), "hysteresis flips dark->light at >=0.52");
        Check(!BackdropColorSampler.ResolveIsDarkWithHysteresis(0.48, false), "hysteresis keeps light at mid-gray 0.48");
        Check(BackdropColorSampler.ResolveIsDarkWithHysteresis(0.43, false), "hysteresis flips light->dark at <0.44");

        // DWM AccentColor (0xAABBGGRR) vs ColorizationColor (0xAARRGGBB) byte order
        Color abgrDecoded = BackdropColorSampler.DecodeDwmAccentAbgr(0xFF332211u);
        Check(abgrDecoded.R == 0x11 && abgrDecoded.G == 0x22 && abgrDecoded.B == 0x33, "AccentColor ABGR decoded accurately");
        Color argbDecoded = BackdropColorSampler.DecodeDwmColorizationArgb(0xFF112233u);
        Check(argbDecoded.R == 0x11 && argbDecoded.G == 0x22 && argbDecoded.B == 0x33, "ColorizationColor ARGB decoded accurately");

        Console.WriteLine("PASS BackdropColorSampler luminance, variance, WCAG scrim, strip geometry, debounce and tray cache");
    }

    static void TestMicroAnimationPhysicsAndMatrixRender() {
        Check(MicroAnimationEngine.NormalizeStyle("native") == "native", "normalize native");
        Check(MicroAnimationEngine.NormalizeStyle("matrix") == "matrix", "normalize matrix");
        Check(MicroAnimationEngine.NormalizeStyle("ring") == "ring", "normalize ring");
        Check(MicroAnimationEngine.NormalizeStyle("unknown") == "native", "normalize invalid style -> native");
        Check(MicroAnimationEngine.NormalizeSemanticMode("neutral") == "neutral", "normalize neutral");
        Check(MicroAnimationEngine.NormalizeSemanticMode("tricolor") == "tricolor", "normalize tricolor");
        Check(MicroAnimationEngine.NormalizeSemanticMode("mono") == "mono", "normalize mono");
        Check(MicroAnimationEngine.NormalizeSemanticMode("weird") == "neutral", "normalize invalid semantic -> neutral");

        // Critically-damped SmoothDamp must converge monotonically with zero overshoot
        float cur = 100f;
        float vel = 0f;
        float prev = cur;
        bool overshot = false;
        bool regressed = false;
        for (int i = 0; i < 240; i++) {
            cur = MicroAnimationEngine.SmoothDamp(cur, 200f, ref vel, 0.14f, 0.016f);
            if (cur > 200.01f) overshot = true;
            if (cur < prev - 0.001f) regressed = true;
            prev = cur;
        }
        Check(!overshot, "SmoothDamp has zero overshoot");
        Check(!regressed, "SmoothDamp is monotonically non-decreasing");
        Check(Math.Abs(cur - 200f) < 0.05f, "SmoothDamp converges to target");

        // NaN / Infinity safety guards in SmoothDamp
        float nanVel = Single.NaN;
        float safe1 = MicroAnimationEngine.SmoothDamp(Single.NaN, 150f, ref nanVel, 0.14f, 0.016f);
        Check(!Single.IsNaN(safe1) && !Single.IsInfinity(safe1) && Math.Abs(safe1 - 150f) < 0.01f && nanVel == 0f, "SmoothDamp recovers from NaN current/velocity");
        float infVel = Single.PositiveInfinity;
        float safe2 = MicroAnimationEngine.SmoothDamp(100f, Single.PositiveInfinity, ref infVel, Single.NaN, Single.NegativeInfinity);
        Check(!Single.IsNaN(safe2) && !Single.IsInfinity(safe2) && infVel == 0f, "SmoothDamp recovers from Infinity target/dt");

        // Empty initial startup scan must not lock in an empty baseline or spuriously fire FirstAdapt
        var startupCtrl = new MicroAnimationController();
        startupCtrl.SyncItems(new List<TaskbarOverlayRenderer.Item>(), "native", true, true, 0.0, "boot-dev");
        Check(startupCtrl.ActiveEvent == MicroAnimEventType.None && !startupCtrl.IsAnimating, "empty initial SyncItems stays uninitialized and idle");
        var firstScanItems = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "boot-dev", Name = "ATK A9", Kind = "mouse", Percent = 80, Fresh = true }
        };
        startupCtrl.SyncItems(firstScanItems, "native", true, true, 100.0);
        Check(!startupCtrl.IsAnimating && startupCtrl.Slots.Count == 1 && startupCtrl.Slots[0].Weight == 1f, "first populated scan after empty startup resets cleanly without false connect animation");

        // Continuous gap weighting: no discrete snap as slot weight sweeps 0 -> 1
        var slot1 = new MicroAnimSlot { Id = "a", Weight = 1f, Present = true };
        var slot2 = new MicroAnimSlot { Id = "b", Weight = 0f, Present = true };
        var list = new List<MicroAnimSlot> { slot1, slot2 };
        float lastW = MicroAnimationEngine.ComputeContinuousPillWidth(list, "native", true);
        float maxStep = 0f;
        for (int step = 1; step <= 20; step++) {
            slot2.Weight = step / 20f;
            float w = MicroAnimationEngine.ComputeContinuousPillWidth(list, "native", true);
            float delta = w - lastW;
            Check(delta >= -0.01f, "continuous pill width monotonic step " + step);
            if (delta > maxStep) maxStep = delta;
            lastW = w;
        }
        Check(maxStep < 8f, "continuous pill width has no discrete jump (maxStep=" + maxStep.ToString("F2") + ")");

        // Full 3x3 style x semanticColorMode x surfaceMode render matrix
        var items = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Name = "ATK A9 Air+", Kind = "mouse", Percent = 85, Fresh = true, Charging = true },
            new TaskbarOverlayRenderer.Item { Id = "h1", Name = "Cloud III", Kind = "headset", Percent = 18, Fresh = true, Low = true }
        };
        var ctrl = new MicroAnimationController();
        string[] styles = { "native", "matrix", "ring" };
        string[] semModes = { "neutral", "tricolor", "mono" };
        string[] surfaces = { "auto_blend", "transparent", "card" };
        var darkSample = ControlCenterPlacementPreview.SimulatedTaskbarSample(0);
        var lightSample = ControlCenterPlacementPreview.SimulatedTaskbarSample(1);
        var noisySample = ControlCenterPlacementPreview.SimulatedTaskbarSample(3);
        BackdropSample[] samples = { darkSample, lightSample, noisySample };

        using (var bmp = new Bitmap(280, 40))
        using (var g = Graphics.FromImage(bmp)) {
            foreach (string st in styles) {
                foreach (string sm in semModes) {
                    foreach (string sf in surfaces) {
                        foreach (var bs in samples) {
                            ctrl.ResetImmediate(items, st, true);
                            g.Clear(Color.Transparent);
                            ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(4, 6, Math.Min(260f, ctrl.CurrentPillWidth), 28f), st, sm, true, bs, sf, 75, 1000.0, 0f, 0f);
                        }
                    }
                }
            }
        }

        // Lifecycle convergence: ChargingStarted -> IsAnimating true -> settles to false (0% idle CPU)
        ctrl.ResetImmediate(items, "native", true);
        Check(!ctrl.IsAnimating, "idle after ResetImmediate");
        ctrl.TriggerEvent(MicroAnimEventType.FirstAdapt, "m1", 0.0);
        Check(ctrl.IsAnimating, "animating right after FirstAdapt trigger");
        float spotP = 0f, evT = 0f;
        double t = 0.0;
        for (int i = 0; i < 400; i++) {
            t += 16.0;
            ctrl.Step(0.016f, t, "native", true, out spotP, out evT);
        }
        Check(!ctrl.IsAnimating, "controller settles to IsAnimating=false (idle timer stops)");

        // Disconnect smooth shrink removes slot cleanly
        var oneItem = new List<TaskbarOverlayRenderer.Item> { items[0] };
        ctrl.SyncItems(oneItem, "matrix", true, true, t);
        Check(ctrl.IsAnimating, "disconnect starts smooth shrink animation");
        for (int i = 0; i < 200; i++) {
            t += 16.0;
            ctrl.Step(0.016f, t, "matrix", true, out spotP, out evT);
        }
        Check(!ctrl.IsAnimating && ctrl.Slots.Count == 1, "disconnected slot pruned and animation settled");

        // Sleep -> Wake transition triggers smooth visible wake pulse (~1.39s) instead of disappearing instantly
        var asleepItems = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Name = "ATK A9 Air+", Kind = "mouse", Percent = 85, Fresh = false, Charging = false }
        };
        ctrl.ResetImmediate(asleepItems, "native", true);
        Check(!ctrl.IsAnimating && ctrl.Slots[0].Pulse == 0f, "asleep baseline starts settled");
        var wokeItems = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Name = "ATK A9 Air+", Kind = "mouse", Percent = 85, Fresh = true, Charging = false }
        };
        ctrl.SyncItems(wokeItems, "native", true, true, t);
        Check(ctrl.Slots[0].Pulse == 1f && ctrl.IsAnimating, "sleep -> wake triggers Pulse highlight and starts animation");
        for (int i = 0; i < 50; i++) {
            t += 16.0;
            ctrl.Step(0.016f, t, "native", true, out spotP, out evT);
        }
        Check(ctrl.IsAnimating && ctrl.Slots[0].Pulse > 0.25f, "sleep -> wake pulse stays visible after 800ms (" + ctrl.Slots[0].Pulse.ToString("F2") + ")");
        for (int i = 0; i < 50; i++) {
            t += 16.0;
            ctrl.Step(0.016f, t, "native", true, out spotP, out evT);
        }
        Check(!ctrl.IsAnimating && ctrl.Slots[0].Pulse <= 0.01f, "sleep -> wake pulse settles to zero idle within 1600ms");

        // #3667: switching layoutMode standard -> stacked and showIcons true -> false must shrink pill width smoothly to exact target.
        var fourItems = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "d1", Name = "Mouse", Kind = "mouse", Percent = 35, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "d2", Name = "Keyboard", Kind = "keyboard", Percent = 81, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "d3", Name = "Headset", Kind = "headset", Percent = 70, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "d4", Name = "Earbuds", Kind = "earbuds", Percent = 100, Fresh = true }
        };
        var layoutCtrl = new MicroAnimationController();
        layoutCtrl.ResetImmediate(fourItems, "native", true, "standard");
        float stdW = layoutCtrl.CurrentPillWidth;
        float stackedTarget = TaskbarOverlayRenderer.ComputeLogicalSize(fourItems, true, false, 48f, "stacked", "native").Width;
        layoutCtrl.SyncItems(fourItems, "native", true, true, 1000.0, null, "stacked");
        Check(layoutCtrl.IsAnimating, "#3667 standard -> stacked marks controller animating");
        double lt = 1000.0;
        for (int i = 0; i < 80; i++) {
            lt += 16.0;
            layoutCtrl.Step(0.016f, lt, "native", true, out spotP, out evT, "stacked");
        }
        Check(!layoutCtrl.IsAnimating && Math.Abs(layoutCtrl.CurrentPillWidth - stackedTarget) <= 1f && layoutCtrl.CurrentPillWidth < stdW - 80f,
            "#3667 stacked width converged cleanly: cur=" + layoutCtrl.CurrentPillWidth.ToString("F1") + " target=" + stackedTarget.ToString("F1"));

        float noIconTarget = TaskbarOverlayRenderer.ComputeLogicalSize(fourItems, false, false, 48f, "standard", "native").Width;
        layoutCtrl.ResetImmediate(fourItems, "native", true, "standard");
        layoutCtrl.SyncItems(fourItems, "native", false, true, lt, null, "standard");
        Check(layoutCtrl.IsAnimating, "#3667 showIcons true -> false marks controller animating");
        for (int i = 0; i < 80; i++) {
            lt += 16.0;
            layoutCtrl.Step(0.016f, lt, "native", false, out spotP, out evT, "standard");
        }
        Check(!layoutCtrl.IsAnimating && Math.Abs(layoutCtrl.CurrentPillWidth - noIconTarget) <= 1f,
            "#3667 showIcons false width converged cleanly: cur=" + layoutCtrl.CurrentPillWidth.ToString("F1") + " target=" + noIconTarget.ToString("F1"));

        Console.WriteLine("PASS MicroAnimationEngine SmoothDamp, continuous gap, 3x3x3 render matrix and idle settle");
    }

    static void TestDeviceSettingsRoundTripAndLegacyDefaults(string workDir) {
        string path = Path.Combine(workDir, "beta11-settings-roundtrip.json");
        var pref = new AudioBindings();
        pref.TaskbarOverlayStyle = "matrix";
        pref.BatterySemanticColorMode = "tricolor";
        pref.EnableMicroAnimations = false;
        pref.DesktopWidget.SurfaceMode = "transparent";
        pref.TaskbarOverlay.SurfaceMode = "card";
        pref.TaskbarOverlay.OpacityPercent = 75;
        pref.KnownAdaptedDeviceIds = new List<string> { "dev:1", "dev:2", "dev:1" };
        for (int i = 0; i < 150; i++) pref.KnownAdaptedDeviceIds.Add("dev:extra:" + i);

        DeviceSettings.SaveBindings(path, pref);
        var loaded = DeviceSettings.LoadBindings(path);
        Check(loaded.TaskbarOverlayStyle == "matrix", "roundtrip TaskbarOverlayStyle");
        Check(loaded.BatterySemanticColorMode == "tricolor", "roundtrip BatterySemanticColorMode");
        Check(!loaded.EnableMicroAnimations, "roundtrip EnableMicroAnimations");
        Check(loaded.DesktopWidget.SurfaceMode == "transparent", "roundtrip DesktopWidget.SurfaceMode");
        Check(loaded.TaskbarOverlay.SurfaceMode == "card", "roundtrip TaskbarOverlay.SurfaceMode");
        Check(loaded.TaskbarOverlay.OpacityPercent == 75, "roundtrip TaskbarOverlay.OpacityPercent");
        Check(loaded.KnownAdaptedDeviceIds != null && loaded.KnownAdaptedDeviceIds.Count <= 128, "KnownAdaptedDeviceIds deduped and capped at 128");
        Check(loaded.KnownAdaptedDeviceIds.Contains("dev:1") && loaded.KnownAdaptedDeviceIds.Contains("dev:2"), "KnownAdaptedDeviceIds preserves entries");

        // Legacy JSON missing all beta.11 fields must default safely
        string legacyPath = Path.Combine(workDir, "beta11-legacy.json");
        File.WriteAllText(legacyPath, "{\"SchemaVersion\":1,\"Theme\":\"dark\",\"DesktopWidget\":{\"Enabled\":true,\"Style\":\"capsule\"},\"TaskbarOverlay\":{\"Enabled\":true,\"MaxDevices\":3}}", new UTF8Encoding(false));
        var legacy = DeviceSettings.LoadBindings(legacyPath);
        Check(legacy.TaskbarOverlayStyle == "native", "legacy default TaskbarOverlayStyle=native");
        Check(legacy.BatterySemanticColorMode == "neutral", "legacy default BatterySemanticColorMode=neutral");
        Check(legacy.EnableMicroAnimations, "legacy default EnableMicroAnimations=true");
        Check(legacy.DesktopWidget.SurfaceMode == "auto_blend", "legacy default DesktopWidget.SurfaceMode=auto_blend");
        Check(legacy.TaskbarOverlay.SurfaceMode == "auto_blend", "legacy default TaskbarOverlay.SurfaceMode=auto_blend");
        Check(legacy.TaskbarOverlay.OpacityPercent == 100, "legacy default TaskbarOverlay.OpacityPercent=100");
        Check(legacy.KnownAdaptedDeviceIds != null && legacy.KnownAdaptedDeviceIds.Count == 0, "legacy default KnownAdaptedDeviceIds empty");

        Console.WriteLine("PASS DeviceSettings beta.11 roundtrip, cap and legacy defaults");
    }

    static void TestPlacementPreviewAndCGradeHook(string workDir) {
        var palDark = ThemePalette.Current(true);
        var pref = new AudioBindings();
        pref.TaskbarOverlayStyle = "ring";
        pref.BatterySemanticColorMode = "tricolor";
        pref.DesktopWidget.Style = "rings";
        pref.DesktopWidget.SurfaceMode = "auto_blend";
        pref.DesktopWidget.AutoHideOnEdge = true;
        pref.DesktopWidget.DockEdge = "right";
        pref.TaskbarOverlay.SurfaceMode = "auto_blend";

        using (var preview = new ControlCenterPlacementPreview(palDark, true, 1f)) {
            preview.Size = new Size(600, 152);
            using (var bmp = new Bitmap(600, 152)) {
                for (int mode = 0; mode < 3; mode++) {
                    for (int preset = 0; preset < 4; preset++) {
                        preview.SetBackdropPreset(preset);
                        preview.UpdateLiveState(palDark, true, mode, pref);
                        preview.DrawToBitmap(bmp, new Rectangle(0, 0, 600, 152));
                    }
                }
                preview.UpdateLiveState(palDark, true, 2, pref);
                string c0 = preview.TriggerNextPreviewAnimation();
                string c1 = preview.TriggerNextPreviewAnimation();
                string c2 = preview.TriggerNextPreviewAnimation();
                string c3 = preview.TriggerNextPreviewAnimation();
                string c4 = preview.TriggerNextPreviewAnimation();
                Check(c0.Contains("充电"), "preview anim cycle 0 charge");
                Check(c1.Contains("断开"), "preview anim cycle 1 disconnect");
                Check(c2.Contains("连接"), "preview anim cycle 2 connect");
                Check(c3.Contains("适配"), "preview anim cycle 3 first adapt");
                Check(c4.Contains("充满"), "preview anim cycle 4 full");
                preview.DrawToBitmap(bmp, new Rectangle(0, 0, 600, 152));
                // Verify hiding stops preview timer (0% idle CPU)
                preview.CreateControl();
                preview.Visible = true;
                preview.TriggerNextPreviewAnimation();
                Check(preview.IsPreviewAnimating, "preview timer runs while visible and animating");
                preview.Visible = false;
                Check(!preview.IsPreviewAnimating, "hiding preview stops animation timer immediately");
            }
        }

        // Verify ControlCenterForm exposes live preview controls + C-grade positive feedback hook
        string settingsPath = Path.Combine(workDir, "cc-beta11-settings.json");
        var testPref = new AudioBindings { ThemeStyle = "graphite", Theme = "dark", DevicesOverviewLayout = "list", ReducedMotion = true, RememberReadings = false };
        DeviceSettings.UseTransientConfiguration(testPref);
        using (var ctx = new TrayContext(false,
            delegate(bool battery) { return new MouseSnapshot(); },
            delegate(int stage) { return null; },
            null,
            delegate { return new AudioReading { TimestampUtc = DateTime.UtcNow, ActiveOutput = "speaker", Devices = new AudioDeviceChoice[0] }; },
            false, null, null, null,
            delegate { return false; },
            null, null, null, null,
            delegate(AudioBindings s) {
                DeviceSettings.SaveBindings(settingsPath, s);
                DeviceSettings.UseTransientConfiguration(s);
            })) {
            ctx.NativeMousePresent = false;
            ctx.GenericReady = true;
            ctx.WirelessDevices = new[] {
                new WirelessDevice {
                    Id = "cgrade:mouse",
                    PhysicalId = "cgrade:phys",
                    Name = "Test C-Grade Mouse",
                    Kind = "mouse",
                    Provider = "test_provider",
                    Percent = 76,
                    Fresh = true,
                    Online = true,
                    ConnectionState = "connected",
                    VerificationLevel = "C"
                }
            };
            ctx.ShowControlCenter(ControlCenterPage.Placement);
            var form = ctx.ActiveControlCenter;
            Application.DoEvents();
            try {
                form.SelectPlacementCard(1);
                Application.DoEvents();
                Check(FindByName(form, "PlacementLivePreview") != null, "Placement Tab 1 has PlacementLivePreview");
                Check(FindByName(form, "PlacementPreviewBackdropSegments") != null, "Placement Tab 1 has backdrop selector");
                Check(FindByName(form, "PlacementPreviewPlayAnimButton") != null, "Placement Tab 1 has play animation button");
                Check(FindByName(form, "WidgetSurfaceModeSegments") != null, "Placement Tab 1 has surface mode selector");
                Check(FindByName(form, "WidgetSemanticColorSegments") != null, "Placement Tab 1 has semantic color selector");
                Check(FindByName(form, "WidgetMicroAnimToggle") != null, "Placement Tab 1 has micro anim toggle");

                form.SelectPlacementCard(2);
                Application.DoEvents();
                Check(FindByName(form, "TaskbarSurfaceModeSegments") != null, "Placement Tab 2 has surface mode selector");
                Check(FindByName(form, "TaskbarStyleSegments") != null, "Placement Tab 2 has geometric style selector");
                Check(FindByName(form, "TaskbarSemanticColorSegments") != null, "Placement Tab 2 has semantic color selector");
                Check(FindByName(form, "TaskbarMicroAnimToggle") != null, "Placement Tab 2 has micro anim toggle");

                // Devices Split Detail for C-grade device shows positive feedback hook
                form.SelectPage(ControlCenterPage.Devices);
                Application.DoEvents();
                Check(FindByName(form, "CGradePositiveFeedbackButton") != null, "C-grade device detail shows CGradePositiveFeedbackButton");

                // Switch to A-grade only device: hook must not appear
                ctx.WirelessDevices = new[] {
                    new WirelessDevice {
                        Id = "agrade:mouse",
                        PhysicalId = "agrade:phys",
                        Name = "Test A-Grade Mouse",
                        Kind = "mouse",
                        Provider = "test_provider",
                        Percent = 91,
                        Fresh = true,
                        Online = true,
                        ConnectionState = "connected",
                        VerificationLevel = "A"
                    }
                };
                form.SelectPage(ControlCenterPage.Placement);
                form.SelectPage(ControlCenterPage.Devices);
                Application.DoEvents();
                Check(FindByName(form, "CGradePositiveFeedbackButton") == null, "A-grade device detail does not show CGradePositiveFeedbackButton");
            } finally {
                if (form != null && !form.IsDisposed) form.Close();
                Application.DoEvents();
            }
        }
        Console.WriteLine("PASS ControlCenterPlacementPreview 3-tab render, anim cycle and C-grade feedback hook");
    }

    static string SendRawHttp(int port, string rawRequest) {
        using (var tcp = new TcpClient()) {
            tcp.Connect("127.0.0.1", port);
            tcp.ReceiveTimeout = 3000;
            tcp.SendTimeout = 3000;
            using (var stream = tcp.GetStream()) {
                byte[] req = Encoding.UTF8.GetBytes(rawRequest);
                stream.Write(req, 0, req.Length);
                stream.Flush();
                using (var ms = new MemoryStream()) {
                    byte[] buf = new byte[4096];
                    int read;
                    while ((read = stream.Read(buf, 0, buf.Length)) > 0) {
                        ms.Write(buf, 0, read);
                    }
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
            }
        }
    }

    static void TestLocalApiVisualPrefsAndMicroEventSse(string workDir) {
        string sessionPath = Path.Combine(workDir, "api-micro-session.json");
        using (var server = new LocalApiServer(sessionPath)) {
            string visualPrefs = "{\"style\":\"matrix\",\"semanticColorMode\":\"tricolor\",\"enableMicroAnimations\":true,\"taskbarSurfaceMode\":\"auto_blend\",\"widgetSurfaceMode\":\"transparent\"}";
            string snap = "{\"schema\":1,\"generatedAtUtc\":\"2026-12-03T14:00:00Z\",\"appVersion\":\"1.4.2-beta.11\",\"deviceCount\":0,\"visualPreferences\":" + visualPrefs + ",\"devices\":[]}";
            server.UpdateSnapshot(snap, "[]", visualPrefs);
            server.Start(0);
            int port = server.Port;
            string sessionJson = File.ReadAllText(sessionPath, Encoding.UTF8);
            var parsed = PackJson.Parse(Encoding.UTF8.GetBytes(sessionJson)) as Dictionary<string, object>;
            string token = parsed != null && parsed.ContainsKey("token") ? (string)parsed["token"] : "";
            Check(!String.IsNullOrEmpty(token), "session file contains token");

            // 1. JSON-RPC getSnapshot includes visualPreferences
            string rpcBody = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"getSnapshot\"}";
            string rpcReq = "POST /rpc HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nAuthorization: Bearer " + token + "\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(rpcBody) + "\r\nConnection: close\r\n\r\n" + rpcBody;
            string rpcResp = SendRawHttp(port, rpcReq);
            Check(rpcResp.Contains("\"visualPreferences\"") && rpcResp.Contains("\"matrix\"") && rpcResp.Contains("\"tricolor\""), "getSnapshot exposes visualPreferences");

            // 2. Live SSE receives micro_event frame
            using (var tcp = new TcpClient()) {
                tcp.Connect("127.0.0.1", port);
                tcp.ReceiveTimeout = 3000;
                using (var stream = tcp.GetStream()) {
                    string sseReq = "GET /events HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nAuthorization: Bearer " + token + "\r\n\r\n";
                    byte[] reqBytes = Encoding.ASCII.GetBytes(sseReq);
                    stream.Write(reqBytes, 0, reqBytes.Length);
                    stream.Flush();

                    var sb = new StringBuilder();
                    byte[] buf = new byte[4096];
                    var initDeadline = DateTime.UtcNow.AddMilliseconds(2000);
                    while (DateTime.UtcNow < initDeadline && !sb.ToString().Contains("event: snapshot")) {
                        int n = stream.Read(buf, 0, buf.Length);
                        if (n <= 0) break;
                        sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                    }
                    Check(sb.ToString().Contains("event: snapshot"), "SSE delivers initial snapshot");

                    string evJson = LocalApiController.FormatMicroEventJson("charging_started", "dev:1", "ATK A9", "mouse", 65, true);
                    server.BroadcastMicroEvent(evJson);
                    string ev2Json = LocalApiController.FormatMicroEventJson("first_adapted", "dev:2", "NuPhy Air75", "keyboard", 90, false);
                    server.BroadcastMicroEvent(ev2Json);

                    var deadline = DateTime.UtcNow.AddMilliseconds(2500);
                    while (DateTime.UtcNow < deadline && (!sb.ToString().Contains("charging_started") || !sb.ToString().Contains("first_adapted"))) {
                        if (stream.DataAvailable) {
                            int r = stream.Read(buf, 0, buf.Length);
                            if (r <= 0) break;
                            sb.Append(Encoding.UTF8.GetString(buf, 0, r));
                        } else {
                            Thread.Sleep(25);
                        }
                    }
                    string all = sb.ToString();
                    Check(all.Contains("event: micro_event"), "SSE emits event: micro_event");
                    Check(all.Contains("\"type\":\"charging_started\"") && all.Contains("\"charging\":true"), "SSE delivers charging_started payload");
                    Check(all.Contains("\"type\":\"first_adapted\"") && all.Contains("\"deviceId\":\"dev:2\""), "SSE delivers first_adapted payload");
                }
            }
        }
        Console.WriteLine("PASS LocalApiServer visualPreferences snapshot and SSE micro_event broadcast");
    }

    static void TestSpringPhysicsAndZeroIdleDriver() {
        // 1. Underdamped spring reaches subtle tactile overshoot and settles cleanly to exact target
        var snappy = new SpringChannel(0f, SpringParams.Snappy);
        snappy.SetTarget(100f, true);
        float maxSeen = 0f;
        int steps = 0;
        while (steps < 180 && snappy.Step(1f / 60f)) {
            if (snappy.Value > maxSeen) maxSeen = snappy.Value;
            steps++;
        }
        Check(snappy.Settled && Math.Abs(snappy.Value - 100f) < 0.001f && snappy.Velocity == 0f, "underdamped spring settles to exact target with zero residual velocity");
        Check(maxSeen > 100.5f && maxSeen < 108f, "Snappy preset produces subtle tactile overshoot (0.5%..8%): " + maxSeen);

        // 2. Critically damped & overdamped converge monotonically without overshoot
        var crit = new SpringChannel(0f, new SpringParams(400f, 1.0f));
        crit.SetTarget(100f, true);
        float critMax = 0f;
        for (int i = 0; i < 180 && crit.Step(1f / 60f); i++) if (crit.Value > critMax) critMax = crit.Value;
        Check(crit.Settled && critMax <= 100.01f, "critically damped spring converges without overshoot");

        var over = new SpringChannel(0f, new SpringParams(400f, 1.35f));
        over.SetTarget(100f, true);
        float overMax = 0f;
        for (int i = 0; i < 240 && over.Step(1f / 60f); i++) if (over.Value > overMax) overMax = over.Value;
        Check(over.Settled && overMax <= 100.01f, "overdamped spring converges without overshoot");

        // 3. Mid-flight retargeting preserves velocity continuity (no teleport)
        var retarget = new SpringChannel(0f, SpringParams.Smooth);
        retarget.SetTarget(100f, true);
        for (int i = 0; i < 5; i++) retarget.Step(1f / 60f);
        float midVal = retarget.Value;
        float midVel = retarget.Velocity;
        retarget.SetTarget(20f, true);
        Check(Math.Abs(retarget.Value - midVal) < 0.001f && Math.Abs(retarget.Velocity - midVel) < 0.001f, "mid-flight retarget preserves position & momentum");
        for (int i = 0; i < 180 && retarget.Step(1f / 60f); i++) { }
        Check(retarget.Settled && Math.Abs(retarget.Value - 20f) < 0.001f, "retargeted spring settles cleanly to new target");

        // 4. Reduced motion snaps instantaneously
        var snapped = new SpringChannel(0f, SpringParams.Snappy);
        snapped.SetTarget(50f, false);
        Check(snapped.Settled && snapped.Value == 50f && snapped.Velocity == 0f, "allowMotion=false snaps immediately");

        // 5. SharedMotionDriver stops timer automatically when last subscriber finishes (0% idle CPU)
        int ticks = 0;
        var h = SharedMotionDriver.Subscribe(delegate(float dt) {
            ticks++;
            return ticks < 3;
        });
        Check(h != null && SharedMotionDriver.IsRunning && SharedMotionDriver.ActiveCount >= 1, "SharedMotionDriver starts when subscriber registers");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (SharedMotionDriver.IsRunning && sw.ElapsedMilliseconds < 1500) {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        Check(ticks == 3 && !SharedMotionDriver.IsRunning && SharedMotionDriver.ActiveCount == 0, "SharedMotionDriver auto-stops immediately after all subscribers settle (0% idle CPU)");

        // 6. Closed-form EvaluateStepResponse starts at 0 and converges smoothly to 1 (including overdamped zeta > 1)
        float r0 = SpringChannel.EvaluateStepResponse(0f, SpringParams.PopupOpen);
        float rEnd = SpringChannel.EvaluateStepResponse(0.6f, SpringParams.PopupOpen);
        Check(r0 == 0f && Math.Abs(rEnd - 1f) < 0.01f, "EvaluateStepResponse matches 0 -> 1 analytical boundary");

        var overSpec = new SpringParams(100f, 2.0f);
        var critSpec = new SpringParams(100f, 1.0f);
        float overT = SpringChannel.EvaluateStepResponse(0.1f, overSpec);
        float critT = SpringChannel.EvaluateStepResponse(0.1f, critSpec);
        var overStepCheck = new SpringChannel(0f, overSpec);
        overStepCheck.SetTarget(1f, true);
        overStepCheck.Step(0.05f);
        overStepCheck.Step(0.05f);
        Check(overT > 0.1f && overT < critT - 0.05f && Math.Abs(overT - overStepCheck.Value) < 0.002f,
            "EvaluateStepResponse uses exact overdamped branch matching Step(): eval=" + overT + " step=" + overStepCheck.Value + " crit=" + critT);
        float hugeZeta = SpringChannel.EvaluateStepResponse(0.2f, new SpringParams(400f, 1e8f));
        Check(!Single.IsNaN(hugeZeta) && !Single.IsInfinity(hugeZeta) && hugeZeta >= 0f && hugeZeta <= 1f,
            "EvaluateStepResponse stays finite and bounded under extreme overdamping");

        // 7. Step() guards double->float overflow to Infinity and snaps cleanly to target
        var hugeSpring = new SpringChannel(-1e38f, new SpringParams(10000f, 0.8f));
        hugeSpring.SetTarget(1e38f, true);
        bool hugeRunning = hugeSpring.Step(0.016f);
        Check(!hugeRunning && !Single.IsNaN(hugeSpring.Value) && !Single.IsInfinity(hugeSpring.Value)
            && !Single.IsNaN(hugeSpring.Velocity) && !Single.IsInfinity(hugeSpring.Velocity)
            && hugeSpring.Value == 1e38f && hugeSpring.Velocity == 0f,
            "SpringChannel.Step guards double->float overflow without leaking Infinity");

        // 8. Mid-tick Unsubscribe prevents a sibling subscriber cancelled by an earlier callback from running
        int firstTickRuns = 0, cancelledSiblingRuns = 0;
        object siblingHandle = null;
        object firstHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
            firstTickRuns++;
            SharedMotionDriver.Unsubscribe(siblingHandle);
            return false;
        });
        siblingHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
            cancelledSiblingRuns++;
            return false;
        });
        var swCancel = System.Diagnostics.Stopwatch.StartNew();
        while (SharedMotionDriver.IsRunning && swCancel.ElapsedMilliseconds < 1500) {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        Check(firstHandle != null && firstTickRuns == 1 && cancelledSiblingRuns == 0 && !SharedMotionDriver.IsRunning && SharedMotionDriver.ActiveCount == 0,
            "SharedMotionDriver skips sibling subscriber unsubscribed earlier in the same tick");

        // 9. Adaptive high-refresh VSync timing layout, integer-divisor stride math and overload protection
        Check(SharedMotionDriver.DwmTimingInfoSize == 292,
            "SharedMotionDriver.DwmTimingInfo matches exact 292-byte Windows SDK layout: " + SharedMotionDriver.DwmTimingInfoSize);
        Check(SharedMotionDriver.ComputeBaseStride(60) == 1
            && SharedMotionDriver.ComputeBaseStride(75) == 1
            && SharedMotionDriver.ComputeBaseStride(120) == 1
            && SharedMotionDriver.ComputeBaseStride(144) == 1
            && SharedMotionDriver.ComputeBaseStride(165) == 1,
            "ComputeBaseStride keeps 60-165Hz at 1:1 native VSync");
        Check(SharedMotionDriver.ComputeBaseStride(240) == 2
            && SharedMotionDriver.ComputeBaseStride(280) == 2
            && SharedMotionDriver.ComputeBaseStride(300) == 2
            && SharedMotionDriver.ComputeBaseStride(360) == 3
            && SharedMotionDriver.ComputeBaseStride(480) == 4
            && SharedMotionDriver.ComputeBaseStride(540) == 4,
            "ComputeBaseStride selects zero-judder integer divisors for 240-540Hz");
        Check(SharedMotionDriver.ComputeBaseStride(0) == 1
            && SharedMotionDriver.ComputeBaseStride(-120) == 1
            && SharedMotionDriver.ComputeBaseStride(double.NaN) == 1
            && SharedMotionDriver.ComputeBaseStride(9999) == 1,
            "ComputeBaseStride guards invalid refresh rates safely");
        int overStreak = 0, underStreak = 0, extra = 0;
        for (int f = 0; f < 4; f++) {
            extra = SharedMotionDriver.UpdateAdaptiveExtraStride(144.0, 1, extra, 6.2, ref overStreak, ref underStreak);
        }
        Check(extra == 1, "UpdateAdaptiveExtraStride raises stride after 4 frames >72% budget (144Hz -> 72fps protection)");
        for (int f = 0; f < 18; f++) {
            extra = SharedMotionDriver.UpdateAdaptiveExtraStride(144.0, 1, extra, 2.0, ref overStreak, ref underStreak);
        }
        Check(extra == 0, "UpdateAdaptiveExtraStride recovers to native VSync after 18 light frames <45% next budget");
        Check(SharedMotionDriver.DetectedRefreshHz >= 24.0 && SharedMotionDriver.EffectiveStride >= 1,
            "SharedMotionDriver exposes valid DetectedRefreshHz=" + SharedMotionDriver.DetectedRefreshHz + " stride=" + SharedMotionDriver.EffectiveStride);

        Console.WriteLine("PASS SpringPhysics closed-form ODE, retargeting and 0% idle SharedMotionDriver");
    }

    static void TestV142TriageFixes(string workDir) {
        // 1. #1677: Multi-device tray tooltip smart budgeting preserves every device percentage within 63 chars
        var g502 = new WirelessCard {
            Id = "logi:g502",
            Name = "G502 LIGHTSPEED Wireless Gaming Mouse",
            Kind = "mouse",
            Battery = new BatteryView { Name = "G502 LIGHTSPEED Wireless Gaming Mouse", Percent = 13, Fresh = true }
        };
        var vgn = new WirelessCard {
            Id = "vgn:v98",
            Name = "VGN V98 Pro V3 2.4G Dongle",
            Kind = "keyboard",
            Battery = new BatteryView { Name = "VGN V98 Pro V3 2.4G Dongle", Percent = 85, Fresh = true }
        };
        var tv2 = TraySelection.Present(new List<WirelessCard> { g502, vgn }, g502, null);
        Check(tv2.Tooltip.Length <= 63, "#1677 2-device tooltip fits within 63-char NotifyIcon limit (len=" + tv2.Tooltip.Length + ")");
        Check(tv2.Tooltip.Contains("13%") && tv2.Tooltip.Contains("85%"), "#1677 2-device tooltip preserves both percentages: " + tv2.Tooltip);
        Check(tv2.Tooltip.Contains("G502") && tv2.Tooltip.Contains("VGN V98 Pro V3"), "#1677 2-device tooltip preserves recognizable names");

        var extra3 = new WirelessCard { Id = "h3", Name = "HyperX Cloud Alpha Wireless Gaming Headset", Kind = "headset", Battery = new BatteryView { Name = "HyperX Cloud Alpha Wireless Gaming Headset", Percent = 62, Fresh = true, Charging = true } };
        var extra4 = new WirelessCard { Id = "g4", Name = "Xbox Wireless Controller", Kind = "gamepad", Battery = new BatteryView { Name = "Xbox Wireless Controller", Percent = 44, Fresh = false } };
        var tv4 = TraySelection.Present(new List<WirelessCard> { g502, vgn, extra3, extra4 }, g502, null);
        Check(tv4.Tooltip.Length <= 63, "#1677 4-device tooltip fits within 63 chars (len=" + tv4.Tooltip.Length + ")");
        Check(tv4.Tooltip.Contains("13%") && tv4.Tooltip.Contains("85%") && tv4.Tooltip.Contains("62%") && tv4.Tooltip.Contains("+1台"), "#1677 4-device tooltip preserves top 3 percentages and overflow count: " + tv4.Tooltip);

        // 2. #1708: Primary tray icon group 1 rename persistence & delete protection
        string pPath = Path.Combine(workDir, "triage-primary-rename.json");
        var pPref = new AudioBindings();
        TrayConfiguration.Rename(pPref, TrayConfiguration.FirstId, " 主外设组 ");
        Check(TrayConfiguration.PrimaryName(pPref) == "主外设组" && TrayConfiguration.Name(pPref, TrayConfiguration.FirstId) == "主外设组", "#1708 primary tray group rename works");
        DeviceSettings.SaveBindings(pPath, pPref);
        var pLoaded = DeviceSettings.LoadBindings(pPath);
        Check(TrayConfiguration.PrimaryName(pLoaded) == "主外设组", "#1708 primary tray group name persists round-trip");
        TrayConfiguration.Rename(pLoaded, TrayConfiguration.FirstId, TrayConfiguration.FirstName);
        Check(pLoaded.PrimaryTrayGroupName == null && TrayConfiguration.PrimaryName(pLoaded) == TrayConfiguration.FirstName, "#1708 resetting primary tray name clears custom override");
        bool deleteRejected = false;
        try { TrayConfiguration.Remove(pLoaded, TrayConfiguration.FirstId); } catch (InvalidOperationException) { deleteRejected = true; }
        Check(deleteRejected, "#1708 primary tray group still cannot be deleted");

        // 3. #1707: TaskbarOverlay ScaleMode round-trip & taskbar-height-clamped effective scale
        string sPath = Path.Combine(workDir, "triage-scale-mode.json");
        var sPref = new AudioBindings();
        sPref.TaskbarOverlay.ScaleMode = "large";
        sPref.TaskbarOverlay.HideOfflineDevices = false;
        DeviceSettings.SaveBindings(sPath, sPref);
        var sLoaded = DeviceSettings.LoadBindings(sPath);
        Check(sLoaded.TaskbarOverlay.ScaleMode == "large" && !sLoaded.TaskbarOverlay.HideOfflineDevices, "#1707/#1687 ScaleMode and HideOfflineDevices persist round-trip");
        var snap48 = new TaskbarEnvironmentSnapshot { TaskbarRect = new Rectangle(0, 1032, 1920, 48) };
        var snap34 = new TaskbarEnvironmentSnapshot { TaskbarRect = new Rectangle(0, 1046, 1920, 34) };
        float stdScale = TaskbarBatteryOverlayForm.ComputeEffectiveScale(1f, "standard", snap48, false, new Size(140, 28));
        float lrgScale48 = TaskbarBatteryOverlayForm.ComputeEffectiveScale(1f, "large", snap48, false, new Size(140, 28));
        float lrgScale34 = TaskbarBatteryOverlayForm.ComputeEffectiveScale(1f, "large", snap34, false, new Size(140, 28));
        Check(Math.Abs(stdScale - 1f) < 0.001f, "#1707 standard scale remains 1.0");
        Check(lrgScale48 > 1.15f && lrgScale48 <= 1.21f, "#1707 large scale boosts to ~1.20 on 48px taskbar");
        Check(lrgScale34 * 28f <= 30.5f, "#1707 large scale clamps safely to thin taskbar height");

        // 4. #1687: Sleeping item rendering in horizontal (3 styles) and vertical taskbar overlay
        var sleepingItems = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "sleep_m", Name = "ATK A9", Kind = "mouse", Percent = 72, Fresh = false, Charging = false },
            new TaskbarOverlayRenderer.Item { Id = "live_k", Name = "NuPhy", Kind = "keyboard", Percent = 88, Fresh = true, Charging = false }
        };
        var sleepCtrl = new MicroAnimationController();
        var tbSample = ControlCenterPlacementPreview.SimulatedTaskbarSample(0);
        using (var bmp = new Bitmap(240, 120))
        using (var g = Graphics.FromImage(bmp)) {
            foreach (string st in new[] { "native", "matrix", "ring" }) {
                sleepCtrl.ResetImmediate(sleepingItems, st, true);
                sleepCtrl.PaintHorizontalTaskbarPill(g, new RectangleF(4, 4, 200, 28), st, "neutral", true, tbSample, "auto_blend", 100, 500.0, 0f, 0f);
            }
            TaskbarOverlayRenderer.Paint(g, new SizeF(48, 100), sleepingItems, true, ThemePalette.Current(true), true, true, tbSample, "auto_blend", 100, "neutral");
            TaskbarOverlayRenderer.Paint(g, new SizeF(160, 28), sleepingItems, true, ThemePalette.Current(true), true, false, tbSample, "auto_blend", 100, "neutral");
        }

        // 5. ControlCenter Placement UI exposes TrayGroupNameInput_g1 (#1708) and TaskbarScaleModeSegments (#1707) + HideOffline toggle (#1687)
        string ccPath = Path.Combine(workDir, "triage-cc-ui.json");
        var ccPref = new AudioBindings { ThemeStyle = "graphite", Theme = "dark", ReducedMotion = true, RememberReadings = false };
        DeviceSettings.UseTransientConfiguration(ccPref);
        using (var ctx = new TrayContext(false,
            delegate(bool battery) { return new MouseSnapshot(); },
            delegate(int stage) { return null; },
            null,
            delegate { return new AudioReading { TimestampUtc = DateTime.UtcNow, ActiveOutput = "speaker", Devices = new AudioDeviceChoice[0] }; },
            false, null, null, null,
            delegate { return false; },
            null, null, null, null,
            delegate(AudioBindings s) {
                DeviceSettings.SaveBindings(ccPath, s);
                DeviceSettings.UseTransientConfiguration(s);
            })) {
            ctx.ShowControlCenter(ControlCenterPage.Placement);
            var form = ctx.ActiveControlCenter;
            Application.DoEvents();
            try {
                form.SelectPlacementCard(0);
                Application.DoEvents();
                Check(FindByName(form, "TrayGroupNameInput_g1") != null, "#1708 Placement Tab 0 renders primary tray icon 1 rename box");

                form.SelectPlacementCard(2);
                Application.DoEvents();
                Check(FindByName(form, "TaskbarScaleModeSegments") != null, "#1707 Placement Tab 2 renders TaskbarScaleModeSegments");
                Check(FindByName(form, "TaskbarOverlayHideOfflineToggle") != null, "#1687 Placement Tab 2 renders sleep/offline hide toggle");
            } finally {
                if (form != null && !form.IsDisposed) form.Close();
                Application.DoEvents();
            }
        }

        Console.WriteLine("PASS v1.4.2 triage UI fixes (#1677 tooltip, #1708 primary rename, #1707 scale, #1687 sleep render)");
    }

    static void TestHeadsetAutoSwitchAndCustomColors(string workDir) {
        // 1. HeadsetAutoSwitchPolicy state machine: opt-in, silent startup baseline, connect/disconnect, cooldown, missing endpoint
        var policy = new HeadsetAutoSwitchPolicy();
        var t0 = new DateTime(2026, 12, 4, 14, 0, 0, DateTimeKind.Utc);
        bool missing;
        // Startup baseline: headset already connected on launch must NEVER hijack audio
        Check(policy.Evaluate("connect_and_restore", true, true, true, true, false, "speaker", false, t0, out missing) == null && !missing,
            "HeadsetAutoSwitch startup baseline silent when headset already connected");
        // Staying connected is a no-op
        Check(policy.Evaluate("connect_and_restore", true, true, true, true, false, "speaker", false, t0.AddSeconds(5), out missing) == null,
            "HeadsetAutoSwitch steady connected is no-op");
        // Disconnect switches back to speaker in connect_and_restore
        Check(policy.Evaluate("connect_and_restore", false, true, true, true, false, "headset", false, t0.AddSeconds(10), out missing) == "speaker",
            "HeadsetAutoSwitch connect_and_restore restores speaker on disconnect");
        // Rapid reconnect within 3s cooldown is suppressed
        Check(policy.Evaluate("connect_and_restore", true, true, true, true, false, "speaker", false, t0.AddSeconds(11), out missing) == null,
            "HeadsetAutoSwitch 3s cooldown suppresses rapid flap");
        // Disconnect & reconnect after cooldown switches to headset
        Check(policy.Evaluate("connect_and_restore", false, true, true, true, false, "speaker", false, t0.AddSeconds(14), out missing) == null,
            "HeadsetAutoSwitch no-op when already on speaker");
        Check(policy.Evaluate("connect_and_restore", true, true, true, true, false, "speaker", false, t0.AddSeconds(18), out missing) == "headset",
            "HeadsetAutoSwitch switches to headset on connect edge after cooldown");
        // Off mode never triggers
        policy.Reset(false);
        Check(policy.Evaluate("off", true, true, true, true, false, "speaker", false, t0.AddSeconds(30), out missing) == null,
            "HeadsetAutoSwitch off mode never switches");
        // Connect-only mode switches on connect, ignores disconnect
        policy.Reset(false);
        Check(policy.Evaluate("connect", true, true, true, true, false, "speaker", false, t0.AddSeconds(40), out missing) == "headset",
            "HeadsetAutoSwitch connect mode switches on connect");
        Check(policy.Evaluate("connect", false, true, true, true, false, "headset", false, t0.AddSeconds(50), out missing) == null,
            "HeadsetAutoSwitch connect mode ignores disconnect");
        // Missing headset audio endpoint signals deferred refresh retry without swallowing the rising edge (#4701)
        policy.Reset(false);
        Check(policy.Evaluate("connect", true, true, false, true, false, "speaker", false, t0.AddSeconds(60), out missing) == null && missing,
            "HeadsetAutoSwitch sets endpointMissingForConnect when HID arrives before CoreAudio");
        Check(policy.Evaluate("connect", true, true, true, true, false, "speaker", false, t0.AddSeconds(61), out missing) == "headset" && !missing,
            "#4701 unconsumed connect edge fires immediately once headset endpoint is bound or ready");
        // Same endpoint or userBusy suppressed
        policy.Reset(false);
        Check(policy.Evaluate("connect", true, true, true, true, true, "speaker", false, t0.AddSeconds(70), out missing) == null,
            "HeadsetAutoSwitch suppressed when sameEndpoint");
        policy.Reset(false);
        Check(policy.Evaluate("connect", true, true, true, true, false, "speaker", true, t0.AddSeconds(80), out missing) == null,
            "HeadsetAutoSwitch suppressed when user audio switch busy");

        // #3061: Always-present 2.4G dongle audio endpoint must not pin baseline to connected while reader reports headset disconnected
        var alwaysOnAudio = new AudioReading { HeadsetAvailable = true, HeadsetId = "zg4-ep", SpeakerAvailable = true, SpeakerId = "k20-ep", ActiveOutput = "speaker" };
        var zg4DisconnectedHealth = new[] {
            new ReaderHealth { Provider = "zhuaudio", State = "unavailable", ErrorCode = "ZG4 headset disconnected", DeviceCount = 1 }
        };
        Check(!TrayContext.IsTrackedHeadsetConnected(null, t0, new WirelessDevice[0], zg4DisconnectedHealth, alwaysOnAudio),
            "#3061 disconnected wireless headset receiver health overrides always-present audio endpoint");
        var zg4Policy = new HeadsetAutoSwitchPolicy();
        Check(zg4Policy.Evaluate("connect_and_restore", false, true, true, true, false, "speaker", false, t0.AddSeconds(200), out missing) == null,
            "#3061 startup baseline remains disconnected");
        var zg4Online = new[] {
            new WirelessDevice { Id = "zg4", Name = "ZhuAudio ZG4", Kind = "headset", Online = true, Fresh = true, ConnectionState = "connected" }
        };
        Check(TrayContext.IsTrackedHeadsetConnected(null, t0.AddSeconds(205), zg4Online, new ReaderHealth[0], alwaysOnAudio),
            "#3061 online ZG4 headset reports connected");
        Check(zg4Policy.Evaluate("connect_and_restore", true, true, true, true, false, "speaker", false, t0.AddSeconds(205), out missing) == "headset",
            "#3061 ZG4 power-on triggers auto switch to headset");
        var zg4Offline = new[] {
            new WirelessDevice { Id = "zg4", Name = "ZhuAudio ZG4", Kind = "headset", Online = false, Fresh = false, ConnectionState = "unconfirmed" }
        };
        Check(!TrayContext.IsTrackedHeadsetConnected(null, t0.AddSeconds(210), zg4Offline, zg4DisconnectedHealth, alwaysOnAudio),
            "#3061 ZG4 power-off reports disconnected");
        Check(zg4Policy.Evaluate("connect_and_restore", false, true, true, true, false, "headset", false, t0.AddSeconds(210), out missing) == "speaker",
            "#3061 ZG4 power-off restores speaker output");
        Check(TrayContext.IsTrackedHeadsetConnected(null, t0.AddSeconds(215), new WirelessDevice[0], new ReaderHealth[0], alwaysOnAudio),
            "#3061 falls back to Audio.HeadsetAvailable when no wireless headset or receiver health is tracked");

        // #4241: offline 2.4G headset receiver reports deviceCount=0; the always-present dongle endpoint must not win.
        var offlineNoCard = new[] { new ReaderHealth { Provider = "zhuaudio", State = "unavailable", Reason = "no_measurement", DeviceCount = 0 } };
        Check(!TrayContext.IsTrackedHeadsetConnected(null, t0, new WirelessDevice[0], offlineNoCard, alwaysOnAudio),
            "#4241 offline wireless headset receiver with deviceCount=0 is not reported connected");
        var okNoCard = new[] { new ReaderHealth { Provider = "zhuaudio", State = "no_devices", DeviceCount = 0 } };
        Check(TrayContext.IsTrackedHeadsetConnected(null, t0, new WirelessDevice[0], okNoCard, alwaysOnAudio),
            "#4241 no receiver at all still falls back to the audio endpoint");
        foreach (string prov in new[] { "families", "logitech", "razer", "vgn_zhou", "steelseries", "corsair", "driver_queries", "astro", "hyperx_cloud3s", "mchose_v9pro2", "logitech_centurion", "airpods_ble" })
            Check(TrayContext.WirelessHeadsetProviders.Contains(prov), "#4241/#4701 wireless headset providers include " + prov);
        var dailingOffline = new[] { new ReaderHealth { Provider = "driver_queries", PhysicalId = "rx-dailing", State = "unavailable", ErrorCode = "Headset: no valid battery response", DeviceCount = 0 } };
        Check(!TrayContext.IsTrackedHeadsetConnected(null, t0, new WirelessDevice[0], dailingOffline, alwaysOnAudio, new HashSet<string>()),
            "#4701 driver_queries headset-tagged offline diagnostic overrides always-present audio endpoint");
        var dailingMouseOffline = new[] { new ReaderHealth { Provider = "driver_queries", PhysicalId = "rx-mouse", State = "unavailable", ErrorCode = "No valid battery response", DeviceCount = 0 } };
        Check(TrayContext.IsTrackedHeadsetConnected(null, t0, new WirelessDevice[0], dailingMouseOffline, alwaysOnAudio, new HashSet<string>()),
            "#4701 driver_queries mouse offline diagnostic does not hide a USB headset");
        Check(!TrayContext.IsTrackedHeadsetConnected(null, t0, new WirelessDevice[0], dailingMouseOffline, alwaysOnAudio, new HashSet<string> { "rx-mouse" }),
            "#4701 driver_queries cached headset physicalId reports headset offline");
        var mixedOffline = new[] { new ReaderHealth { Provider = "logitech", PhysicalId = "rx-g", State = "unavailable", DeviceCount = 0 } };
        Check(TrayContext.IsTrackedHeadsetConnected(null, t0, new WirelessDevice[0], mixedOffline, alwaysOnAudio, new HashSet<string>()),
            "#4241 mixed-kind receiver never seen with a headset does not hide a USB headset");
        Check(!TrayContext.IsTrackedHeadsetConnected(null, t0, new WirelessDevice[0], mixedOffline, alwaysOnAudio, new HashSet<string> { "rx-g" }),
            "#4241 mixed-kind receiver known to carry a headset reports it offline");
        // #4241: a rising edge postponed by userBusy / cooldown is kept, not swallowed.
        var edge = new HeadsetAutoSwitchPolicy();
        edge.Evaluate("connect", false, true, true, true, false, "speaker", false, t0, out missing);
        Check(edge.Evaluate("connect", true, true, true, true, false, "speaker", true, t0.AddSeconds(1), out missing) == null,
            "#4241 connect edge postponed while the user switch is busy");
        Check(edge.Evaluate("connect", true, true, true, true, false, "speaker", false, t0.AddSeconds(2), out missing) == "headset",
            "#4241 postponed connect edge fires once the user switch finishes");
        edge.RecordSwitch(t0.AddSeconds(10));
        edge.Evaluate("connect", false, true, true, true, false, "headset", false, t0.AddSeconds(10), out missing);
        Check(edge.Evaluate("connect", true, true, true, true, false, "speaker", false, t0.AddSeconds(11), out missing) == null,
            "#4241 reconnect inside cooldown is postponed");
        Check(edge.Evaluate("connect", true, true, true, true, false, "speaker", false, t0.AddSeconds(14), out missing) == "headset",
            "#4241 reconnect inside cooldown still switches after the cooldown");
        Check(edge.Evaluate("connect", true, true, true, true, false, "speaker", false, t0.AddSeconds(20), out missing) == null,
            "#4241 a consumed edge never repeats");
        // Opt-in boot-time switch to an already connected wireless headset.
        var boot = new HeadsetAutoSwitchPolicy { SwitchConnectedAtStartup = true };
        Check(boot.Evaluate("connect", true, true, true, true, false, "speaker", false, t0, out missing) == "headset",
            "#4241 opt-in startup switch to an already connected headset");
        var bootOff = new HeadsetAutoSwitchPolicy { SwitchConnectedAtStartup = true };
        Check(bootOff.Evaluate("off", true, true, true, true, false, "speaker", false, t0, out missing) == null,
            "#4241 startup switch never fires while auto-switch is off");

        // 2. Hex color normalization & custom blended plate (including HighContrast safety)
        Check(BackdropColorSampler.NormalizeHexColor(" #38bdf8 ") == "#38BDF8", "NormalizeHexColor trims & uppercases");
        Check(BackdropColorSampler.NormalizeHexColor("1e293b") == "#1E293B", "NormalizeHexColor accepts bare 6 hex");
        Check(BackdropColorSampler.NormalizeHexColor("#12345") == null, "NormalizeHexColor rejects 5-char hex");
        Check(BackdropColorSampler.NormalizeHexColor("#GGGGGG") == null, "NormalizeHexColor rejects non-hex");
        Check(BackdropColorSampler.NormalizeHexColor("") == null, "NormalizeHexColor rejects empty");
        Color parsedColor;
        Check(BackdropColorSampler.TryParseHexColor("#1E293B", out parsedColor) && parsedColor.R == 0x1E && parsedColor.G == 0x29 && parsedColor.B == 0x3B,
            "TryParseHexColor parses RGB accurately");

        var lightBackdrop = BackdropColorSampler.FromSolidColor(Color.FromArgb(245, 246, 248));
        var darkCustomPlate = BackdropColorSampler.ComputeBlendedPlate(lightBackdrop, "card", 100, false, "#1E293B");
        Check(darkCustomPlate.PlateFill.R == 0x1E && darkCustomPlate.PlateFill.G == 0x29 && darkCustomPlate.PlateFill.B == 0x3B && !darkCustomPlate.DarkInk,
            "Custom dark card bg uses exact RGB and auto-switches to light ink");
        var autoCustomPlate = BackdropColorSampler.ComputeBlendedPlate(lightBackdrop, "auto_blend", 100, false, "#1E293B");
        Check(autoCustomPlate.PlateFill.R == 0x1E && autoCustomPlate.PlateFill.A == 184 && !autoCustomPlate.DarkInk,
            "Custom auto_blend bg uses translucent custom tint and contrasting ink");
        var transCustomPlate = BackdropColorSampler.ComputeBlendedPlate(lightBackdrop, "transparent", 100, false, "#1E293B");
        Check(transCustomPlate.PlateFill.A == 0, "Transparent mode keeps transparent plate even with saved customBg");
        var hcCustomPlate = BackdropColorSampler.ComputeBlendedPlate(lightBackdrop, "card", 100, true, "#1E293B");
        Check(hcCustomPlate.PlateFill == SystemColors.Window, "HighContrast ignores custom bg color");

        // 3. DeviceSettings round-trip & legacy JSON defaults
        string cfgPath = Path.Combine(workDir, "headset-autoswitch-colors.json");
        var pref = new AudioBindings();
        pref.AutoSwitchHeadsetAudio = "connect_and_restore";
        pref.DesktopWidget.CustomBackgroundColor = "1e293b";
        pref.DesktopWidget.CustomTextColor = "#38bdf8";
        pref.TaskbarOverlay.CustomBackgroundColor = "#0f172a";
        pref.TaskbarOverlay.CustomTextColor = "f8fafc";
        DeviceSettings.SaveBindings(cfgPath, pref);
        var loaded = DeviceSettings.LoadBindings(cfgPath);
        Check(loaded.AutoSwitchHeadsetAudio == "connect_and_restore", "AutoSwitchHeadsetAudio round-trip");
        Check(loaded.DesktopWidget.CustomBackgroundColor == "#1E293B" && loaded.DesktopWidget.CustomTextColor == "#38BDF8",
            "DesktopWidget custom colors normalize & round-trip");
        Check(loaded.TaskbarOverlay.CustomBackgroundColor == "#0F172A" && loaded.TaskbarOverlay.CustomTextColor == "#F8FAFC",
            "TaskbarOverlay custom colors normalize & round-trip");
        var cloned = loaded.Clone();
        Check(cloned.AutoSwitchHeadsetAudio == "connect_and_restore"
            && cloned.DesktopWidget.CustomBackgroundColor == "#1E293B"
            && cloned.DesktopWidget.CustomTextColor == "#38BDF8"
            && cloned.TaskbarOverlay.CustomBackgroundColor == "#0F172A"
            && cloned.TaskbarOverlay.CustomTextColor == "#F8FAFC",
            "AudioBindings.Clone preserves AutoSwitchHeadsetAudio and custom colors");
        policy.Reset(false);
        policy.RecordSwitch(t0.AddSeconds(100));
        Check(policy.Evaluate("connect", true, true, true, true, false, "speaker", false, t0.AddSeconds(101), out missing) == null,
            "RecordSwitch enforces 3s cooldown after deferred switch");

        string legacyPath = Path.Combine(workDir, "headset-autoswitch-legacy.json");
        File.WriteAllText(legacyPath, "{\"SchemaVersion\":1,\"Theme\":\"dark\",\"DesktopWidget\":{\"Enabled\":true},\"TaskbarOverlay\":{\"Enabled\":true}}", new UTF8Encoding(false));
        var legacy = DeviceSettings.LoadBindings(legacyPath);
        Check(legacy.AutoSwitchHeadsetAudio == "off", "Legacy JSON defaults AutoSwitchHeadsetAudio to off");
        Check(legacy.DesktopWidget.CustomBackgroundColor == null && legacy.DesktopWidget.CustomTextColor == null,
            "Legacy JSON defaults DesktopWidget custom colors to null");
        Check(legacy.TaskbarOverlay.CustomBackgroundColor == null && legacy.TaskbarOverlay.CustomTextColor == null,
            "Legacy JSON defaults TaskbarOverlay custom colors to null");

        // 4. Render smoke for custom colors in TaskbarOverlay (horizontal/vertical), DesktopWidget, and PlacementPreview
        var items = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Name = "ATK A9", Kind = "mouse", Percent = 82, Fresh = true, Charging = false },
            new TaskbarOverlayRenderer.Item { Id = "h1", Name = "Cloud III", Kind = "headset", Percent = 64, Fresh = false, Charging = false }
        };
        var anim = new MicroAnimationController();
        var palDark = ThemePalette.Current(true);
        using (var bmp = new Bitmap(260, 140))
        using (var g = Graphics.FromImage(bmp)) {
            anim.ResetImmediate(items, "native", true);
            anim.PaintHorizontalTaskbarPill(g, new RectangleF(4, 4, 210, 28), "native", "neutral", true, lightBackdrop, "card", 100, 1000.0, 0f, 0f, "#1E293B", "#38BDF8");
            TaskbarOverlayRenderer.Paint(g, new SizeF(48, 100), items, true, palDark, true, true, lightBackdrop, "card", 100, "neutral", "#1E293B", "#38BDF8");
            TaskbarOverlayRenderer.Paint(g, new SizeF(160, 28), items, true, palDark, true, false, lightBackdrop, "auto_blend", 100, "neutral", "#1E293B", "#38BDF8");
            var dwEntries = new List<DesktopWidgetEntry> {
                new DesktopWidgetEntry { Id = "m1", Name = "ATK A9", Kind = "mouse", Percent = 82, Fresh = true, Charging = false }
            };
            DesktopWidgetRenderer.Paint(g, new SizeF(180, 44), dwEntries, palDark, true, loaded.DesktopWidget, false, false, false, null, DesktopWidgetExpandedHit.Empty, false, lightBackdrop, "neutral");
            DesktopWidgetRenderer.Paint(g, new SizeF(240, 120), dwEntries, palDark, true, loaded.DesktopWidget, true, false, false, null, DesktopWidgetExpandedHit.Empty, false, lightBackdrop, "neutral");
        }
        using (var preview = new ControlCenterPlacementPreview(palDark, true, 1f)) {
            preview.Size = new Size(600, 152);
            using (var bmp = new Bitmap(600, 152)) {
                preview.UpdateLiveState(palDark, true, 1, loaded);
                preview.DrawToBitmap(bmp, new Rectangle(0, 0, 600, 152));
                preview.UpdateLiveState(palDark, true, 2, loaded);
                preview.DrawToBitmap(bmp, new Rectangle(0, 0, 600, 152));
            }
        }

        // 5. ControlCenter UI exposes AudioAutoSwitchHeadsetSegments & custom color buttons on Placement Tab 1 & Tab 2
        string uiPath = Path.Combine(workDir, "headset-colors-cc.json");
        var uiPref = new AudioBindings { ThemeStyle = "graphite", Theme = "dark", ReducedMotion = true, RememberReadings = false };
        DeviceSettings.UseTransientConfiguration(uiPref);
        using (var ctx = new TrayContext(false,
            delegate(bool battery) { return new MouseSnapshot(); },
            delegate(int stage) { return null; },
            null,
            delegate { return new AudioReading { TimestampUtc = DateTime.UtcNow, ActiveOutput = "speaker", Devices = new AudioDeviceChoice[0] }; },
            false, null, null, null,
            delegate { return false; },
            null, null, null, null,
            delegate(AudioBindings s) {
                DeviceSettings.SaveBindings(uiPath, s);
                DeviceSettings.UseTransientConfiguration(s);
            })) {
            ctx.ShowControlCenter(ControlCenterPage.Settings);
            var form = ctx.ActiveControlCenter;
            Application.DoEvents();
            try {
                Check(FindByName(form, "AudioAutoSwitchHeadsetSegments") != null, "Settings page exposes AudioAutoSwitchHeadsetSegments");
                ctx.ShowControlCenter(ControlCenterPage.Placement);
                Application.DoEvents();
                form.SelectPlacementCard(1);
                Application.DoEvents();
                Check(FindByName(form, "WidgetCustomBgColorButton") != null && FindByName(form, "WidgetCustomTextColorButton") != null && FindByName(form, "WidgetCustomResetColorButton") != null,
                    "#1615 Placement Tab 1 exposes Widget custom color controls");
                form.SelectPlacementCard(2);
                Application.DoEvents();
                Check(FindByName(form, "TaskbarCustomBgColorButton") != null && FindByName(form, "TaskbarCustomTextColorButton") != null && FindByName(form, "TaskbarCustomResetColorButton") != null,
                    "#1615 Placement Tab 2 exposes Taskbar custom color controls");
            } finally {
                if (form != null && !form.IsDisposed) form.Close();
                Application.DoEvents();
            }
        }

        Console.WriteLine("PASS HeadsetAutoSwitchPolicy + #1615 custom colors (normalize, blend, persist, render, ControlCenter UI)");
    }

    static void TestDec05TriageFixes(string workDir) {
        // 1. #1742/#1830: VendorStepAsideHelper parses M HUB / AULA / family step-aside health & matches unadapted MCHOSE devices
        var health = new[] {
            new ReaderHealth { Provider = "mchose", State = "unavailable", ErrorCode = "M HUB running; stepping aside" },
            new ReaderHealth { Provider = "aula_sc360se", State = "unavailable", ErrorCode = "AULA SC360SE official driver running; stepping aside" },
            new ReaderHealth { Provider = "families", State = "unavailable", ErrorCode = "demo_fam: vendor software running; stepping aside" },
            new ReaderHealth { Provider = "razer", State = "unavailable", ErrorCode = "razer_device_timeout_04" }
        };
        var entries = VendorStepAsideHelper.Collect(health);
        Check(entries.Count == 3, "#1742/#1830 collects all 3 stepping-aside health entries and ignores timeout");
        Check(entries[0].AppName.Contains("M HUB"), "#1742/#1830 formats M HUB display name");
        Check(entries[1].AppName.Contains("狼蛛"), "#1742/#1830 formats AULA display name");
        Check(entries[2].FamilyId == "demo_fam", "#1742/#1830 extracts family id for vendor software step-aside");

        var a7u = new UnadaptedDevice { VendorId = 0x5253, ProductId = 0x1020, Product = "MCHOSE A7 Ultra" };
        var a5v2 = new UnadaptedDevice { VendorId = 0x3837, ProductId = 0x100C, Product = "MCHOSE A5 V2 Ultra" };
        var other = new UnadaptedDevice { VendorId = 0x048D, ProductId = 0xC101, Product = "ITE Device(8910)" };
        Check(VendorStepAsideHelper.MatchUnadapted(a7u, entries) != null, "#1742 matches 5253:1020 MCHOSE A7 Ultra to M HUB step-aside");
        Check(VendorStepAsideHelper.MatchUnadapted(a5v2, entries) != null, "#1830 matches 3837:100C MCHOSE A5 V2 Ultra to M HUB step-aside");
        Check(VendorStepAsideHelper.MatchUnadapted(other, entries) == null, "#1742/#1830 does not mislabel unrelated ITE device");

        // Control Center Devices page shows VendorStepAsideBanner and labels stepping-aside device accurately
        string ccPath = Path.Combine(workDir, "dec05-triage-cc.json");
        var ccPref = new AudioBindings { ThemeStyle = "graphite", Theme = "dark", DevicesOverviewLayout = "list", ReducedMotion = true, RememberReadings = false, OnboardingDismissed = true };
        DeviceSettings.UseTransientConfiguration(ccPref);
        using (var ctx = new TrayContext(false,
            delegate(bool battery) { return new MouseSnapshot(); },
            delegate(int stage) { return null; },
            null,
            delegate { return new AudioReading { TimestampUtc = DateTime.UtcNow, ActiveOutput = "speaker", Devices = new AudioDeviceChoice[0] }; },
            false, null, null, null,
            delegate { return false; },
            null, null, null, null,
            delegate(AudioBindings s) {
                DeviceSettings.SaveBindings(ccPath, s);
                DeviceSettings.UseTransientConfiguration(s);
            })) {
            ctx.NativeMousePresent = false;
            ctx.GenericReady = true;
            ctx.WirelessDevices = new WirelessDevice[0];
            ctx.GenericHealth = new[] { new ReaderHealth { Provider = "mchose", State = "unavailable", ErrorCode = "M HUB running; stepping aside" } };
            typeof(TrayContext).GetField("unadaptedDevices", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(ctx, new[] { a7u, other });

            Check(WirelessLayout.EmptyReason(ctx, false).Contains("官方驱动"), "#1742 EmptyReason explains vendor driver step-aside");

            ctx.ShowControlCenter(ControlCenterPage.Devices);
            var form = ctx.ActiveControlCenter;
            Application.DoEvents();
            try {
                Check(FindByName(form, "VendorStepAsideBanner") != null, "#1742/#1830 ControlCenter Devices page renders VendorStepAsideBanner");
                Check(FindByName(form, "VendorStepAsideRefreshButton") != null, "VendorStepAsideBanner exposes one-click VendorStepAsideRefreshButton");
                var devItems = form.BuildDeviceItems();
                var matchedA7 = devItems.Find(delegate(ControlCenterDeviceItem it) { return it.Unadapted == a7u; });
                var matchedOther = devItems.Find(delegate(ControlCenterDeviceItem it) { return it.Unadapted == other; });
                Check(matchedA7 != null && matchedA7.NoBatteryReason == "官方驱动避让" && matchedA7.StateText.Contains("M HUB"),
                    "#1742 unadapted MCHOSE A7 Ultra shows M HUB step-aside hint instead of 未适配");
                Check(matchedOther != null && matchedOther.NoBatteryReason == "读不到电量" && matchedOther.StateText.Contains("未适配"),
                    "#1742 unrelated device keeps standard unadapted text");
            } finally {
                if (form != null && !form.IsDisposed) form.Close();
                Application.DoEvents();
            }
        }

        // 2. #1816: Disconnected wireless headset keeps audio switcher card when Windows audio is still routed to it
        var mchoseHeadset = new WirelessDevice { Id = "mchose_hs", Name = "MCHOSE V9 Turbo+", Kind = "headset", Online = false, ConnectionState = "disconnected" };
        var epHeadset = new AudioDeviceChoice { Id = "ep-mchose", Name = "MCHOSE V9 Turbo+", InterfaceName = "MCHOSE V9 Turbo+", Flow = 0, FormFactor = 3 };
        var epSpeaker = new AudioDeviceChoice { Id = "ep-speaker", Name = "Realtek Speakers", InterfaceName = "Realtek Audio", Flow = 0, FormFactor = 1 };

        // Active output stuck on disconnected headset -> keep switcher card so user can switch back to speaker
        var audioStuckOnHeadset = new AudioReading {
            ActiveOutput = "headset",
            ConsoleOutputId = "ep-mchose",
            MultimediaOutputId = "ep-mchose",
            SpeakerAvailable = true,
            SpeakerId = "ep-speaker",
            SpeakerName = "Realtek Speakers",
            HeadsetAvailable = true,
            HeadsetId = "ep-mchose",
            HeadsetName = "MCHOSE V9 Turbo+",
            Devices = new[] { epSpeaker, epHeadset }
        };
        var prefAuto = new AudioBindings();
        var cardAuto = UiState.AudioCard(audioStuckOnHeadset, prefAuto, null, new[] { mchoseHeadset });
        Check(cardAuto != null && cardAuto.EndpointId == "ep-mchose" && cardAuto.Subtitle.Contains("已断开"),
            "#1816 auto-detected disconnected wireless headset keeps audio switcher card when still active output");

        var prefBound = new AudioBindings { HeadsetEndpointId = "ep-mchose" };
        var cardBound = UiState.AudioCard(audioStuckOnHeadset, prefBound, null, new[] { mchoseHeadset });
        Check(cardBound != null && cardBound.EndpointId == "ep-mchose" && cardBound.Subtitle.Contains("已断开"),
            "#1816 bound disconnected wireless headset keeps audio switcher card when still active output");

        // Already switched back to speaker -> suppress phantom disconnected headset card as before
        var audioOnSpeaker = new AudioReading {
            ActiveOutput = "speaker",
            ConsoleOutputId = "ep-speaker",
            MultimediaOutputId = "ep-speaker",
            SpeakerAvailable = true,
            SpeakerId = "ep-speaker",
            HeadsetAvailable = true,
            HeadsetId = "ep-mchose",
            Devices = new[] { epSpeaker, epHeadset }
        };
        Check(UiState.AudioCard(audioOnSpeaker, prefAuto, null, new[] { mchoseHeadset }) == null,
            "#1816 disconnected wireless headset stays hidden once output is already on speaker");

        Console.WriteLine("PASS 12-05 triage UI fixes (#1742/#1830 step-aside hint, #1816 disconnected headset audio switcher)");
    }

    [STAThread]
    static int Main(string[] args) {
        Application.EnableVisualStyles();
        string workDir = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "myfinder-b11-tests");
        Directory.CreateDirectory(workDir);
        try {
            TestBackdropSamplerMathAndModes();
            TestMicroAnimationPhysicsAndMatrixRender();
            TestSpringPhysicsAndZeroIdleDriver();
            TestDeviceSettingsRoundTripAndLegacyDefaults(workDir);
            TestPlacementPreviewAndCGradeHook(workDir);
            TestLocalApiVisualPrefsAndMicroEventSse(workDir);
            TestV142TriageFixes(workDir);
            TestHeadsetAutoSwitchAndCustomColors(workDir);
            TestDec05TriageFixes(workDir);
            TestBackdropClockRollbackResilience();
            TestMicroAnimationSafetyGuards();
            TestTaskbarOverlayMultiMonitorAndRecoveryGuards();
            TestShowcaseTrayLayoutsLucideIconsAndZeroIdleMotion();
            ShowcaseAmbientGlowAndFinishBoundsRegression();
            TestPopupDeviceVisualModeScopeRegression(workDir);
            TestPartialScrollClipTextRegression();
            TestBackdropOcclusionAndPolarityGuard4683();
        } catch (Exception ex) {
            failures++;
            Console.WriteLine("UNHANDLED EXCEPTION: " + ex);
        }
        Console.WriteLine(checks + " checks, " + failures + " failed");
        return failures == 0 ? 0 : 1;
    }

    static void TestBackdropClockRollbackResilience() {
        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var debouncer = new BackdropSampleDebouncer(300);
        debouncer.Request(t0);
        // Simulate system clock rolling backwards by 1 hour: debouncer must re-anchor and fire after 300ms instead of stalling for 1 hour.
        var rolledBack = t0.AddHours(-1);
        Check(!debouncer.TryConsume(rolledBack) && debouncer.Pending, "debouncer re-anchors on backward clock jump without consuming prematurely");
        Check(!debouncer.TryConsume(rolledBack.AddMilliseconds(200)) && debouncer.Pending, "debouncer respects 300ms window from re-anchored time");
        Check(debouncer.TryConsume(rolledBack.AddMilliseconds(300)) && !debouncer.Pending, "debouncer fires after 300ms even after backward clock jump");

        // Taskbar sample cache must ignore samples stamped in the future relative to a rolled-back clock.
        var lightSample = BackdropColorSampler.FromSolidColor(Color.FromArgb(245, 246, 248));
        try {
            BackdropColorSampler.PublishTaskbarSample(lightSample, t0);
            Check(!BackdropColorSampler.ResolveTaskbarDarkForTray(true, t0.AddMinutes(5)), "fresh light taskbar cache overrides dark fallback within 10 minutes");
            // When clock jumps backwards before the cache timestamp, cache must not be treated as fresh.
            var fallbackExpected = BackdropColorSampler.ReadSystemBackdropFallback(true);
            bool expectedDark = fallbackExpected.AccentColorized ? fallbackExpected.IsDarkBackdrop : true;
            Check(BackdropColorSampler.ResolveTaskbarDarkForTray(true, t0.AddMinutes(-2)) == expectedDark, "negative cache age falls back instead of pinning future-stamped sample");
        } finally {
            BackdropColorSampler.InvalidateTaskbarCache();
        }
        Console.WriteLine("PASS backdrop debouncer and taskbar cache clock-rollback resilience");
    }

    static void TestMicroAnimationSafetyGuards() {
        Check(MicroAnimationEngine.Clamp01(float.NaN) == 0f, "Clamp01 maps NaN to 0");
        Check(MicroAnimationEngine.Clamp01(float.NegativeInfinity) == 0f, "Clamp01 maps -Inf to 0");
        Check(MicroAnimationEngine.Clamp01(float.PositiveInfinity) == 1f, "Clamp01 maps +Inf to 1");
        Check(MicroAnimationEngine.SmoothWave01(double.NaN) == 0f && MicroAnimationEngine.SmoothWave01(double.PositiveInfinity) == 0f, "SmoothWave01 handles non-finite radians");

        string emojiBoundary = "123456789😀XYZ";
        string shortened = MicroAnimationEngine.ShortenName(emojiBoundary);
        Check(shortened.EndsWith("…", StringComparison.Ordinal), "ShortenName adds ellipsis for long names");
        for (int i = 0; i < shortened.Length; i++) {
            if (Char.IsHighSurrogate(shortened[i])) {
                Check(i + 1 < shortened.Length && Char.IsLowSurrogate(shortened[++i]), "ShortenName never splits UTF-16 surrogate pairs");
            }
        }

        // GDI draw helpers must reject null Graphics, non-finite inputs, and non-positive font sizes safely
        using (var bmp = new Bitmap(64, 32))
        using (var g = Graphics.FromImage(bmp)) {
            MicroAnimationEngine.DrawPrecisionSurface(null, 0, 0, 20, 20, 4, Color.White, Color.Gray, Color.White, true);
            MicroAnimationEngine.DrawPrecisionSurface(g, float.NaN, 0, 20, 20, float.NaN, Color.White, Color.Gray, Color.White, true);
            MicroAnimationEngine.DrawFlatBolt(g, float.NaN, 10, float.PositiveInfinity, Color.White, float.NaN);
            MicroAnimationEngine.DrawFlatCheck(g, 10, 10, float.NaN, Color.Green, Color.White, float.NaN, 1f);
            Check(MicroAnimationEngine.DrawTagPill(g, float.NaN, 10, "NEW", Color.Blue, Color.White) == 0f, "DrawTagPill rejects NaN coords");
            MicroAnimationEngine.DrawFlatBarWithMotes(g, 0, 0, 40, 4, float.NaN, Color.Green, Color.Gray, true, double.NaN, float.NaN);
            MicroAnimationEngine.DrawPrecisionTicks(g, 0, 0, 40, 4, float.NaN, 7, Color.Green, Color.Gray, true, -500.0, float.NaN);
            MicroAnimationEngine.DrawPrecisionRing(g, 16, 16, 8, float.NaN, Color.Green, Color.Gray, true, double.NegativeInfinity, float.NaN);
            MicroAnimationEngine.DrawMonospaceLabel(g, "80%", new RectangleF(0, 0, 40, 16), 0f, true, Color.White, StringAlignment.Center);
            MicroAnimationEngine.DrawMonospaceLabel(g, "80%", new RectangleF(0, 0, 40, 16), float.NaN, true, Color.White, StringAlignment.Center);
            MicroAnimationEngine.DrawMonospaceLabel(g, "80%", new RectangleF(0, 0, 40, 16), float.PositiveInfinity, true, Color.White, StringAlignment.Center);
        }

        // Step NaN/clock rollback recovery
        var ctrl = new MicroAnimationController();
        var item = new TaskbarOverlayRenderer.Item { Id = "mouse-1", Name = "ATK Mouse", Kind = "mouse", Percent = 80, Fresh = true, Charging = false };
        ctrl.SyncItems(new[] { item }, "native", true, true, 10000.0);
        ctrl.TriggerEvent(MicroAnimEventType.Charge, "mouse-1", 10000.0);
        Check(ctrl.ActiveEvent == MicroAnimEventType.Charge, "TriggerEvent activates spotlight");
        float spotP, evT;
        ctrl.Step(float.NaN, 10500.0, "native", true, out spotP, out evT);
        Check(!Single.IsNaN(ctrl.CurrentPillWidth) && !Single.IsNaN(spotP) && !Single.IsNaN(evT), "Step survives NaN dtSeconds without poisoning state");
        ctrl.Step(0.016f, 5000.0, "native", true, out spotP, out evT);
        Check(ctrl.ActiveEvent == MicroAnimEventType.None && ctrl.ActiveTargetId == null, "Step expires active spotlight on backward clock rollback instead of locking IsAnimating forever");

        // Disconnecting spotlight target clears ActiveEvent/ActiveTargetId upon slot removal (no blank pill desync)
        ctrl.TriggerEvent(MicroAnimEventType.Charge, "mouse-1", 20000.0);
        ctrl.SyncItems(new TaskbarOverlayRenderer.Item[0], "native", true, true, 20016.0);
        double t = 20016.0;
        for (int i = 0; i < 60 && ctrl.Slots.Count > 0; i++) {
            t += 16.0;
            ctrl.Step(0.016f, t, "native", true, out spotP, out evT);
        }
        Check(ctrl.Slots.Count == 0 && ctrl.ActiveEvent == MicroAnimEventType.None && ctrl.ActiveTargetId == null,
            "removing disconnected spotlight target clears ActiveEvent and ActiveTargetId");

        // Null slot + PaintHorizontalTaskbarPill null/zero/NaN bounds safety
        ctrl.Slots.Add(null);
        var unused = ctrl.IsAnimating;
        var sample = BackdropColorSampler.FromSolidColor(Color.FromArgb(24, 26, 30));
        ctrl.PaintHorizontalTaskbarPill(null, new RectangleF(0, 0, 120, 28), "native", "neutral", true, sample, "solid", 100, 1000.0, 0f, 0f);
        using (var bmp = new Bitmap(120, 28))
        using (var g = Graphics.FromImage(bmp)) {
            ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(0, 0, 0, 28), "native", "neutral", true, sample, "solid", 100, 1000.0, 0f, 0f);
            ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(float.NaN, 0, 120, 28), "native", "neutral", true, sample, "solid", 100, double.NaN, float.NaN, float.NaN);
            ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(0, 0, 120, 28), "native", "neutral", true, sample, "solid", 100, 1000.0, float.NaN, float.NaN);
        }
        ctrl.Step(0.016f, 22000.0, "native", true, out spotP, out evT);
        Check(ctrl.Slots.Count == 0, "Step cleans up null slot entries safely");
        Console.WriteLine("PASS micro animation engine NaN, clock rollback, surrogate, and disconnect desync guards");
    }

    static void TestTaskbarOverlayMultiMonitorAndRecoveryGuards() {
        // 1. FindTaskbarWindow returns IntPtr.Zero for non-primary monitor without a secondary taskbar instead of falling back to Shell_TrayWnd
        bool isSec;
        IntPtr missingSecondary = TaskbarEnvironmentProbe.FindTaskbarWindow(@"\\.\DISPLAY_NONEXISTENT_999", out isSec);
        Check(missingSecondary == IntPtr.Zero && !isSec,
            "FindTaskbarWindow does not bind missing non-primary monitor onto primary Shell_TrayWnd");

        // 2. PrimaryTargetMatches compares normalized monitor keys case-insensitively and handles null/empty
        Check(TaskbarBatteryOverlayController.PrimaryTargetMatches(null, ""), "PrimaryTargetMatches treats null and empty as equal");
        Check(TaskbarBatteryOverlayController.PrimaryTargetMatches(@"\\.\DISPLAY1", @"\\.\display1"), "PrimaryTargetMatches ignores case");
        Check(!TaskbarBatteryOverlayController.PrimaryTargetMatches(@"\\.\DISPLAY1", @"\\.\DISPLAY2"), "PrimaryTargetMatches detects switched primary target");
        Check(!TaskbarBatteryOverlayController.PrimaryTargetMatches(@"\\.\DISPLAY2", null), "PrimaryTargetMatches detects unpinning back to dynamic primary");

        // 3. EvaluateWithCrowdFallback (!autoCrowdFallback) forwards desiredStyle ("matrix"/"ring") into EvaluateFittingItems sizing
        var items = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Name = "ATK Mouse", Kind = "mouse", Percent = 78, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "k1", Name = "Keyboard", Kind = "keyboard", Percent = 52, Fresh = true }
        };
        var snap = new TaskbarEnvironmentSnapshot {
            HasTaskbarWindow = true,
            TaskbarVisible = true,
            TaskbarEdge = 3,
            TaskbarRect = new Rectangle(0, 1032, 1920, 48),
            PrimaryMonitorBounds = new Rectangle(0, 0, 1920, 1080),
            TrayNotifyRect = new Rectangle(1680, 1032, 240, 48),
            OccupiedRects = new List<Rectangle>()
        };
        List<TaskbarOverlayRenderer.Item> fittedNative, fittedMatrix;
        Size logNative, physNative, logMatrix, physMatrix;
        string effLayout, effStyle;
        TaskbarCrowdTier tier;
        TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(
            snap, items, true, false, 48f, 1f, 0, "standard", "native", false, TaskbarCrowdTier.Normal,
            out fittedNative, out logNative, out physNative, out effLayout, out effStyle, out tier);
        TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(
            snap, items, true, false, 48f, 1f, 0, "standard", "matrix", false, TaskbarCrowdTier.Normal,
            out fittedMatrix, out logMatrix, out physMatrix, out effLayout, out effStyle, out tier);
        Size expectedMatrix = TaskbarOverlayRenderer.ComputeLogicalSize(items, true, false, 48f, "standard", "matrix");
        Check(logMatrix.Width == expectedMatrix.Width && logMatrix.Height == expectedMatrix.Height,
            "EvaluateWithCrowdFallback (!autoCrowdFallback) passes matrix style width into EvaluateFittingItems");

        // 4. Secondary recovery policies persist per monitor across rebuilds (preventing unbounded recreate loops) and CloseForm clears primaryRecreatePending
        var prevBindings = DeviceSettings.Current;
        try {
            var pref = new AudioBindings { Theme = "dark", ReducedMotion = true, RememberReadings = false };
            pref.TaskbarOverlay.Enabled = false;
            DeviceSettings.UseTransientConfiguration(pref);
            using (var ctrl = new TaskbarBatteryOverlayController(null, delegate { return snap; })) {
                var p1 = ctrl.GetSecondaryPolicy(@"\\.\DISPLAY2");
                var p2 = ctrl.GetSecondaryPolicy(@"\\.\display2");
                Check(ReferenceEquals(p1, p2), "GetSecondaryPolicy reuses the same policy instance per monitor");
                var p3 = ctrl.GetSecondaryPolicy(@"\\.\DISPLAY3");
                Check(!ReferenceEquals(p1, p3), "GetSecondaryPolicy isolates recovery budgets across secondary monitors");
                // Exhausting p1 budget stops recreating after DefaultMaxRecreates instead of looping infinitely
                int recreates = 0;
                for (int i = 0; i < 10; i++) {
                    var action = p1.ObserveCommitResult(false, 87);
                    if (action == TaskbarOverlayRecoveryAction.RecreateHandle) recreates++;
                }
                Check(recreates == TaskbarOverlayRecoveryPolicy.DefaultMaxRecreates,
                    "per-monitor secondary policy caps automatic recreates at DefaultMaxRecreates");

                // Simulate [A, B, C] without creating handles or starting the screen watchers.
                var secondaryField = typeof(TaskbarBatteryOverlayController).GetField("secondaryForms",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var secondaries = (List<TaskbarBatteryOverlayForm>)secondaryField.GetValue(ctrl);
                var targets = new List<string> { "A", "B", "C" };
                var first = new TaskbarBatteryOverlayForm(null, delegate { return snap; }, targetMonitorDeviceName: "b");
                secondaries.Add(first);
                var other = new TaskbarBatteryOverlayForm(null, delegate { return snap; }, targetMonitorDeviceName: "C");
                secondaries.Add(other);
                Check(ctrl.RebuildSingleSecondaryForm(first, new List<string> { "A", "C", "B" }) == null && !first.IsDisposed,
                    "A reordered monitor list invalidates the queued replacement");
                var replacement = ctrl.RebuildSingleSecondaryForm(first, targets);
                Check(replacement != null && first.IsDisposed && secondaries.Count == 2 &&
                    ReferenceEquals(secondaries[0], replacement) && ReferenceEquals(secondaries[1], other) && !other.IsDisposed,
                    "Replacing B leaves C and the secondary order intact");
                Check(ctrl.RebuildSingleSecondaryForm(first, targets) == null && ReferenceEquals(secondaries[0], replacement),
                    "A second callback from the original window cannot replace its successor");

                var pendingField = typeof(TaskbarBatteryOverlayController).GetField("primaryRecreatePending", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var closeMethod = typeof(TaskbarBatteryOverlayController).GetMethod("CloseForm", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                pendingField.SetValue(ctrl, true);
                closeMethod.Invoke(ctrl, null);
                Check(!(bool)pendingField.GetValue(ctrl), "CloseForm resets primaryRecreatePending so automatic recovery is never permanently stuck");
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prevBindings);
        }

        Console.WriteLine("PASS taskbar overlay multi-monitor placement, per-monitor recovery budget, style sizing, and pending-flag guards");
    }

    static void TestShowcaseTrayLayoutsLucideIconsAndZeroIdleMotion() {
        var prev = DeviceSettings.Current.Clone();
        try {
            // 1. Lucide vector icon draw smoke check
            string[] icons = { "eye", "eye-off", "plus", "grip", "star", "sparkles", "crown", "coffee", "heart", "check-circle", "alert-circle", "info-circle", "mic", "mic-off", "speaker" };
            using (var bmp = new Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp)) {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                for (int i = 0; i < icons.Length; i++) {
                    g.Clear(Color.Transparent);
                    CompactRenderer.DrawSymbol(g, icons[i], new RectangleF(8f, 8f, 24f, 24f), Color.White);
                }
            }
            Check(true, "all Lucide eye/badge/toast icons render cleanly without throwing");

            // 2. WirelessLayout.Build includes tray-synced audio AND non-audio showcase cards (#3710)
            var pref = new AudioBindings { Theme = "dark", ReducedMotion = true, RememberReadings = false, PanelLayout = "ring" };
            pref.ShowcaseDevices = new List<ShowcaseDeviceEntry> {
                new ShowcaseDeviceEntry { Id = "showcase:custom:HIDE001", Name = "Hidden Wall", Kind = "keyboard", AudioRole = "none", ShowInTrayPanel = false },
                new ShowcaseDeviceEntry { Id = "showcase:custom:DISP001", Name = "Custom Board", Kind = "keyboard", AudioRole = "none", ShowInTrayPanel = true, ActionType = "photo", BadgeTag = "磁轴 8K", SpecsText = "磁玉轴", AcquiredDate = "2026-11-01", AmbientStyle = "gold" },
                new ShowcaseDeviceEntry { Id = "showcase:audio:SYNC001", Name = "Studio Mic", Kind = "mic", AudioRole = "input", InputEndpointId = "ep-mic-1", ShowInTrayPanel = true, Hidden = false },
                new ShowcaseDeviceEntry { Id = "showcase:audio:OFF001", Name = "Not Synced Out", Kind = "speaker", AudioRole = "output", OutputEndpointId = "ep-out-1", ShowInTrayPanel = false, Hidden = false },
                new ShowcaseDeviceEntry { Id = "showcase:audio:HID001", Name = "Hidden Mic", Kind = "mic", AudioRole = "input", InputEndpointId = "ep-mic-2", ShowInTrayPanel = true, Hidden = true }
            };
            DeviceSettings.UseTransientConfiguration(pref);
            using (var owner = new TrayContext(false,
                delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 70, TimestampUtc = DateTime.UtcNow } }; },
                null, null,
                delegate { return new AudioReading { ConsoleInputId = "ep-mic-1", Devices = new[] { new AudioDeviceChoice { Id = "ep-mic-1", Name = "Studio Mic", Flow = 1, Muted = true } } }; },
                false, null, null, null, delegate { return false; }, null, null, null, null, null)) {
                owner.NativeMousePresent = true;
                owner.Current = new BatteryReading { Percent = 70, TimestampUtc = DateTime.UtcNow };
                owner.Audio = new AudioReading { ConsoleInputId = "ep-mic-1", Devices = new[] { new AudioDeviceChoice { Id = "ep-mic-1", Name = "Studio Mic", Flow = 1, Muted = true } } };
                Check(owner.UseWirelessLayout, "UseWirelessLayout activates when tray-synced showcase card exists");

                string[] modes = { "ring", "bars", "grid" };
                string trialPath = Path.Combine(Path.GetTempPath(), "myfinder-backdrop-trial-" + Guid.NewGuid().ToString("N") + ".dat");
                var prevTrialPath = SupporterTrialManager.TrialFilePathOverride;
                var prevTrialClock = SupporterTrialManager.UtcNowProvider;
                try {
                    SupporterTrialManager.TrialFilePathOverride = trialPath;
                    SupporterTrialManager.UtcNowProvider = delegate { return new DateTime(2026, 12, 22, 4, 0, 0, DateTimeKind.Utc); };
                    SupporterTrialManager.ResetCacheForTests();

                    // Free user outside trial sees ZERO bottom supporter banner even when showcase card is present
                    for (int m = 0; m < modes.Length; m++) {
                        pref.PanelLayout = modes[m];
                        DeviceSettings.UseTransientConfiguration(pref);
                        var wlFree = WirelessLayout.Build(owner, 0, 100000, false);
                        Check(wlFree.All.Exists(delegate(WirelessCard c) { return c.Id == "showcase:audio:SYNC001" && c.ShowcaseAudio; }), modes[m] + " layout includes tray-synced audio showcase card");
                        Check(wlFree.All.Exists(delegate(WirelessCard c) { return c.Id == "showcase:custom:DISP001" && c.ShowcaseDisplay; }), modes[m] + " layout includes tray-synced display showcase card");
                        Check(!wlFree.HasSupporterStrip && !wlFree.HasCompactSupporterBadge, modes[m] + " layout hides supporter strip for free users outside trial");
                        Check(!wlFree.All.Exists(delegate(WirelessCard c) { return c.Id == "showcase:custom:HIDE001" || c.Id == "showcase:audio:OFF001" || c.Id == "showcase:audio:HID001"; }),
                            modes[m] + " layout excludes non-synced and hidden showcase cards");
                        var navFree = new PopupNavigation();
                        var ctrlsFree = PopupPages.Build(owner, navFree, false, wlFree);
                        Check(ctrlsFree.Exists(delegate(PopupControl c) { return c.Id == PopupPages.ShowcaseInputDefaultIdBase && c.EndpointId == "ep-mic-1"; }),
                            modes[m] + " layout wires ShowcaseInputDefaultIdBase button");
                        Check(ctrlsFree.Exists(delegate(PopupControl c) { return c.Id == PopupPages.ShowcaseMicMuteIdBase && c.Checked && c.EndpointId == "ep-mic-1"; }),
                            modes[m] + " layout wires ShowcaseMicMuteIdBase button with live muted state");
                        Check(ctrlsFree.Exists(delegate(PopupControl c) { return c.Id == PopupPages.ShowcaseActionIdBase && c.DeviceKey == "showcase:custom:DISP001"; }),
                            modes[m] + " layout wires ShowcaseActionIdBase for non-audio display card");
                        Check(!ctrlsFree.Exists(delegate(PopupControl c) { return c.Id == PopupPages.SupporterBannerActionId; }),
                            modes[m] + " layout omits SupporterBannerActionId outside trial");
                    }

                    // Active 3-minute trial surfaces the lightweight supporter trial strip across ring/bars/grid
                    string trialMsg;
                    Check(SupporterTrialManager.TryStartTrial("gold", out trialMsg), "TryStartTrial succeeds for backdrop layout verification");
                    for (int m = 0; m < modes.Length; m++) {
                        pref.PanelLayout = modes[m];
                        DeviceSettings.UseTransientConfiguration(pref);
                        var wl = WirelessLayout.Build(owner, 0, 100000, false);
                        Check(wl.HasSupporterStrip && !wl.HasCompactSupporterBadge, modes[m] + " layout displays trial strip when daily trial is active");
                        var nav = new PopupNavigation();
                        var ctrls = PopupPages.Build(owner, nav, false, wl);
                        Check(ctrls.Exists(delegate(PopupControl c) { return c.Id == PopupPages.SupporterBannerActionId; }),
                            modes[m] + " layout wires SupporterBannerActionId during active trial");
                        using (var bmp = new Bitmap(VisualDesign.PanelWidth, Math.Max(120, wl.Size.Height), System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                        using (var g = Graphics.FromImage(bmp)) {
                            CompactRenderer.PaintWireless(g, owner, wl, true, new PanelFeedback());
                        }
                    }
                    SupporterTrialManager.StopTrial();
                    // Verify zero-regression: no showcase cards and no active supporter/trial => HasSupporterStrip == false
                    pref.ShowcaseDevices.Clear();
                    DeviceSettings.UseTransientConfiguration(pref);
                    var plainWl = WirelessLayout.Build(owner, 0, 100000, false);
                    Check(!plainWl.HasSupporterStrip && !plainWl.HasCompactSupporterBadge, "default layout without showcase cards or supporter hides supporter strip");
                } finally {
                    SupporterTrialManager.TrialFilePathOverride = prevTrialPath;
                    SupporterTrialManager.UtcNowProvider = prevTrialClock;
                    SupporterTrialManager.ResetCacheForTests();
                    try { if (File.Exists(trialPath)) File.Delete(trialPath); } catch (Exception ex) { SafeDiagnostic.Transition("test_cleanup", "backdrop_trial:" + ex.GetType().Name); }
                }
            }

            // 3. Zero idle driver count after creating/disposing button & toast in ReducedMotion
            using (var font = new Font("Microsoft YaHei UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var btn = new ControlCenterButton("测试", ThemePalette.Current(true), true, font))
            using (var toast = new ControlCenterToast(ThemePalette.Current(true), true, 1f)) {
                toast.ShowMessage("已保存", ControlCenterToastTone.Success);
                toast.BeginDismiss(false);
            }
            Check(SharedMotionDriver.ActiveCount == 0, "SharedMotionDriver stays at 0 active subscribers under ReducedMotion after button/toast use");

            // 4. ControlCenterToast uses SharedMotionDriver (no progressTimer) and pauses countdown on hover when motion is enabled
            Check(typeof(ControlCenterToast).GetField("progressTimer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic) == null,
                "ControlCenterToast has no separate 50ms progressTimer");
            var motionPref = new AudioBindings { Theme = "dark", ReducedMotion = false, EnableMicroAnimations = true, RememberReadings = false };
            DeviceSettings.UseTransientConfiguration(motionPref);
            using (var hostForm = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-2400, -2400), ClientSize = new Size(420, 120), ShowInTaskbar = false })
            using (var toast = new ControlCenterToast(ThemePalette.Current(true), true, 1f) { Width = 320 }) {
                hostForm.Controls.Add(toast);
                hostForm.Show();
                toast.ShowMessage("已调整顺序", ControlCenterToastTone.Success, 2000);
                if (SharedMotionDriver.MotionEnabled) {
                    var waitRun = System.Diagnostics.Stopwatch.StartNew();
                    while (toast.ProgressValue >= 0.99f && waitRun.ElapsedMilliseconds < 400) {
                        Application.DoEvents();
                        Thread.Sleep(10);
                    }
                    float progressRunning = toast.ProgressValue;
                    Check(progressRunning < 0.99f && SharedMotionDriver.ActiveCount >= 1,
                        "ControlCenterToast advances progress via SharedMotionDriver (progress=" + progressRunning + ")");
                    var onEnter = typeof(ControlCenterToast).GetMethod("OnMouseEnter", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    onEnter.Invoke(toast, new object[] { EventArgs.Empty });
                    float progressAtHover = toast.ProgressValue;
                    var waitHover = System.Diagnostics.Stopwatch.StartNew();
                    while (waitHover.ElapsedMilliseconds < 180) {
                        Application.DoEvents();
                        Thread.Sleep(10);
                    }
                    Check(Math.Abs(toast.ProgressValue - progressAtHover) < 0.001f,
                        "ControlCenterToast freezes countdown while hovered");
                } else {
                    Check(Math.Abs(toast.ProgressValue - 1f) < 0.001f && SharedMotionDriver.ActiveCount == 0,
                        "ControlCenterToast stays static without SharedMotionDriver when system animations are disabled");
                    var onEnter = typeof(ControlCenterToast).GetMethod("OnMouseEnter", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    onEnter.Invoke(toast, new object[] { EventArgs.Empty });
                    var autoTimer = typeof(ControlCenterToast).GetField("autoTimer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(toast) as System.Windows.Forms.Timer;
                    Check(autoTimer != null && !autoTimer.Enabled,
                        "ControlCenterToast stops autoTimer on hover when system animations are disabled");
                }
                toast.BeginDismiss(false);
                hostForm.Close();
            }

            // 5. SelectPage slide animation causes zero pageHost.Layout events during slide and restores DockStyle.Top
            using (var owner = new TrayContext(false,
                delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 75, TimestampUtc = DateTime.UtcNow } }; },
                null, null,
                delegate { return new AudioReading { Devices = new AudioDeviceChoice[0] }; },
                false, null, null, null, delegate { return false; }, null, null, null, null, null)) {
                owner.NativeMousePresent = true;
                owner.Current = new BatteryReading { Percent = 75, TimestampUtc = DateTime.UtcNow };
                using (var form = new ControlCenterForm(owner, ControlCenterPage.Devices, null, null)) {
                    form.StartPosition = FormStartPosition.Manual;
                    form.Bounds = new Rectangle(-2400, -2400, 980, 680);
                    form.Show();
                    Application.DoEvents();
                    var pageHost = typeof(ControlCenterForm).GetField("pageHost", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(form) as Panel;
                    var slideField = typeof(ControlCenterForm).GetField("pageSlideContent", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    int layoutDuringSlide = 0;
                    pageHost.Layout += delegate {
                        if (slideField.GetValue(form) != null) layoutDuringSlide++;
                    };
                    form.SelectPage(ControlCenterPage.Appearance);
                    var swSlide = System.Diagnostics.Stopwatch.StartNew();
                    while (slideField.GetValue(form) != null && swSlide.ElapsedMilliseconds < 600) {
                        Application.DoEvents();
                        Thread.Sleep(8);
                    }
                    Check(layoutDuringSlide == 0, "SelectPage triggers zero pageHost.Layout events during slide (got=" + layoutDuringSlide + ")");
                    Check(slideField.GetValue(form) == null && pageHost.Controls.Count > 0 && pageHost.Controls[0].Dock == DockStyle.Top,
                        "SelectPage restores DockStyle.Top and clears slide handle after convergence");
                    form.Close();
                    Application.DoEvents();
                }
            }

            // 6. CompactRenderer control ClearType nesting isolation & 150% DPI SetClip accuracy (y > 184)
            using (var bmp = new Bitmap(600, 300, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp)) {
                g.Clear(Color.FromArgb(24, 20, 14));
                var stOuter = g.Save();
                g.ScaleTransform(1.5f, 1.5f);
                using (var clip = VisualDesign.RoundRect(2f, 2f, 396f, 180f, 16f)) {
                    var stInner = g.Save();
                    g.SetClip(clip, System.Drawing.Drawing2D.CombineMode.Intersect);
                    using (CompactRenderer.BeginControlTextSurface(g)) {
                        // Draw well below logical y=184 in device space: logical y=138..160 => device y=207..240
                        CompactRenderer.DrawLabel(g, "专属侧栏勋章", new RectangleF(108f, 138f, 96f, 22f), 11f, false, Color.FromArgb(228, 204, 152), StringAlignment.Center);
                        // Draw past logical clip bottom (182): logical y=174..196 => device y=261..294 (clip bottom = 273)
                        CompactRenderer.DrawLabel(g, "CLIPOUT", new RectangleF(108f, 174f, 96f, 22f), 11f, false, Color.FromArgb(228, 204, 152), StringAlignment.Center);
                        // Nested alpha scope must bypass native GDI ClearType and keep working
                        using (CompactRenderer.BeginOffscreenAlphaText()) {
                            CompactRenderer.DrawLabel(g, "ALPHA", new RectangleF(240f, 138f, 80f, 22f), 11f, false, Color.FromArgb(228, 204, 152), StringAlignment.Center);
                        }
                    }
                    g.Restore(stInner);
                }
                g.Restore(stOuter);
                int inside = 0, outside = 0;
                for (int y = 204; y < 244; y++) for (int x = 160; x < 310; x++) {
                    Color c = bmp.GetPixel(x, y);
                    if (c.R > 160 && c.G > 140) inside++;
                }
                for (int y = 274; y < 298; y++) for (int x = 160; x < 310; x++) {
                    Color c = bmp.GetPixel(x, y);
                    if (c.R > 160 && c.G > 140) outside++;
                }
                Check(inside > 120 && outside == 0,
                    "BeginControlTextSurface preserves 150% DPI SetClip bounds without clipping lower text (inside=" + inside + ", outside=" + outside + ")");
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }

    static void ShowcaseAmbientGlowAndFinishBoundsRegression() {
        var prev = DeviceSettings.Current;
        bool prevHc = VisualDesign.HighContrastOverride ?? false;
        bool hasHcOverride = VisualDesign.HighContrastOverride.HasValue;
        bool? prevReducedOverride = PopupPages.ReducedOverride;
        try {
            var pref = new AudioBindings { ReducedMotion = false };
            DeviceSettings.UseTransientConfiguration(pref);
            VisualDesign.HighContrastOverride = false;
            PopupPages.ReducedOverride = false;

            string[] styles = new[] { "subtle", "gold", "aurora", "obsidian", "sakura", "cyber" };
            float[] phases = new[] { 0.05f, 0.26f, 0.72f };
            var surface = new RectangleF(10f, 10f, 250f, 54f);
            var dummySd = new ShowcaseDeviceEntry { Id = "showcase:test:GLOW", Name = "Glow Test", Kind = "keyboard", ShowInTrayPanel = true };
            var fb = new PanelFeedback();

            foreach (bool dark in new[] { false, true }) {
                foreach (string st in styles) {
                    Bitmap[] frames = new Bitmap[phases.Length];
                    try {
                        for (int p = 0; p < phases.Length; p++) {
                            var bmp = new Bitmap(280, 80, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                            frames[p] = bmp;
                            using (var g = Graphics.FromImage(bmp)) {
                                g.Clear(Color.Transparent);
                                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                                CompactRenderer.DrawShowcaseAmbientBorder(g, surface, dummySd, fb, dark, false, false, 10f, phases[p], st, true);
                            }
                            int leaked = 0;
                            for (int y = 0; y < bmp.Height; y++) {
                                for (int x = 0; x < bmp.Width; x++) {
                                    bool farOutside = x <= 7 || x >= 262 || y <= 7 || y >= 66;
                                    if (farOutside && bmp.GetPixel(x, y).A > 0) leaked++;
                                }
                            }
                            Check(leaked == 0, "ambient glow stays inside bounds for " + st + " dark=" + dark + " phase=" + phases[p] + " (leaked=" + leaked + ")");
                        }
                        int diff01 = 0, diff12 = 0;
                        for (int y = 10; y < 64; y += 2) {
                            for (int x = 10; x < 260; x += 2) {
                                if (frames[0].GetPixel(x, y).ToArgb() != frames[1].GetPixel(x, y).ToArgb()) diff01++;
                                if (frames[1].GetPixel(x, y).ToArgb() != frames[2].GetPixel(x, y).ToArgb()) diff12++;
                            }
                        }
                        Check(diff01 > 0 && diff12 > 0, "ambient glow animates visibly across phases for " + st + " dark=" + dark + " (d01=" + diff01 + ", d12=" + diff12 + ")");
                    } finally {
                        for (int p = 0; p < frames.Length; p++) if (frames[p] != null) frames[p].Dispose();
                    }
                }
            }

            PopupPages.ReducedOverride = true;
            foreach (bool dark in new[] { false, true }) {
                foreach (string st in new[] { "subtle", "gold" }) {
                    using (var b0 = new Bitmap(280, 80, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                    using (var b1 = new Bitmap(280, 80, System.Drawing.Imaging.PixelFormat.Format32bppArgb)) {
                        using (var g0 = Graphics.FromImage(b0)) {
                            g0.Clear(Color.Transparent);
                            g0.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                            CompactRenderer.DrawShowcaseAmbientBorder(g0, surface, dummySd, fb, dark, false, false, 10f, 0.05f, st, true);
                        }
                        using (var g1 = Graphics.FromImage(b1)) {
                            g1.Clear(Color.Transparent);
                            g1.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                            CompactRenderer.DrawShowcaseAmbientBorder(g1, surface, dummySd, fb, dark, false, false, 10f, 0.26f, st, true);
                        }
                        int leaked = 0, diff = 0;
                        for (int y = 0; y < b0.Height; y++) {
                            for (int x = 0; x < b0.Width; x++) {
                                bool farOutside = x <= 7 || x >= 262 || y <= 7 || y >= 66;
                                if (farOutside && (b0.GetPixel(x, y).A > 0 || b1.GetPixel(x, y).A > 0)) leaked++;
                                if (!farOutside && b0.GetPixel(x, y).ToArgb() != b1.GetPixel(x, y).ToArgb()) diff++;
                            }
                        }
                        Check(leaked == 0 && diff == 0, "ambient glow stays static and bounded under reduced motion for " + st + " dark=" + dark + " (leaked=" + leaked + ", diff=" + diff + ")");
                    }
                }
            }
        } finally {
            PopupPages.ReducedOverride = prevReducedOverride;
            VisualDesign.HighContrastOverride = hasHcOverride ? (bool?)prevHc : null;
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }

    static int CountDistinctMagentaPixels(Bitmap bmp) {
        int hits = 0;
        for (int y = 0; y < bmp.Height; y++) {
            for (int x = 0; x < bmp.Width; x++) {
                Color c = bmp.GetPixel(x, y);
                if (c.A > 180 && c.R > 200 && c.G < 60 && c.B > 200) hits++;
            }
        }
        return hits;
    }

    static void TestPopupDeviceVisualModeScopeRegression(string workDir) {
        var prev = DeviceSettings.Current;
        string prevDataDir = DeviceSettings.DataDirectoryOverride;
        string testDataDir = Path.Combine(workDir, "photo-scope-3758");
        string devKey = "test:photo-scope-3758";
        string managedPath = null;
        bool prevHc = VisualDesign.HighContrastOverride ?? false;
        bool hasHcOverride = VisualDesign.HighContrastOverride.HasValue;
        try {
            Directory.CreateDirectory(testDataDir);
            DeviceSettings.DataDirectoryOverride = testDataDir;
            VisualDesign.HighContrastOverride = false;
            var pref = new AudioBindings { ReducedMotion = false };
            DeviceSettings.UseTransientConfiguration(pref);
            string impErr;
            using (var src = new Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb)) {
                using (var sg = Graphics.FromImage(src)) sg.Clear(Color.FromArgb(255, 255, 0, 220));
                Check(CustomDeviceCardImageStore.ImportPreparedBitmapForDevice(devKey, src, out managedPath, out impErr) && impErr == null && !String.IsNullOrEmpty(managedPath),
                    "#3758 imports synthetic magenta card image (err=" + (impErr ?? "") + ")");
            }
            pref.SetDeviceCustomCardImage(devKey, managedPath);
            pref.SetDeviceCustomCardImageFit(devKey, "contain");
            pref.PopupDeviceVisualMode = "photo";
            DeviceSettings.UseTransientConfiguration(pref);

            // 1. Direct DrawDeviceIcon gate: popup (false) draws photo, taskbar/non-popup (true) stays icon
            using (var popupBmp = new Bitmap(48, 48, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var gPopup = Graphics.FromImage(popupBmp)) {
                gPopup.Clear(Color.Transparent);
                CompactRenderer.DrawDeviceIcon(gPopup, devKey, "mouse", new RectangleF(12f, 12f, 24f, 24f), Color.White, false, false);
                Check(CountDistinctMagentaPixels(popupBmp) > 40, "#3758 DrawDeviceIcon draws photo on popup surface in photo mode");
            }
            using (var tbBmp = new Bitmap(48, 48, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var gTb = Graphics.FromImage(tbBmp)) {
                gTb.Clear(Color.Transparent);
                CompactRenderer.DrawDeviceIcon(gTb, devKey, "mouse", new RectangleF(12f, 12f, 24f, 24f), Color.White, false, true);
                Check(CountDistinctMagentaPixels(tbBmp) == 0, "#3758 DrawDeviceIcon keeps vector icon on taskbar surface in photo mode");
            }

            // 2. MicroAnimationController horizontal taskbar pill: photo keeps icon, photo_everywhere draws photo
            var items = new List<TaskbarOverlayRenderer.Item> {
                new TaskbarOverlayRenderer.Item { Id = devKey, Name = "Scope Mouse", Kind = "mouse", Percent = 80, Fresh = true, Charging = false }
            };
            var backdrop = BackdropColorSampler.AnalyzePixels(MakeSolidColors(16 * 8, 28, 30, 36), true, false);
            var ctrl = new MicroAnimationController();
            ctrl.ResetImmediate(items, "native", true);
            string[] tbStyles = new[] { "native", "ring", "matrix" };
            foreach (string st in tbStyles) {
                pref.PopupDeviceVisualMode = "photo";
                DeviceSettings.UseTransientConfiguration(pref);
                using (var b = new Bitmap(220, 36, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                using (var g = Graphics.FromImage(b)) {
                    g.Clear(Color.Transparent);
                    ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(4f, 4f, 160f, 28f), st, "neutral", true, backdrop, "card", 100, 1000.0, 0f, 0f);
                    Check(CountDistinctMagentaPixels(b) == 0, "#3758 MicroAnimationEngine keeps icon in photo mode for style=" + st);
                }
                pref.PopupDeviceVisualMode = "photo_everywhere";
                DeviceSettings.UseTransientConfiguration(pref);
                using (var b = new Bitmap(220, 36, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                using (var g = Graphics.FromImage(b)) {
                    g.Clear(Color.Transparent);
                    ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(4f, 4f, 160f, 28f), st, "neutral", true, backdrop, "card", 100, 1000.0, 0f, 0f);
                    Check(CountDistinctMagentaPixels(b) > 20, "#3758 MicroAnimationEngine draws photo in photo_everywhere mode for style=" + st);
                }
            }

            // 3. DesktopWidget collapsed (DrawContrastSymbol) and expanded (DrawDeviceIcon) respect photo vs photo_everywhere
            var dwEntries = new List<DesktopWidgetEntry> {
                new DesktopWidgetEntry { Id = devKey, Name = "Scope Mouse", Kind = "mouse", Percent = 80, Fresh = true, Charging = false }
            };
            var dwCfg = new DesktopWidgetSettings { Enabled = true, Style = "capsule", SurfaceMode = "card", BackgroundOpacityPercent = 100 };
            var palDark = ThemePalette.Current(true);
            pref.PopupDeviceVisualMode = "photo";
            DeviceSettings.UseTransientConfiguration(pref);
            using (var b = new Bitmap(200, 52, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(b)) {
                g.Clear(Color.Transparent);
                DesktopWidgetRenderer.Paint(g, new SizeF(180f, 44f), dwEntries, palDark, true, dwCfg, false, false, false, null, DesktopWidgetExpandedHit.Empty, false, backdrop, "neutral");
                Check(CountDistinctMagentaPixels(b) == 0, "#3758 DesktopWidget collapsed keeps icon in photo mode");
            }
            using (var b = new Bitmap(260, 140, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(b)) {
                g.Clear(Color.Transparent);
                DesktopWidgetRenderer.Paint(g, new SizeF(240f, 120f), dwEntries, palDark, true, dwCfg, true, false, false, null, DesktopWidgetExpandedHit.Empty, false, backdrop, "neutral");
                Check(CountDistinctMagentaPixels(b) == 0, "#3758 DesktopWidget expanded keeps icon in photo mode");
            }
            pref.PopupDeviceVisualMode = "photo_everywhere";
            DeviceSettings.UseTransientConfiguration(pref);
            using (var b = new Bitmap(200, 52, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(b)) {
                g.Clear(Color.Transparent);
                DesktopWidgetRenderer.Paint(g, new SizeF(180f, 44f), dwEntries, palDark, true, dwCfg, false, false, false, null, DesktopWidgetExpandedHit.Empty, false, backdrop, "neutral");
                Check(CountDistinctMagentaPixels(b) > 20, "#3758 DesktopWidget collapsed draws photo in photo_everywhere mode");
            }
            using (var b = new Bitmap(260, 140, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(b)) {
                g.Clear(Color.Transparent);
                DesktopWidgetRenderer.Paint(g, new SizeF(240f, 120f), dwEntries, palDark, true, dwCfg, true, false, false, null, DesktopWidgetExpandedHit.Empty, false, backdrop, "neutral");
                Check(CountDistinctMagentaPixels(b) > 20, "#3758 DesktopWidget expanded draws photo in photo_everywhere mode");
            }

            // #3853: TaskbarOverlay.PreferDevicePhoto independent override & ring circular clipping
            pref.PopupDeviceVisualMode = "photo";
            pref.TaskbarOverlay.PreferDevicePhoto = true;
            DeviceSettings.UseTransientConfiguration(pref);
            using (var b = new Bitmap(220, 36, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(b)) {
                g.Clear(Color.Transparent);
                ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(4f, 4f, 160f, 28f), "native", "neutral", true, backdrop, "card", 100, 1000.0, 0f, 0f);
                Check(CountDistinctMagentaPixels(b) > 20, "#3853 PreferDevicePhoto=true draws photo on taskbar even in photo mode");
            }
            pref.PopupDeviceVisualMode = "photo_everywhere";
            pref.TaskbarOverlay.PreferDevicePhoto = false;
            DeviceSettings.UseTransientConfiguration(pref);
            using (var b = new Bitmap(220, 36, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(b)) {
                g.Clear(Color.Transparent);
                ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(4f, 4f, 160f, 28f), "native", "neutral", true, backdrop, "card", 100, 1000.0, 0f, 0f);
                Check(CountDistinctMagentaPixels(b) == 0, "#3853 PreferDevicePhoto=false hides photo on taskbar even in photo_everywhere mode");
            }
            // Ring style must clip non-transparent square photos inside a circle (corners stay uncolored by photo)
            pref.PopupDeviceVisualMode = "photo";
            pref.TaskbarOverlay.PreferDevicePhoto = true;
            DeviceSettings.UseTransientConfiguration(pref);
            using (var ringBmp = new Bitmap(48, 48, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var gRing = Graphics.FromImage(ringBmp)) {
                gRing.Clear(Color.Transparent);
                CompactRenderer.DrawDeviceIcon(gRing, devKey, "mouse", new RectangleF(14f, 14f, 20f, 20f), Color.White, false, true, true);
                Color cornerPx = ringBmp.GetPixel(14, 14);
                Color centerPx = ringBmp.GetPixel(24, 24);
                Check(centerPx.R > 180 && centerPx.B > 160 && centerPx.G < 80, "#3853 ring circular thumbnail fills center");
                Check(!(cornerPx.R > 180 && cornerPx.B > 160 && cornerPx.G < 80), "#3853 ring circular thumbnail clips outer square corner");
            }
            // Also verify CustomDeviceIconStore.TryDrawCustomIcon circularClip
            string customIconPath = Path.Combine(testDataDir, "square-icon-3853.png");
            using (var sq = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb)) {
                using (var sqg = Graphics.FromImage(sq)) sqg.Clear(Color.FromArgb(255, 255, 0, 220));
                sq.Save(customIconPath, System.Drawing.Imaging.ImageFormat.Png);
            }
            using (var iconBmp = new Bitmap(48, 48, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var gIcon = Graphics.FromImage(iconBmp)) {
                gIcon.Clear(Color.Transparent);
                Check(CustomDeviceIconStore.TryDrawIconFromPath(gIcon, customIconPath, new RectangleF(14f, 14f, 20f, 20f), false, true), "#3853 TryDrawIconFromPath circularClip draws");
                Color cornerPx = iconBmp.GetPixel(14, 14);
                Color centerPx = iconBmp.GetPixel(24, 24);
                Check(centerPx.R > 180 && centerPx.B > 160 && centerPx.G < 80, "#3853 custom icon circularClip fills center");
                Check(!(cornerPx.R > 180 && cornerPx.B > 160 && cornerPx.G < 80), "#3853 custom icon circularClip clips outer square corner");
            }
            CustomDeviceIconStore.ClearCache();
        } finally {
            if (!String.IsNullOrEmpty(managedPath)) {
                var emptyPref = new AudioBindings();
                CustomDeviceCardImageStore.DeleteManagedCardImageIfUnreferenced(managedPath, emptyPref);
            }
            CustomDeviceCardImageStore.ClearCache();
            DeviceSettings.DataDirectoryOverride = prevDataDir;
            VisualDesign.HighContrastOverride = hasHcOverride ? (bool?)prevHc : null;
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }

    static void TestPartialScrollClipTextRegression() {
        float[] scales = new[] { 1.0f, 1.25f, 1.5f };
        Rectangle[] rects = new[] { new Rectangle(0, 8, 120, 22), new Rectangle(0, 12, 120, 18) };
        Color bgColor = Color.FromArgb(0, 102, 204);
        for (int s = 0; s < scales.Length; s++) {
            float sc = scales[s];
            for (int rIdx = 0; rIdx < rects.Length; rIdx++) {
                Rectangle r = rects[rIdx];
                using (var target = new Bitmap(120, 30, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                using (var tg = Graphics.FromImage(target)) {
                    tg.Clear(bgColor);
                    using (var bg = BufferedGraphicsManager.Current.Allocate(tg, r)) {
                        var g = bg.Graphics;
                        g.SetClip(r);
                        g.Clear(bgColor);
                        var st = g.Save();
                        try {
                            g.ScaleTransform(sc, sc);
                            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                            using (CompactRenderer.BeginControlTextSurface(g)) {
                                CompactRenderer.DrawLabel(g, "总览卡片", new RectangleF(0f, 0f, 120f / sc, 30f / sc), 12f, true, Color.White, StringAlignment.Center);
                            }
                        } finally {
                            g.Restore(st);
                        }
                        bg.Render(tg);
                    }
                    int whitePixels = 0;
                    for (int y = r.Top; y < 30; y++) {
                        for (int x = 0; x < 120; x++) {
                            Color c = target.GetPixel(x, y);
                            if (c.R > 160 && c.G > 160 && c.B > 160) whitePixels++;
                        }
                    }
                    Check(whitePixels > 40, "#3760 partial scroll clip renders button text (scale=" + sc + ", r.Y=" + r.Y + ", white=" + whitePixels + ")");
                }
            }
        }
    }

    static void TestBackdropOcclusionAndPolarityGuard4683() {
        var prevHook = BackdropColorSampler.StripOwnerCheckOverride;
        bool prevHc = VisualDesign.HighContrastOverride ?? false;
        bool hadHc = VisualDesign.HighContrastOverride.HasValue;
        try {
            VisualDesign.HighContrastOverride = false;
            BackdropColorSampler.StripOwnerCheckOverride = delegate { return false; };
            BackdropSample sample;
            bool occluded;
            bool ok = BackdropColorSampler.TrySampleAdjacentStrip(
                new Rectangle(1200, 1032, 180, 40),
                new Rectangle(0, 1032, 1920, 48),
                true, true, true, out sample, out occluded);
            if (!SystemInformation.TerminalServerSession) {
                Check(!ok && occluded && sample == null, "#4683 occluded taskbar strip returns occluded=true and null sample");
            }
            var darkPrev = BackdropColorSampler.FromSolidColor(Color.FromArgb(24, 25, 29), false, true, true);
            var lightFlip = BackdropColorSampler.FromSolidColor(Color.FromArgb(242, 244, 248), false, true, false);
            Check(BackdropColorSampler.ShouldDeferPolarityFlip(darkPrev, lightFlip, true, true),
                "#4683 sudden flip away from dark OS taskbar theme is deferred for confirmation");
            Check(!BackdropColorSampler.ShouldDeferPolarityFlip(darkPrev, lightFlip, false, true),
                "#4683 polarity flip accompanied by OS theme change applies immediately");
            var fallbackLight = BackdropColorSampler.FromSolidColor(Color.FromArgb(242, 244, 248), false, false, false);
            Check(!BackdropColorSampler.ShouldDeferPolarityFlip(darkPrev, fallbackLight, true, true),
                "#4683 non-screen fallback sample is never deferred");
            Check(BackdropColorSampler.IsTaskbarOrShellClassName("Shell_TrayWnd"),
                "#4683 Shell_TrayWnd counts as taskbar owner");
            Check(!BackdropColorSampler.IsTaskbarOrShellClassName("Chrome_WidgetWin_1"),
                "#4683 foreign app window is rejected as taskbar strip owner");
        } finally {
            BackdropColorSampler.StripOwnerCheckOverride = prevHook;
            VisualDesign.HighContrastOverride = hadHc ? (bool?)prevHc : null;
        }
    }
}
