using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class BatteryHistoryTests {
    static int checks;

    static void Check(bool condition, string message) {
        checks++;
        if (!condition) throw new InvalidOperationException("Failed: " + message);
    }

    static void Reject(Action action, string message) {
        checks++;
        try {
            action();
        } catch (InvalidDataException) {
            return;
        }
        throw new InvalidOperationException("Expected InvalidDataException: " + message);
    }

    [STAThread]
    static int Main(string[] args) {
        try {
            NativeDisplay.EnableDpiAwareness();
            string outDir = Path.GetFullPath(args.Length > 0 ? args[0] : "tmp");
            Directory.CreateDirectory(outDir);

            TestHistoryStore();
            TestEstimateWobbleAndGaps();
            TestNotificationPolicies();
            TestBatteryNotifierAndMute();
            TestPerDeviceThresholdSettings(outDir);
            TestControlCenterHistoryAndIcons(outDir);
            TestContractCSegmentStartAndLowSampleGuard(outDir);
            TestManualDualConnectionMergeAndSplit(outDir);
            TestGamepadVibrationAndLowBatterySound(outDir);
            TestDailyHabitBatteryEstimate2195(outDir);
            TestApproximateLowThresholdAndChargingBolts(outDir);
            TestBatteryNotifierLabelApproxAndBoundedTrack();
            TestHistoryFileHardeningAndCapacity(outDir);
            TestHistoryOverflowBoundsSanitizationAndClockGuards();

            TestBatteryNotifierLabelApproxAndBoundedTrack();
            TestBatteryHealthAnalyzerAndDailySummary();
            TestWp02FirstDayEstimateJitterAndClamp();
            TestWp02CycleDedupePersistenceResumeAndQuiet(outDir);
            Console.WriteLine("BatteryHistoryTests passed (" + checks + " checks).");
            return 0;
        } catch (Exception ex) {
            Console.Error.WriteLine("ERR: " + ex.GetType().FullName + ": " + ex.Message);
            Console.Error.WriteLine(ex.StackTrace);
            return 1;
        }
    }

    static void TestHistoryStore() {
        var store = new BatteryHistoryStore();
        var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        Check(store.Record("mouse", 85, false, t0), "first point records");
        Check(!store.Record("native:mouse", 85, false, t0.AddMinutes(5)), "identical point within 20m is deduplicated across mouse/native:mouse alias");
        Check(store.Record("native:mouse", 85, false, t0.AddMinutes(20)), "identical point at 20m heartbeat records");
        Check(store.Record("native:mouse", 84, false, t0.AddMinutes(21)), "level delta records immediately");
        Check(store.Record("native:mouse", 84, true, t0.AddMinutes(22)), "charging transition records immediately");
        Check(!store.Record("native:mouse", 84, true, t0.AddMinutes(10)), "out-of-order past timestamp is ignored");
        Check(!store.Record("native:mouse", 101, false, t0.AddMinutes(25)), "out-of-range percent is ignored");

        var snap = store.Snapshot("native:mouse", t0.AddMinutes(30));
        Check(snap.Count == 4, "expected 4 sparse history points, got " + snap.Count);
        Check(snap[3].Charging && snap[3].Percent == 84, "latest point preserves charging state");

        // 7-day retention & 300-point cap
        var capStore = new BatteryHistoryStore();
        var start = t0.AddDays(-8);
        for (int i = 0; i < 360; i++) {
            capStore.Record("dev-cap", 100 - (i % 50), false, start.AddMinutes(i * 30));
        }
        var capNow = start.AddMinutes(360 * 30);
        var capSnap = capStore.Snapshot("dev-cap", capNow);
        Check(capSnap.Count <= BatteryHistoryStore.MaxPointsPerDevice, "series is capped at 300 points");
        Check((capNow - capSnap[0].UtcTime).TotalDays <= 7.01, "points older than 7 days are pruned");

        // JSON roundtrip, MarkSaved version guard & corruption safety
        int savedVer = store.Version;
        string json = store.EncodeJson(t0.AddMinutes(30));
        Check(store.IsDirty, "EncodeJson keeps dirty flag until MarkSaved confirms persistence");
        store.MarkSaved(savedVer - 1);
        Check(store.IsDirty, "stale MarkSaved version does not clear dirty flag");
        store.MarkSaved(savedVer);
        Check(!store.IsDirty, "matching MarkSaved clears dirty flag");
        var restored = new BatteryHistoryStore();
        Check(restored.LoadJson(json, t0.AddMinutes(30)), "valid history JSON loads");
        var restoredSnap = restored.Snapshot("native:mouse", t0.AddMinutes(30));
        Check(restoredSnap.Count == 4 && restoredSnap[0].Percent == 85 && restoredSnap[3].Charging, "restored history matches original");
        Check(!restored.LoadJson("{corrupt", t0.AddMinutes(30)), "corrupt JSON safely rejected");

        restored.Clear();
        Check(restored.Snapshot("native:mouse", t0.AddMinutes(30)).Count == 0, "Clear removes all history");
    }

    static void TestEstimateWobbleAndGaps() {
        var t0 = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        // Steady discharge: 100 -> 70 over 10h = 3.0%/hr
        var steady = new List<BatteryHistoryPoint> {
            Pt(t0, 100, false),
            Pt(t0.AddHours(5), 85, false),
            Pt(t0.AddHours(10), 70, false)
        };
        var steadyRate = BatteryEstimate.DrainRatePerHour(steady);
        Check(steadyRate.HasValue && Math.Abs(steadyRate.Value - 3.0) < 0.01, "steady drain rate is 3.0%/hr");
        var steadySum = BatteryEstimate.Summarize(steady, 70, false);
        Check(steadySum.EstimatedHoursLeft.HasValue && Math.Abs(steadySum.EstimatedHoursLeft.Value - (70.0 / 3.0)) < 0.1, "steady remaining hours ~23.3h");

        // Coarse 10%-step wobble: 90 -> 80 -> 90 -> 80 -> 70 -> 80 -> 70 -> 60 over 12h (net 30% / 12h = 2.5%/hr)
        var wobble = new List<BatteryHistoryPoint> {
            Pt(t0.AddHours(0), 90, false),
            Pt(t0.AddHours(2), 80, false),
            Pt(t0.AddHours(3), 90, false),
            Pt(t0.AddHours(5), 80, false),
            Pt(t0.AddHours(7), 70, false),
            Pt(t0.AddHours(8), 80, false),
            Pt(t0.AddHours(10), 70, false),
            Pt(t0.AddHours(12), 60, false)
        };
        var wobbleRate = BatteryEstimate.DrainRatePerHour(wobble);
        Check(wobbleRate.HasValue && Math.Abs(wobbleRate.Value - 2.5) < 0.05, "wobble tolerance resists 10% sensor oscillations");

        // Unnoticed charge (+35% jump > 15% tolerance) splits runs and records last charged
        var unnoticedCharge = new List<BatteryHistoryPoint> {
            Pt(t0.AddHours(0), 60, false),
            Pt(t0.AddHours(4), 48, false),  // 12% in 4h = 3%/hr
            Pt(t0.AddHours(6), 95, false),  // +47% unnoticed charge
            Pt(t0.AddHours(10), 83, false)  // 12% in 4h = 3%/hr
        };
        var splitRate = BatteryEstimate.DrainRatePerHour(unnoticedCharge);
        Check(splitRate.HasValue && Math.Abs(splitRate.Value - 3.0) < 0.05, "unnoticed charge splits discharge runs cleanly");
        var lastChg = BatteryEstimate.LastChargedUtc(unnoticedCharge);
        Check(lastChg.HasValue && lastChg.Value == t0.AddHours(6), "unnoticed charge updates LastChargedUtc");

        // Charging span excluded from drain rate, >72h gap excluded
        var withGapAndCharge = new List<BatteryHistoryPoint> {
            Pt(t0.AddHours(0), 80, false),
            Pt(t0.AddHours(80), 70, false), // >72h gap -> split
            Pt(t0.AddHours(82), 95, true),  // charging
            Pt(t0.AddHours(83), 95, false),
            Pt(t0.AddHours(87), 87, false)  // 8% in 4h = 2%/hr
        };
        var gapRate = BatteryEstimate.DrainRatePerHour(withGapAndCharge);
        Check(gapRate.HasValue && Math.Abs(gapRate.Value - 2.0) < 0.05, "charging spans and >72h gaps do not distort drain rate");

        Check(BatteryEstimate.FormatRemaining(40.0, false, 80) == "约 1 天 16 小时", "FormatRemaining formats days+hours");
        Check(BatteryEstimate.FormatRemaining(0.5, false, 10) == "约 30 分钟", "FormatRemaining formats minutes");
        Check(BatteryEstimate.FormatRemaining(10.0, true, 90) == "正在充电", "FormatRemaining shows charging");
        Check(BatteryEstimate.FormatDrainRate(0.5) == "12.0% / 天", "FormatDrainRate uses %/day for slow drain");
        Check(BatteryEstimate.FormatDrainRate(3.2) == "3.2% / 小时", "FormatDrainRate uses %/hr for fast drain");
        Check(BatteryEstimate.FormatCompactRemaining(2.5) == "约剩2h", "FormatCompactRemaining formats compact hours");
        Check(BatteryEstimate.AppendTooltipEta("鼠标 80%", "约剩12h") == "鼠标 80% · 约剩12h", "AppendTooltipEta appends when within 63-char cap");
        string longTip = new string('A', 60);
        Check(BatteryEstimate.AppendTooltipEta(longTip, "约剩12h") == longTip, "AppendTooltipEta respects 63-char NotifyIcon cap");
    }

    static void TestBatteryNotifierAndMute() {
        var t0 = new DateTime(2026, 12, 3, 8, 0, 0, DateTimeKind.Utc);
        var pref = new AudioBindings {
            LowBatteryNotifications = true,
            WarningThreshold = 20,
            CriticalThreshold = 10,
            CriticalBatteryNotifications = true,
            FullChargeNotifications = true,
            ChargingNotifications = true
        };
        var tempMute = new NotificationMuteTracker();
        var notifier = new BatteryNotifier(new LowBatteryPolicy());

        // Dual-level: 18% triggers Warning; 9% triggers Critical; 15% rearms Critical (10+5) while Warning stays latched
        var v = new BatteryView { Name = "鼠标", Fresh = true, Percent = 18, Charging = false };
        var b1 = new BatteryAlertBatch();
        Check(notifier.ObserveDevice("mouse", "native:mouse", "鼠标", v, true, pref, tempMute, t0, b1) == BatteryAlertSeverity.Warning, "18% triggers Warning");
        Check(b1.WarningMessages.Count == 1 && b1.CriticalMessages.Count == 0 && b1.LowBatteryLatchChanged, "Warning batch populates cleanly");

        v.Percent = 9;
        var b2 = new BatteryAlertBatch();
        Check(notifier.ObserveDevice("mouse", "native:mouse", "鼠标", v, true, pref, tempMute, t0.AddMinutes(5), b2) == BatteryAlertSeverity.Critical, "9% triggers Critical");
        Check(b2.CriticalMessages.Count == 1 && b2.WarningMessages.Count == 0, "Critical supersedes Warning");

        // Temporary mute suppresses alerts until expiry
        tempMute.Mute("device-mute-1", TimeSpan.FromMinutes(30), t0);
        Check(tempMute.IsMuted("device-mute-1", t0.AddMinutes(10)), "temp mute active before expiry");
        Check(!tempMute.IsMuted("device-mute-1", t0.AddMinutes(31)), "temp mute expires cleanly");

        // Persistent mute (MutedNotificationDeviceIds) suppresses alerts
        pref.SetDeviceNotificationMuted("device-perm-1", true);
        var vm = new BatteryView { Name = "耳机", Fresh = true, Percent = 5, Charging = false };
        var bm = new BatteryAlertBatch();
        Check(notifier.ObserveDevice("device-perm-1", "device-perm-1", "耳机", vm, true, pref, tempMute, t0, bm) == BatteryAlertSeverity.None, "persistent mute suppresses critical & warning");
        Check(bm.CriticalMessages.Count == 0 && bm.WarningMessages.Count == 0, "muted device emits zero alerts");

        // StartedCharging fires on false->true transition only
        var vc = new BatteryView { Name = "键盘", Fresh = true, Percent = 50, Charging = false };
        Check(notifier.ObserveDevice("device-kb", "device-kb", "键盘", vc, true, pref, tempMute, t0, null) == BatteryAlertSeverity.None, "initial discharging seeds charging tracker");
        vc.Charging = true;
        var bc = new BatteryAlertBatch();
        Check(notifier.ObserveDevice("device-kb", "device-kb", "键盘", vc, true, pref, tempMute, t0.AddMinutes(2), bc) == BatteryAlertSeverity.StartedCharging, "false->true triggers StartedCharging");
        Check(bc.ChargingStartedMessages.Count == 1, "StartedCharging populates batch");
    }

    static void TestNotificationPolicies() {
        // LowBatteryPolicy +5% hysteresis
        var low = new LowBatteryPolicy();
        var view = new BatteryView { Name = "耳机", Fresh = true, Percent = 30 };
        Check(low.Observe("headset", view, true, 30), "30% custom threshold notifies at 30%");
        view.Percent = 33;
        Check(!low.Observe("headset", view, true, 30) && low.IsLatched("headset"), "33% stays latched under +5% hysteresis for 30% threshold");
        view.Percent = 35;
        Check(!low.Observe("headset", view, true, 30) && !low.IsLatched("headset"), "35% rearms 30% threshold");
        view.Percent = 29;
        Check(low.Observe("headset", view, true, 30), "dropping below 30% after rearm notifies again");

        var low10 = new LowBatteryPolicy();
        var v10 = new BatteryView { Name = "鼠标", Fresh = true, Percent = 10 };
        Check(low10.Observe("mouse", v10, true, 10), "10% threshold notifies at 10%");
        v10.Percent = 14;
        Check(!low10.Observe("mouse", v10, true, 10) && low10.IsLatched("mouse"), "14% stays latched for 10% threshold");
        v10.Percent = 15;
        Check(!low10.Observe("mouse", v10, true, 10) && !low10.IsLatched("mouse"), "15% rearms 10% threshold");

        // FullChargePolicy with startup silence + 5-min anti-bounce
        var full = new FullChargePolicy();
        var t0 = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
        var bv = new BatteryView { Name = "鼠标", Fresh = true, Percent = 100, Charging = true };
        Check(!full.Observe("docked", bv, true, t0), "device already at 100% on startup does not spam");

        bv.Percent = 85; bv.Charging = true;
        Check(!full.Observe("mouse", bv, true, t0), "85% charging arms full charge policy");
        bv.Percent = 100; bv.Charging = true;
        Check(full.Observe("mouse", bv, true, t0.AddMinutes(10)), "reaching 100% while charging notifies once");
        Check(!full.Observe("mouse", bv, true, t0.AddMinutes(11)), "staying at 100% does not repeat");
        // Loose cable drop to 94% and bounce back to 100% within 5-minute quiet period
        bv.Percent = 94; bv.Charging = false;
        Check(!full.Observe("mouse", bv, true, t0.AddMinutes(12)), "brief dip below 95% does not notify");
        bv.Percent = 100; bv.Charging = true;
        Check(!full.Observe("mouse", bv, true, t0.AddMinutes(13)), "5-minute quiet period blocks loose-cable bounce");
        // After >5 minutes and a real discharge below 95%, full charge notifies again
        bv.Percent = 80; bv.Charging = false;
        full.Observe("mouse", bv, true, t0.AddMinutes(30));
        bv.Percent = 98; bv.Charging = true;
        full.Observe("mouse", bv, true, t0.AddMinutes(40));
        bv.Percent = 100; bv.Charging = false; // device clears charging bit right at 100%
        Check(!full.Observe("mouse", bv, false, t0.AddMinutes(45)), "fullscreen deferral holds full-charge notification without losing charging context");
        Check(full.Observe("mouse", bv, true, t0.AddMinutes(46)), "deferred full-charge fires cleanly once fullscreen ends");
    }

    static void TestPerDeviceThresholdSettings(string outDir) {
        // Verify Order=5 preservation (#1475 P0-4) and Order=41..45 defaults
        var pref = new AudioBindings();
        Check(pref.LowBatteryNotifications, "AudioBindings.LowBatteryNotifications defaults to true (Order=5)");
        Check(pref.CriticalThreshold == 10 && pref.CriticalBatteryNotifications, "CriticalThreshold=10 & CriticalBatteryNotifications=true by default (Order=41..42)");
        Check(pref.DevicesOverviewLayout == "grid", "DevicesOverviewLayout defaults to grid (Order=43)");
        Check(!pref.FullChargeNotifications, "FullChargeNotifications defaults to false");
        Check(pref.EffectiveWarningThreshold("native:mouse") == 20, "effective threshold defaults to global 20%");
        Check(pref.EffectiveCriticalThreshold("native:mouse") == 10, "effective critical threshold defaults to 10%");

        string emptyPath = Path.Combine(outDir, "bh-empty-" + Guid.NewGuid().ToString("N") + ".json");
        try {
            File.WriteAllText(emptyPath, "{\"SchemaVersion\":1,\"LowBatteryNotifications\":\"not-a-bool\"}");
            var stripped = DeviceSettings.LoadBindings(emptyPath);
            Check(!stripped.LowBatteryNotifications, "Order=5 LoadBindings strips non-bool and defaults to false");
        } finally {
            if (File.Exists(emptyPath)) File.Delete(emptyPath);
        }

        pref.SetDeviceWarningThreshold("mouse", 30);
        pref.SetDeviceWarningThreshold("device-1", 10);
        pref.CriticalThreshold = 5;
        pref.CriticalBatteryNotifications = false;
        pref.DevicesOverviewLayout = "list";
        pref.SetDeviceNotificationMuted("mouse", true);
        pref.FullChargeNotifications = true;
        Check(pref.EffectiveWarningThreshold("native:mouse") == 30 && pref.EffectiveWarningThreshold("mouse") == 30, "mouse alias normalizes to native:mouse");
        Check(pref.EffectiveWarningThreshold("device-1") == 10, "per-device threshold overrides global");
        Check(pref.EffectiveWarningThreshold("device-2") == 20, "unconfigured device falls back to global");
        Check(pref.EffectiveCriticalThreshold("device-1") == 5, "critical threshold clamps below warning threshold");
        Check(pref.IsDeviceNotificationMuted("mouse") && pref.IsDeviceNotificationMuted("native:mouse"), "persistent mute normalizes mouse alias");

        string path = Path.Combine(outDir, "bh-settings-" + Guid.NewGuid().ToString("N") + ".json");
        try {
            DeviceSettings.SaveBindings(path, pref);
            var loaded = DeviceSettings.LoadBindings(path);
            Check(loaded.CriticalThreshold == 5 && !loaded.CriticalBatteryNotifications, "Order=41..42 roundtrip");
            Check(loaded.DevicesOverviewLayout == "list", "Order=43 DevicesOverviewLayout roundtrips");
            Check(loaded.IsDeviceNotificationMuted("native:mouse"), "Order=44 MutedNotificationDeviceIds roundtrips");
            Check(loaded.FullChargeNotifications, "FullChargeNotifications roundtrips");
            Check(loaded.EffectiveWarningThreshold("native:mouse") == 30 && loaded.EffectiveWarningThreshold("device-1") == 10, "Order=45 DeviceThresholds roundtrip");

            var bad = loaded.Clone();
            bad.DeviceThresholds["device-1"] = 25;
            Reject(delegate { DeviceSettings.SaveBindings(path, bad); }, "invalid custom threshold 25 is rejected");
            var norm = loaded.Clone();
            norm.CriticalThreshold = 7;
            norm.DevicesOverviewLayout = "kanban";
            DeviceSettings.SaveBindings(path, norm);
            var reloaded = DeviceSettings.LoadBindings(path);
            Check(reloaded.CriticalThreshold == 10, "invalid CriticalThreshold gracefully normalizes to 10");
            Check(reloaded.DevicesOverviewLayout == "grid", "invalid DevicesOverviewLayout gracefully normalizes to grid");
        } finally {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    static void TestControlCenterHistoryAndIcons(string outDir) {
        var prevDpi = DialogDpi.DeviceDpiReader;
        string dataDir = Path.Combine(outDir, "cc-bh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        try {
            DialogDpi.DeviceDpiReader = delegate { return 96; };
            var now = DateTime.UtcNow;
            var pref = new AudioBindings {
                ThemeStyle = "graphite",
                Theme = "dark",
                PanelLayout = "ring",
                ReducedMotion = true,
                RememberReadings = true,
                LowBatteryNotifications = true,
                FullChargeNotifications = true,
                MouseAlias = "ATK A9 Air+"
            };
            pref.SetDeviceWarningThreshold("native:mouse", 15);
            DeviceSettings.UseTransientConfiguration(pref);

            var mouseSnap = new MouseSnapshot {
                Battery = new BatteryReading { Percent = 78, Charging = true, TimestampUtc = now },
                Dpi = new DpiConfig {
                    ActiveStage = 1,
                    TimestampUtc = now,
                    DeviceKey = "373b:1084:mi01",
                    Stages = new List<DpiStage> {
                        new DpiStage { XDpi = 800, YDpi = 800 },
                        new DpiStage { XDpi = 1600, YDpi = 1600 },
                        new DpiStage { XDpi = 3200, YDpi = 3200 }
                    }
                }
            };

            using (var ctx = new TrayContext(false, delegate { return mouseSnap; }, null, null, null, false, null, null, null, null, null, null, delegate { return now; }, null, delegate(AudioBindings b) { DeviceSettings.UseTransientConfiguration(b); }, false, null, dataDir)) {
                ctx.NativeMousePresent = true;
                ctx.Current = mouseSnap.Battery;
                ctx.LastGood = mouseSnap.Battery;
                ctx.Dpi = mouseSnap.Dpi;
                ctx.WirelessDevices = new[] {
                    new WirelessDevice {
                        Id = "device-hs-01",
                        Name = "HyperX Cloud Alpha",
                        Kind = "headset",
                        Transport = "2.4 GHz 接收器",
                        Percent = 64,
                        Charging = false,
                        Fresh = true,
                        Online = true,
                        ConnectionState = "connected",
                        VerificationLevel = "A",
                        ConfirmedAtUtc = now.ToString("o")
                    },
                    new WirelessDevice {
                        Id = "device-kb-01",
                        Name = "WOB Rainy75 Pro",
                        Kind = "keyboard",
                        Transport = "蓝牙",
                        Percent = 42,
                        Charging = false,
                        Fresh = true,
                        Online = true,
                        ConnectionState = "connected",
                        VerificationLevel = "C",
                        ConfirmedAtUtc = now.ToString("o")
                    },
                    new WirelessDevice {
                        Id = "device-gp-01",
                        Name = "DualSense Wireless",
                        Kind = "gamepad",
                        Transport = "蓝牙",
                        Percent = 18,
                        Charging = false,
                        Fresh = true,
                        Online = true,
                        ConnectionState = "connected",
                        VerificationLevel = "B",
                        ConfirmedAtUtc = now.ToString("o")
                    }
                };

                // Seed realistic 7-day history for mouse (charging) & headset (discharging) & keyboard
                SeedSampleHistory(ctx.BatteryHistory, now);

                // Render Dark mode Devices page (charging mouse selected + hover tooltip on chart)
                Style.InvalidateTheme();
                using (var form = new ControlCenterForm(ctx, ControlCenterPage.Devices, delegate { }, delegate { })) {
                    form.Opacity = 0;
                    form.Show();
                    Application.DoEvents();

                    var histSec = form.Controls.Find("DeviceBatteryHistorySection", true);
                    var chartArr = form.Controls.Find("DeviceBatteryHistoryChart", true);
                    var rangeArr = form.Controls.Find("HistoryRangeSegments", true);
                    var thRowArr = form.Controls.Find("DeviceThresholdSegments", true);
                    Check(histSec.Length == 1 && chartArr.Length == 1 && rangeArr.Length == 1, "Device detail renders history section, chart, and range selector");
                    Check(thRowArr.Length == 1, "Device detail renders per-device low-battery threshold selector");

                    var chart = chartArr[0] as ControlCenterHistoryChart;
                    Check(chart.PointCount >= 8 && chart.WindowHours == 24, "24h chart populated with seeded points, got " + chart.PointCount);
                    int count24 = chart.PointCount;
                    chart.SetHoverSampleIndexForTest(chart.PointCount - 3);
                    Application.DoEvents();
                    SaveFormPng(form, Path.Combine(outDir, "cc-devices-history-dark.png"));

                    // Switch to 7-day range via segment callback
                    var seg = rangeArr[0] as ControlCenterSegments;
                    seg.SetSelectedIndex(1);
                    var onSelectField = typeof(ControlCenterSegments).GetField("onSelect", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (onSelectField != null) {
                        var cb = onSelectField.GetValue(seg) as Action<int>;
                        if (cb != null) cb(1);
                    }
                    Application.DoEvents();
                    Check(chart.WindowHours == 168 && chart.PointCount > count24 && chart.PointCount >= 20, "7d toggle switches chart to 168h window, got " + chart.PointCount);

                    // Switch to Reminders page and verify FullChargeNotifyToggle + CriticalBatteryNotifyToggle
                    form.SelectPage(ControlCenterPage.Reminders);
                    Application.DoEvents();
                    var fullArr = form.Controls.Find("FullChargeNotifyToggle", true);
                    var critArr = form.Controls.Find("CriticalBatteryNotifyToggle", true);
                    Check(fullArr.Length == 1 && ((ControlCenterToggle)fullArr[0]).Checked, "Reminders page displays FullChargeNotifyToggle");
                    Check(critArr.Length == 1 && ((ControlCenterToggle)critArr[0]).Checked, "Reminders page displays CriticalBatteryNotifyToggle");
                    SaveFormPng(form, Path.Combine(outDir, "cc-reminders-dark.png"));

                    form.Close();
                    Application.DoEvents();
                }

                // Render Light mode Devices page with headset selected (discharging curve)
                var lightPref = DeviceSettings.Current.Clone();
                lightPref.Theme = "light";
                DeviceSettings.UseTransientConfiguration(lightPref);
                Style.InvalidateTheme();
                using (var form = new ControlCenterForm(ctx, ControlCenterPage.Devices, delegate { }, delegate { })) {
                    form.Opacity = 0;
                    form.Show();
                    Application.DoEvents();
                    var chartArr = form.Controls.Find("DeviceBatteryHistoryChart", true);
                    if (chartArr.Length == 1) ((ControlCenterHistoryChart)chartArr[0]).SetHoverSampleIndexForTest(((ControlCenterHistoryChart)chartArr[0]).PointCount / 2);
                    Application.DoEvents();
                    SaveFormPng(form, Path.Combine(outDir, "cc-devices-history-light.png"));
                    form.Close();
                    Application.DoEvents();
                }
            }

            // Render Fluent 20px icon showcase sheet (dark + light)
            RenderIconShowcase(Path.Combine(outDir, "fluent-icons-sheet.png"));
            // Render Taskbar Battery Overlay showcase (horizontal + vertical, dark + light)
            RenderTaskbarShowcase(Path.Combine(outDir, "taskbar-overlay-preview.png"));
        } finally {
            DialogDpi.DeviceDpiReader = prevDpi;
            try { if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true); } catch (IOException ex) { Console.Error.WriteLine("cleanup skipped: " + ex.Message); }
        }
    }

    static void SeedSampleHistory(BatteryHistoryStore store, DateTime now) {
        // Native mouse: 6 days of realistic usage + charging cycles + currently charging 55->78%
        int[] mLevels = new[] { 96, 88, 79, 71, 62, 54, 46, 38, 92, 85, 76, 68, 59, 51, 44, 37, 30, 55, 62, 70, 78 };
        double[] mAgo = new[] { 140, 130, 120, 110, 100, 90, 80, 72, 66, 56, 46, 36, 26, 20, 14, 9, 5, 2.2, 1.5, 0.8, 0.05 };
        bool[] mChg = new[] { false, false, false, false, false, false, false, false, true, false, false, false, false, false, false, false, false, true, true, true, true };
        for (int i = 0; i < mLevels.Length; i++) {
            store.Record("native:mouse", mLevels[i], mChg[i], now.AddHours(-mAgo[i]));
        }
        // Headset: smooth 24h discharge 88 -> 64%
        int[] hLevels = new[] { 88, 84, 80, 76, 72, 68, 64 };
        double[] hAgo = new[] { 22, 18, 14, 10, 6, 3, 0.1 };
        for (int i = 0; i < hLevels.Length; i++) {
            store.Record("device-hs-01", hLevels[i], false, now.AddHours(-hAgo[i]));
        }
        // Keyboard: gentle 24h discharge 52 -> 42%
        store.Record("device-kb-01", 52, false, now.AddHours(-20));
        store.Record("device-kb-01", 48, false, now.AddHours(-12));
        store.Record("device-kb-01", 45, false, now.AddHours(-6));
        store.Record("device-kb-01", 42, false, now.AddHours(-0.2));
        // Gamepad: 32 -> 18%
        store.Record("device-gp-01", 32, false, now.AddHours(-10));
        store.Record("device-gp-01", 25, false, now.AddHours(-5));
        store.Record("device-gp-01", 18, false, now.AddHours(-0.1));
    }

    static void SaveFormPng(Form form, string path) {
        using (var bmp = new Bitmap(form.Width, form.Height)) {
            form.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            Check(File.Exists(path) && new FileInfo(path).Length > 1024, "saved visual screenshot: " + Path.GetFileName(path));
        }
    }

    static void RenderIconShowcase(string path) {
        string[] names = new[] { "mouse", "headset", "keyboard", "gamepad", "speaker", "speaker-off", "mic", "mic-off", "settings", "bolt", "refresh", "window", "power", "mixer" };
        int cols = 7, cellW = 104, cellH = 88, pad = 20;
        int w = pad * 2 + cols * cellW;
        int h = pad * 2 + 4 * cellH + 36;
        using (var bmp = new Bitmap(w, h))
        using (var g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            // Top half dark, bottom half light
            int midY = h / 2;
            var darkPal = ThemePalette.Current(true);
            var lightPal = ThemePalette.Current(false);
            using (var db = new SolidBrush(darkPal.WindowBackground)) g.FillRectangle(db, 0, 0, w, midY);
            using (var lb = new SolidBrush(lightPal.WindowBackground)) g.FillRectangle(lb, 0, midY, w, h - midY);

            for (int rowBlock = 0; rowBlock < 2; rowBlock++) {
                bool isDark = rowBlock == 0;
                var pal = isDark ? darkPal : lightPal;
                int baseY = rowBlock == 0 ? pad : midY + pad;
                for (int i = 0; i < names.Length; i++) {
                    int r = i / cols, c = i % cols;
                    float x = pad + c * cellW, y = baseY + r * cellH;
                    var card = new RectangleF(x + 4, y + 4, cellW - 8, cellH - 8);
                    CompactRenderer.Fill(g, card, pal.Card, 10f);
                    Color symColor = names[i] == "bolt" ? pal.Charging : pal.Foreground;
                    CompactRenderer.DrawSymbol(g, names[i], new RectangleF(card.X + (card.Width - 28f) / 2f, card.Y + 14f, 28f, 28f), symColor);
                    CompactRenderer.DrawLabel(g, names[i], new RectangleF(card.X + 4f, card.Y + 52f, card.Width - 8f, 18f), 11.5f, false, pal.Muted, StringAlignment.Center);
                }
            }
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            Check(File.Exists(path) && new FileInfo(path).Length > 1024, "saved fluent icon showcase");
        }
    }

    static void RenderTaskbarShowcase(string path) {
        var items = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "native:mouse", Name = "ATK A9 Air+", Kind = "mouse", Percent = 82, Fresh = true, Charging = true, Low = false },
            new TaskbarOverlayRenderer.Item { Id = "device-hs-01", Name = "HyperX Cloud", Kind = "headset", Percent = 64, Fresh = true, Charging = false, Low = false },
            new TaskbarOverlayRenderer.Item { Id = "device-kb-01", Name = "Rainy75 Pro", Kind = "keyboard", Percent = 15, Fresh = true, Charging = false, Low = true }
        };
        Size hSize = TaskbarOverlayRenderer.ComputeLogicalSize(items, true, false, 48f);
        Size vSize = TaskbarOverlayRenderer.ComputeLogicalSize(items, true, true, 62f);
        float scale = 2.0f;
        int w = (int)((hSize.Width + vSize.Width + 64) * scale);
        int h = (int)((Math.Max(vSize.Height, hSize.Height * 2 + 44) + 56) * scale);
        using (var bmp = new Bitmap(w, h))
        using (var g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.ScaleTransform(scale, scale);
            float lw = w / scale, lh = h / scale;
            float splitY = lh / 2f;
            using (var darkBar = new SolidBrush(Color.FromArgb(28, 30, 34))) g.FillRectangle(darkBar, 0, 0, lw, splitY);
            using (var lightBar = new SolidBrush(Color.FromArgb(236, 239, 244))) g.FillRectangle(lightBar, 0, splitY, lw, lh - splitY);

            var darkPal = ThemePalette.Current(true);
            var lightPal = ThemePalette.Current(false);

            // Dark horizontal
            var s1 = g.Save();
            g.TranslateTransform(20f, (splitY - hSize.Height) / 2f);
            TaskbarOverlayRenderer.Paint(g, hSize, items, true, darkPal, true, false);
            g.Restore(s1);

            // Light horizontal
            var s2 = g.Save();
            g.TranslateTransform(20f, splitY + (lh - splitY - hSize.Height) / 2f);
            TaskbarOverlayRenderer.Paint(g, hSize, items, true, lightPal, false, false);
            g.Restore(s2);

            // Dark vertical (top right) & Light vertical? Draw dark vertical on right panel
            float vx = hSize.Width + 42f;
            using (var sideBg = new SolidBrush(Color.FromArgb(24, 26, 30))) g.FillRectangle(sideBg, vx - 10f, 0, lw - (vx - 10f), lh);
            var s3 = g.Save();
            g.TranslateTransform(vx, (lh - vSize.Height) / 2f);
            TaskbarOverlayRenderer.Paint(g, vSize, items, true, darkPal, true, true);
            g.Restore(s3);

            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            Check(File.Exists(path) && new FileInfo(path).Length > 1024, "saved taskbar overlay showcase");
        }
    }

    static void TestContractCSegmentStartAndLowSampleGuard(string outDir) {
        var t0 = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc);
        var store = new BatteryHistoryStore();
        Check(store.Record("dev-c", 90, false, t0), "first point recorded");
        Check(store.Record("dev-c", 85, false, t0.AddMinutes(40)), "second point within same segment");
        // Simulate 3-hour shutdown/disconnect gap (> 2h SegmentBreakGapMs) -> must mark IsSegmentStart = true
        Check(store.Record("dev-c", 82, false, t0.AddHours(4)), "post-gap point recorded");
        Check(store.Record("dev-c", 72, false, t0.AddHours(6)), "continuous discharge after gap");

        var snap = store.Snapshot("dev-c", t0.AddHours(7));
        Check(snap.Count == 4, "expected 4 points in Contract C test");
        Check(snap[0].IsSegmentStart && snap[0].EffectiveTimestampSec == BatteryHistoryStore.ToUnixMs(t0) / 1000L, "first point sets IsSegmentStart and UTC seconds");
        Check(!snap[1].IsSegmentStart, "continuous point within 2h does not set IsSegmentStart");
        Check(snap[2].IsSegmentStart, "point after >2h offline gap marks IsSegmentStart=true (START)");
        Check(!snap[3].IsSegmentStart, "subsequent point after START clears IsSegmentStart");

        // JSON roundtrip preserves IsSegmentStart & TimestampSec, and cold restart marks START after >=15m gap
        string json = store.EncodeJson(t0.AddHours(7));
        Check(json.Contains("\"isSegmentStart\":true") && json.Contains("\"ts\":"), "encoded history JSON carries Contract C ts and isSegmentStart fields");
        var loaded = new BatteryHistoryStore();
        Check(loaded.LoadJson(json, t0.AddHours(7)), "Contract C JSON reloads cleanly");
        var reloadedSnap = loaded.Snapshot("dev-c", t0.AddHours(7));
        Check(reloadedSnap.Count == 4 && reloadedSnap[2].IsSegmentStart && !reloadedSnap[3].IsSegmentStart, "reloaded points preserve exact START markers");
        Check(loaded.Record("dev-c", 70, false, t0.AddHours(6).AddMinutes(25)), "first point after cold load >=15m gap records");
        var afterRestart = loaded.Snapshot("dev-c", t0.AddHours(7));
        Check(afterRestart[4].IsSegmentStart, "first point after cold app restart gap marks IsSegmentStart=true");

        // Chart segment splitter breaks strictly at IsSegmentStart (never bridges across START even if gap < gapBreakMs)
        var segs = ControlCenterHistoryChart.SplitSegmentIndices(afterRestart, 24L * 3600 * 1000);
        Check(segs.Count == 3 && segs[0].Count == 2 && segs[1].Count == 2 && segs[2].Count == 1, "chart splitter breaks strictly at every START breakpoint");

        // DrainRatePerHour never connects across IsSegmentStart and enforces Contract C (>=30m AND >=2% net drop)
        var shortTime = new List<BatteryHistoryPoint> {
            Pt(t0, 90, false),
            Pt(t0.AddMinutes(20), 80, false) // 10% drop but only 20m (< 30m)
        };
        Check(!BatteryEstimate.DrainRatePerHour(shortTime).HasValue, "sample <30m returns null drain rate");
        Check(BatteryEstimate.FormatRemaining(null, false, 80) == "样本收集中", "FormatRemaining shows 样本收集中 on low sample");
        Check(BatteryEstimate.FormatDrainRate(null) == "样本收集中", "FormatDrainRate shows 样本收集中 on low sample");

        var smallDrop = new List<BatteryHistoryPoint> {
            Pt(t0, 90, false),
            Pt(t0.AddHours(3), 89, false) // 3h duration but only 1% drop (< 2%)
        };
        Check(!BatteryEstimate.DrainRatePerHour(smallDrop).HasValue, "drop <2% returns null drain rate");

        var crossStartOnly = new List<BatteryHistoryPoint> {
            new BatteryHistoryPoint { TimestampMs = BatteryHistoryStore.ToUnixMs(t0), Percent = 90, IsSegmentStart = true },
            new BatteryHistoryPoint { TimestampMs = BatteryHistoryStore.ToUnixMs(t0.AddHours(5)), Percent = 60, IsSegmentStart = true }
        };
        Check(!BatteryEstimate.DrainRatePerHour(crossStartOnly).HasValue, "drain rate never bridges across IsSegmentStart breakpoint");

        // Verify legacy JSON without ts/isSegmentStart still loads cleanly and derives START across >2h gaps
        string legacyJson = "{\"schema\":1,\"devices\":[{\"id\":\"dev-legacy\",\"points\":[{\"t\":" + BatteryHistoryStore.ToUnixMs(t0) + ",\"c\":88},{\"t\":" + BatteryHistoryStore.ToUnixMs(t0.AddHours(3)) + ",\"c\":80}]}]}";
        var legacyStore = new BatteryHistoryStore();
        Check(legacyStore.LoadJson(legacyJson, t0.AddHours(4)), "legacy history JSON without Contract C fields loads");
        var legacySnap = legacyStore.Snapshot("dev-legacy", t0.AddHours(4));
        Check(legacySnap.Count == 2 && legacySnap[0].IsSegmentStart && legacySnap[1].IsSegmentStart && legacySnap[0].EffectiveTimestampSec > 0, "legacy JSON derives START across 3h gap and UTC sec");
    }

    static void TestManualDualConnectionMergeAndSplit(string outDir) {
        var pref = new AudioBindings();
        Check(pref.SuggestDuplicateMerge, "SuggestDuplicateMerge defaults true");
        Check(!DeviceMergeHelper.MergeDevices(pref, "dev-a", "dev-a", "A", "A"), "self-merge rejected");
        Check(DeviceMergeHelper.MergeDevices(pref, "dev-24g", "dev-bt", "GPW 2.4G", "GPW 蓝牙"), "manual merge succeeds");
        Check(DeviceMergeHelper.CanonicalId(pref, "dev-bt") == "dev-24g", "secondary resolves to canonical primary ID");
        Check(DeviceMergeHelper.PartnerId(pref, "dev-24g") == "dev-bt", "primary resolves partner ID");

        string path = Path.Combine(outDir, "merge-settings-" + Guid.NewGuid().ToString("N") + ".json");
        try {
            DeviceSettings.SaveBindings(path, pref);
            var loaded = DeviceSettings.LoadBindings(path);
            Check(loaded.ManualMergedPairs.Count == 1 && loaded.ManualMergedPairs[0].PrimaryId == "dev-24g" && loaded.ManualMergedPairs[0].SecondaryId == "dev-bt", "ManualMergedPairs roundtrips through DeviceSettings");
        } finally {
            if (File.Exists(path)) File.Delete(path);
        }

        // WirelessLayout.ApplyManualMerges folds online+online (preferring direct 2.4G over SystemProvided BT)
        var t0 = new DateTime(2026, 12, 5, 1, 0, 0, DateTimeKind.Utc);
        var cards = new List<WirelessCard> {
            new WirelessCard { Id = "dev-24g", Name = "GPW", Kind = "mouse", Battery = new BatteryView { Name = "GPW", Percent = 77, Fresh = true, SystemProvided = false, ConfirmedAt = t0 } },
            new WirelessCard { Id = "dev-bt", Name = "GPW", Kind = "mouse", Battery = new BatteryView { Name = "GPW", Percent = 70, Fresh = true, SystemProvided = true, ConfirmedAt = t0.AddMinutes(1) } }
        };
        WirelessLayout.ApplyManualMerges(cards, pref);
        Check(cards.Count == 1 && cards[0].Id == "dev-24g" && cards[0].Battery.Percent == 77 && cards[0].MergedPartnerId == "dev-bt", "manual merge folds dual cards into primary preferring direct 2.4G reading");

        // When primary is offline/absent and secondary BT is online, secondary projects cleanly onto primary card
        var btOnly = new List<WirelessCard> {
            new WirelessCard { Id = "dev-bt", Name = "GPW 蓝牙", Kind = "mouse", Battery = new BatteryView { Name = "GPW 蓝牙", Percent = 68, Fresh = true, SystemProvided = true, ConfirmedAt = t0.AddMinutes(5) } }
        };
        WirelessLayout.ApplyManualMerges(btOnly, pref);
        Check(btOnly.Count == 1 && btOnly[0].Id == "dev-24g" && btOnly[0].Battery.Percent == 68, "offline primary + online secondary still presents unified primary card");

        // Self-pair malformed entry must never delete the only card
        var badPref = new AudioBindings();
        badPref.ManualMergedPairs.Add(new DeviceMergePair { PrimaryId = "dev-solo", SecondaryId = "dev-solo" });
        var soloCards = new List<WirelessCard> { new WirelessCard { Id = "dev-solo", Name = "Solo", Kind = "mouse", Battery = new BatteryView { Fresh = true, Percent = 90 } } };
        WirelessLayout.ApplyManualMerges(soloCards, badPref);
        Check(soloCards.Count == 1, "malformed self-merge pair never deletes card");

        // Merged history combines both streams while deduplicating ±1% dual-transport jitter within 60s and keeping unmerge separate
        var hStore = new BatteryHistoryStore();
        hStore.Record("dev-24g", 80, false, t0);
        hStore.Record("dev-bt", 79, false, t0.AddSeconds(20)); // ±1% jitter within 60s of primary -> suppressed
        hStore.Record("dev-bt", 76, false, t0.AddMinutes(30));
        hStore.Record("dev-24g", 72, false, t0.AddMinutes(60));
        var mergedHist = hStore.SnapshotMerged("dev-24g", "dev-bt", t0.AddHours(2), 24);
        Check(mergedHist.Count == 3 && mergedHist[0].Percent == 80 && mergedHist[1].Percent == 76 && mergedHist[2].Percent == 72, "SnapshotMerged interleaves dual-connection history while suppressing ±1% 60s jitter");
        Check(DeviceMergeHelper.UnmergeDevice(pref, "dev-24g") && pref.ManualMergedPairs.Count == 0, "UnmergeDevice restores separate connections");
        Check(hStore.Snapshot("dev-24g", t0.AddHours(2), 24).Count == 2 && hStore.Snapshot("dev-bt", t0.AddHours(2), 24).Count == 2, "unmerged history streams remain intact and separate");

        // Duplicate online pair suggestion + dismissal
        var dupCards = new List<WirelessCard> {
            new WirelessCard { Id = "m-24g", Name = "Viper V3 Pro 2.4G", Kind = "mouse", Battery = new BatteryView { Fresh = true, Percent = 80, SystemProvided = false } },
            new WirelessCard { Id = "m-bt", Name = "Viper V3 Pro Bluetooth", Kind = "mouse", Battery = new BatteryView { Fresh = true, Percent = 80, SystemProvided = true } }
        };
        var sug = DeviceMergeHelper.FindDuplicateOnlinePair(dupCards, pref);
        Check(sug != null && sug.PrimaryId == "m-24g" && sug.SecondaryId == "m-bt", "duplicate online detection suggests direct 2.4G as primary");
        DeviceMergeHelper.DismissPrompt(pref, sug.PromptKey);
        Check(DeviceMergeHelper.FindDuplicateOnlinePair(dupCards, pref) == null, "dismissed duplicate prompt does not re-trigger");
    }

    static void TestGamepadVibrationAndLowBatterySound(string outDir) {
        // 1. Gamepad vibration parameter clamping & safe motor zero-out
        var vibeCfg = new GamepadVibrationAlertSettings { Enabled = false, PulseCount = 99, IntensityPercent = 5, DurationMs = 50 };
        vibeCfg.Normalize();
        Check(vibeCfg.PulseCount == 5 && vibeCfg.IntensityPercent == 10 && vibeCfg.DurationMs == 100, "GamepadVibrationAlertSettings clamps out-of-range parameters safely");
        Check(GamepadVibrationEngine.ComputeMotorSpeed(100) == 65535 && GamepadVibrationEngine.ComputeMotorSpeed(50) > 32000, "ComputeMotorSpeed maps intensity percent to XInput ushort range");

        var events = new List<string>();
        using (var eng = new GamepadVibrationEngine(
            delegate(uint slot, ushort l, ushort r) { events.Add(slot + ":" + l + ":" + r); },
            delegate(int slot) { return slot == 0; })) {
            eng.ExecutePulsePatternSync(new GamepadVibrationAlertSettings { Enabled = true, PulseCount = 2, IntensityPercent = 60, DurationMs = 100 }, 10);
            Check(events.Count >= 4 && events[0].StartsWith("0:") && !events[0].EndsWith(":0:0"), "vibration emits motor pulse on connected XInput slot");
            Check(events[events.Count - 1] == "0:0:0", "vibration always guarantees final motor zero-stop");

            var disabledCfg = new GamepadVibrationAlertSettings { Enabled = false };
            var padItem = new BatteryAlertItem { DeviceKey = "pad-1", Kind = "gamepad", Provider = "xinput", Severity = BatteryAlertSeverity.Warning, Charging = false };
            Check(!GamepadVibrationEngine.ShouldVibrateForItem(padItem, disabledCfg), "disabled vibration never triggers");
            var enabledCfg = new GamepadVibrationAlertSettings { Enabled = true };
            Check(GamepadVibrationEngine.ShouldVibrateForItem(padItem, enabledCfg), "enabled vibration triggers on discharging gamepad Warning");
            padItem.Charging = true;
            Check(!GamepadVibrationEngine.ShouldVibrateForItem(padItem, enabledCfg), "charging gamepad never vibrates");
            var mouseItem = new BatteryAlertItem { DeviceKey = "m-1", Kind = "mouse", Provider = "logitech", Severity = BatteryAlertSeverity.Critical, Charging = false };
            Check(!GamepadVibrationEngine.ShouldVibrateForItem(mouseItem, enabledCfg), "non-gamepad low battery never vibrates controller");

            // Rapid double async start followed by immediate Dispose must not throw and must zero-stop motors
            Check(eng.TestVibrate(new GamepadVibrationAlertSettings { Enabled = true, PulseCount = 3, IntensityPercent = 80, DurationMs = 200 }), "first async vibration starts");
            Check(eng.TestVibrate(new GamepadVibrationAlertSettings { Enabled = true, PulseCount = 3, IntensityPercent = 50, DurationMs = 200 }), "rapid second async vibration supersedes cleanly");
        }
        Check(events.Count > 0 && events[events.Count - 1] == "0:0:0", "Dispose mid-pulse guarantees motors end at zero");

        // Idle Dispose never probes XInput slots when no pulse was active
        int idleProbes = 0;
        using (var idleEng = new GamepadVibrationEngine(
            delegate(uint slot, ushort l, ushort r) { idleProbes++; },
            delegate(int slot) { idleProbes++; return true; })) {
        }
        Check(idleProbes == 0, "idle GamepadVibrationEngine.Dispose performs zero XInput probes");

        // 2. Low-battery sound validation, custom WAV header check, and +5% hysteresis via BatteryNotifier
        string validWav = Path.Combine(outDir, "alert-ok-" + Guid.NewGuid().ToString("N") + ".wav");
        string badWav = Path.Combine(outDir, "alert-bad-" + Guid.NewGuid().ToString("N") + ".wav");
        try {
            byte[] wavBytes = new byte[44];
            wavBytes[0] = (byte)'R'; wavBytes[1] = (byte)'I'; wavBytes[2] = (byte)'F'; wavBytes[3] = (byte)'F';
            wavBytes[8] = (byte)'W'; wavBytes[9] = (byte)'A'; wavBytes[10] = (byte)'V'; wavBytes[11] = (byte)'E';
            File.WriteAllBytes(validWav, wavBytes);
            File.WriteAllText(badWav, "not-a-wave-file-at-all-padding-padding-padding-123456");
            Check(LowBatterySoundEngine.IsValidWavFile(validWav), "valid RIFF/WAVE file accepted");
            Check(!LowBatterySoundEngine.IsValidWavFile(badWav), "corrupt .wav header rejected");
            Check(!LowBatterySoundEngine.IsValidWavFile(@"\\192.0.2.1\share\alert.wav"), "UNC network WAV path rejected without SMB probe");
            Check(!LowBatterySoundEngine.IsValidWavFile(@"C:\bad|path\alert.wav"), "invalid Windows path chars rejected without throwing ArgumentException");
            Check(!LowBatterySoundEngine.IsValidWavFile(@"C:\bad:stream\alert.wav"), "colon-malformed path rejected without throwing NotSupportedException");
            Check(!LowBatterySoundEngine.IsValidWavFile(outDir + ".wav"), "non-existent/directory .wav rejected safely");

            var played = new List<string>();
            var soundEng = new LowBatterySoundEngine(delegate(string src, BatteryAlertSeverity sev) { played.Add(src + "|" + sev); });
            var pref = new AudioBindings {
                LowBatteryNotifications = true,
                WarningThreshold = 20,
                CriticalThreshold = 10,
                CriticalBatteryNotifications = true,
                LowBatterySoundAlert = new LowBatterySoundAlertSettings {
                    Enabled = true,
                    Mode = "custom_wav",
                    CustomWavPath = validWav,
                    TriggerAtWarning = true,
                    TriggerAtCritical = true
                }
            };
            var notifier = new BatteryNotifier(new LowBatteryPolicy());
            var mute = new NotificationMuteTracker();
            var t0 = new DateTime(2026, 12, 5, 2, 0, 0, DateTimeKind.Utc);

            // 18% discharging -> fires Warning sound once
            var v = new BatteryView { Name = "鼠标", Fresh = true, Percent = 18, Charging = false };
            var b1 = new BatteryAlertBatch();
            notifier.ObserveDevice("m1", "m1", "鼠标", v, true, pref, mute, t0, b1, "mouse", "logitech");
            soundEng.TriggerForBatch(b1, pref.LowBatterySoundAlert);
            Check(played.Count == 1 && played[0].EndsWith("|Warning"), "first 18% drop plays Warning sound");

            // Bouncing 22% -> 18% (still inside +5% hysteresis < 25%) does NOT replay sound
            v.Percent = 22;
            var b2 = new BatteryAlertBatch();
            notifier.ObserveDevice("m1", "m1", "鼠标", v, true, pref, mute, t0.AddMinutes(2), b2, "mouse", "logitech");
            v.Percent = 18;
            notifier.ObserveDevice("m1", "m1", "鼠标", v, true, pref, mute, t0.AddMinutes(3), b2, "mouse", "logitech");
            soundEng.TriggerForBatch(b2, pref.LowBatterySoundAlert);
            Check(played.Count == 1, "+5% hysteresis prevents sound spam on 22%->18% bounce");

            // Charging at 9% NEVER fires sound
            v.Percent = 9; v.Charging = true;
            var b3 = new BatteryAlertBatch();
            notifier.ObserveDevice("m1", "m1", "鼠标", v, true, pref, mute, t0.AddMinutes(4), b3, "mouse", "logitech");
            soundEng.TriggerForBatch(b3, pref.LowBatterySoundAlert);
            Check(played.Count == 1, "charging device never triggers low-battery sound");

            // Unplugged at 9% -> fires Critical sound
            v.Charging = false;
            var b4 = new BatteryAlertBatch();
            notifier.ObserveDevice("m1", "m1", "鼠标", v, true, pref, mute, t0.AddMinutes(5), b4, "mouse", "logitech");
            soundEng.TriggerForBatch(b4, pref.LowBatterySoundAlert);
            Check(played.Count == 2 && played[1].EndsWith("|Critical"), "discharging 9% plays Critical sound");
        } finally {
            if (File.Exists(validWav)) File.Delete(validWav);
            if (File.Exists(badWav)) File.Delete(badWav);
        }
    }

    static void TestDailyHabitBatteryEstimate2195(string outDir) {
        var t0 = new DateTime(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc);

        // 1. Typical 3-day user: 8h/day active (12%/day) + 1%/night standby over 56h (2.333 days), 62% remaining
        var threeDay = new List<BatteryHistoryPoint> {
            PtSeg(t0.AddHours(0), 100, false, true),
            PtSeg(t0.AddHours(4), 94, false, false),
            PtSeg(t0.AddHours(8), 88, false, false),
            PtSeg(t0.AddHours(24), 87, false, true),
            PtSeg(t0.AddHours(28), 81, false, false),
            PtSeg(t0.AddHours(32), 75, false, false),
            PtSeg(t0.AddHours(48), 74, false, true),
            PtSeg(t0.AddHours(52), 68, false, false),
            PtSeg(t0.AddHours(56), 62, false, false)
        };
        var dailySum = BatteryEstimate.Summarize(threeDay, 62, false, BatteryEstimate.ModeDaily);
        var activeSum = BatteryEstimate.Summarize(threeDay, 62, false, BatteryEstimate.ModeActive);
        Check(dailySum.EffectiveMode == BatteryEstimate.ModeDaily && !dailySum.UsedActiveFallback, "#2195: 56h history activates daily habit mode");
        Check(dailySum.DrainPerDay.HasValue && Math.Abs(dailySum.DrainPerDay.Value - (38.0 / (56.0 / 24.0))) < 0.15, "#2195: daily drain rate reflects actual daily consumption (~16.3%/day)");
        Check(dailySum.AverageActiveHoursPerDay.HasValue && dailySum.AverageActiveHoursPerDay.Value > 9.5 && dailySum.AverageActiveHoursPerDay.Value < 11.0, "#2195: computes average active hours per day");
        Check(dailySum.EstimatedDaysLeft.HasValue && dailySum.EstimatedDaysLeft.Value > 3.5 && dailySum.EstimatedDaysLeft.Value < 4.2, "#2195: 62% left predicts ~3.8 calendar days instead of 24h continuous drain");
        Check(activeSum.EffectiveMode == BatteryEstimate.ModeActive && activeSum.EstimatedHoursLeft.HasValue && activeSum.EstimatedHoursLeft.Value < 45.0, "#2195: active mode preserves continuous active-hour prediction (~41h)");
        Check(dailySum.EstimatedHoursLeft.Value > activeSum.EstimatedHoursLeft.Value * 2.0, "#2195: daily mode calendar ETA exceeds 24h continuous ETA for 8h/day user");
        Check(BatteryEstimate.FormatSummaryRemaining(dailySum).Contains("天"), "#2195: daily mode formats remaining in calendar days");
        Check(BatteryEstimate.FormatSummaryCompactRemaining(dailySum).EndsWith("天"), "#2195: compact daily ETA ends with 天");
        Check(BatteryEstimate.FormatSummaryDrainRate(dailySum).Contains("% / 天") && BatteryEstimate.FormatSummaryDrainRate(dailySum).Contains("日均用"), "#2195: daily drain summary displays %/day and average daily active hours");

        // 2. Short (< 20h) history gracefully falls back to active-use estimate without losing ETA
        var shortSpan = new List<BatteryHistoryPoint> {
            PtSeg(t0.AddHours(0), 100, false, true),
            PtSeg(t0.AddHours(4), 92, false, false),
            PtSeg(t0.AddHours(8), 84, false, false)
        };
        var fallbackSum = BatteryEstimate.Summarize(shortSpan, 84, false, BatteryEstimate.ModeDaily);
        Check(fallbackSum.EffectiveMode == BatteryEstimate.ModeActive && fallbackSum.UsedActiveFallback && fallbackSum.EstimatedHoursLeft.HasValue, "#2195: <20h history seamlessly falls back to active rate");
        Check(BatteryEstimate.FormatSummaryDrainRate(fallbackSum).Contains("不足 1 天"), "#2195: fallback rate clearly notes <1 day sample");

        // 3. Long continuous wired/charging stretch (> 12h) is subtracted so daily drain is not diluted
        var longWired = new List<BatteryHistoryPoint> {
            PtSeg(t0.AddHours(0), 100, true, true),
            PtSeg(t0.AddHours(48), 100, true, false), // 48h wired -> 36h excess subtracted
            PtSeg(t0.AddHours(49), 100, false, true),
            PtSeg(t0.AddHours(57), 80, false, false),
            PtSeg(t0.AddHours(73), 79, false, true),
            PtSeg(t0.AddHours(81), 60, false, false)  // total 81h - 36h = 45h (~1.875d), drop 40% -> ~21.3%/day
        };
        var wiredSum = BatteryEstimate.Summarize(longWired, 60, false, BatteryEstimate.ModeDaily);
        Check(wiredSum.EffectiveMode == BatteryEstimate.ModeDaily && wiredSum.DrainPerDay.HasValue && wiredSum.DrainPerDay.Value > 18.0 && wiredSum.DrainPerDay.Value < 26.0,
            "#2195: multi-day continuous charging does not dilute daily drain rate");

        // 4. Coarse 10%-step sensor oscillation across idle breaks does not inflate daily drain (including negative-first order)
        var idleWobble = new List<BatteryHistoryPoint> {
            PtSeg(t0.AddHours(0), 70, false, true),
            PtSeg(t0.AddHours(4), 70, false, false),
            PtSeg(t0.AddHours(20), 80, false, true), // +10% bounce first
            PtSeg(t0.AddHours(24), 80, false, false),
            PtSeg(t0.AddHours(40), 70, false, true), // -10% return -> path-independent net 0 standby drop
            PtSeg(t0.AddHours(44), 70, false, false)
        };
        double? wobPerDay, wobActive;
        Check(!BatteryEstimate.ComputeDailyUsage(idleWobble, out wobPerDay, out wobActive), "#2195: coarse +-10% idle wobble cancels out path-independently");

        // 4b. Huge (>72h) gap between two charging points must NOT be double-subtracted
        var chargeHugeGap = new List<BatteryHistoryPoint> {
            PtSeg(t0.AddHours(0), 100, true, true),
            PtSeg(t0.AddHours(80), 100, true, false), // 80h huge gap between charging points -> subtract 80h once, not 80 + 68
            PtSeg(t0.AddHours(81), 100, false, true),
            PtSeg(t0.AddHours(89), 80, false, false),
            PtSeg(t0.AddHours(105), 80, false, true),
            PtSeg(t0.AddHours(113), 60, false, false) // effective span = 113 - 80 = 33h (1.375d), drop 40% -> ~29.1%/day
        };
        var chargeGapSum = BatteryEstimate.Summarize(chargeHugeGap, 60, false, BatteryEstimate.ModeDaily);
        Check(chargeGapSum.EffectiveMode == BatteryEstimate.ModeDaily && chargeGapSum.DrainPerDay.HasValue && chargeGapSum.DrainPerDay.Value > 25.0 && chargeGapSum.DrainPerDay.Value < 33.0,
            "#2195: >72h gap inside charging points is subtracted once without collapsing effectiveSpanHours");

        // 4c. Multi-day unnoticed charge (>12h) subtracts excess beyond 12h credit
        var longUnnoticedCharge = new List<BatteryHistoryPoint> {
            PtSeg(t0.AddHours(0), 60, false, true),
            PtSeg(t0.AddHours(8), 40, false, false),  // drop 20%
            PtSeg(t0.AddHours(56), 100, false, true), // 48h unnoticed charge -> 36h excess excluded
            PtSeg(t0.AddHours(64), 80, false, false)  // drop 20%; total 64 - 36 = 28h (1.167d), drop 40% -> ~34.3%/day
        };
        var unnotSum = BatteryEstimate.Summarize(longUnnoticedCharge, 80, false, BatteryEstimate.ModeDaily);
        Check(unnotSum.EffectiveMode == BatteryEstimate.ModeDaily && unnotSum.DrainPerDay.HasValue && unnotSum.DrainPerDay.Value > 30.0 && unnotSum.DrainPerDay.Value < 39.0,
            "#2195: long unnoticed charge (>12h) subtracts excess hours beyond overnight credit");

        // 5. DeviceSettings persistence, clone, legacy default and whitespace/malformed normalization
        Check(BatteryEstimate.NormalizeMode(" Active ") == BatteryEstimate.ModeActive, "#2195: NormalizeMode trims whitespace and ignores case");
        string cfgPath = Path.Combine(outDir, "battery-estimate-mode-2195.json");
        var pref = new AudioBindings();
        Check(pref.BatteryEstimateMode == "daily", "#2195: AudioBindings.BatteryEstimateMode defaults to daily");
        pref.BatteryEstimateMode = "active";
        DeviceSettings.SaveBindings(cfgPath, pref);
        var loaded = DeviceSettings.LoadBindings(cfgPath);
        Check(loaded.BatteryEstimateMode == "active" && loaded.Clone().BatteryEstimateMode == "active", "#2195: active mode round-trips and clones cleanly");
        string legacyJson = File.ReadAllText(cfgPath).Replace("\"BatteryEstimateMode\":\"active\",", "").Replace(",\"BatteryEstimateMode\":\"active\"", "");
        File.WriteAllText(cfgPath, legacyJson);
        Check(DeviceSettings.LoadBindings(cfgPath).BatteryEstimateMode == "daily", "#2195: legacy JSON without BatteryEstimateMode defaults to daily");
        loaded.BatteryEstimateMode = "unknown_mode";
        DeviceSettings.SaveBindings(cfgPath, loaded);
        Check(DeviceSettings.LoadBindings(cfgPath).BatteryEstimateMode == "daily", "#2195: malformed BatteryEstimateMode normalizes to daily");

        // 6. Live ControlCenter Settings UI exposes BatteryEstimateModeRow & segments
        var prevPref = DeviceSettings.Current;
        try {
            DeviceSettings.UseTransientConfiguration(new AudioBindings { BatteryEstimateMode = "daily", RememberReadings = false, ReducedMotion = true });
            using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot(); }, delegate(int s) { return null; })) {
                using (var cc = new ControlCenterForm(owner, ControlCenterPage.Settings, delegate(string s) { }, delegate(string s) { })) {
                    var unused = cc.Handle;
                    Check(cc.Controls.Find("BatteryEstimateModeRow", true).Length == 1, "#2195: Control Center Settings renders BatteryEstimateModeRow");
                    Check(cc.Controls.Find("BatteryEstimateModeSegments", true).Length == 1, "#2195: Control Center Settings renders BatteryEstimateModeSegments");
                }
                owner.ExitThread();
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prevPref);
        }
    }

    static void TestApproximateLowThresholdAndChargingBolts(string outDir) {
        // 1. Coarse 4-level approximate devices (0/33/67/100) lift warning floor to 34% without triggering critical
        var approx33 = new BatteryView { Name = "CoarsePad", Percent = 33, Fresh = true, Approximate = true };
        var approx67 = new BatteryView { Name = "CoarsePad", Percent = 67, Fresh = true, Approximate = true };
        var exact33 = new BatteryView { Name = "PreciseMouse", Percent = 33, Fresh = true, Approximate = false };
        var spike33 = new BatteryView { Name = "SpikeMouse", Percent = 33, Fresh = true, Approximate = true, ExternalChargeSpike = true };

        Check(ThemePalette.IsLow(approx33, 20), "coarse 33% approximate reading is marked low under default 20% threshold");
        Check(!ThemePalette.IsLow(approx67, 20), "coarse 67% approximate reading is not marked low");
        Check(!ThemePalette.IsLow(exact33, 20), "exact 33% reading is not marked low under 20% threshold");
        Check(!ThemePalette.IsLow(spike33, 20), "external charge spike reading is excluded from 34% low-battery lift");

        var notifier = new BatteryNotifier(new LowBatteryPolicy());
        var pref = new AudioBindings { LowBatteryNotifications = true, CriticalBatteryNotifications = true, WarningThreshold = 20, CriticalThreshold = 10 };
        var batch = new BatteryAlertBatch();
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var sevApprox = notifier.ObserveDevice("gp-1", "gp-1", "CoarsePad", approx33, true, pref, null, now, batch, "gamepad", "xinput");
        Check(sevApprox == BatteryAlertSeverity.Warning, "coarse 33% triggers Warning rather than Critical or silent");
        Check(batch.Items.Count == 1 && batch.Items[0].Kind == "gamepad" && batch.Items[0].Provider == "xinput" && batch.Items[0].Approximate,
            "BatteryAlertItem preserves Wave A3 Kind/Provider metadata alongside 34% coarse warning");

        var batchExact = new BatteryAlertBatch();
        var sevExact = notifier.ObserveDevice("ms-1", "ms-1", "PreciseMouse", exact33, true, pref, null, now, batchExact, "mouse", "logitech");
        Check(sevExact == BatteryAlertSeverity.None && batchExact.Items.Count == 0, "precise 33% device stays silent under 20% threshold");

        // 2. #2229: TWS inline taskbar pill draws distinct charging lightning bolts for LeftCharging / RightCharging
        var engineNoCharge = new MicroAnimationController();
        var engineCharge = new MicroAnimationController();
        var itemNoCharge = new TaskbarOverlayRenderer.Item {
            Id = "buds-1", Name = "AirPods", Kind = "earbuds", Percent = 75, Fresh = true, Charging = false,
            Buds = new WirelessBudsInfo { Left = 80, Right = 75, LeftCharging = false, RightCharging = false }
        };
        var itemCharge = new TaskbarOverlayRenderer.Item {
            Id = "buds-1", Name = "AirPods", Kind = "earbuds", Percent = 75, Fresh = true, Charging = true,
            Buds = new WirelessBudsInfo { Left = 80, Right = 75, LeftCharging = true, RightCharging = true }
        };
        engineNoCharge.ResetImmediate(new List<TaskbarOverlayRenderer.Item> { itemNoCharge }, "native", true, "standard", "inline");
        engineCharge.ResetImmediate(new List<TaskbarOverlayRenderer.Item> { itemCharge }, "native", true, "standard", "inline");
        var backdrop = BackdropColorSampler.FromSolidColor(Color.FromArgb(24, 26, 30));
        using (var bmpPlain = new Bitmap(100, 28, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
        using (var bmpChg = new Bitmap(100, 28, System.Drawing.Imaging.PixelFormat.Format32bppPArgb)) {
            using (var g1 = Graphics.FromImage(bmpPlain))
                engineNoCharge.PaintHorizontalTaskbarPill(g1, new RectangleF(0, 0, 100, 28), "native", "tricolor", true, backdrop, "card", 100, 1000L, 0f, 0f, null, null, "standard", "inline");
            using (var g2 = Graphics.FromImage(bmpChg))
                engineCharge.PaintHorizontalTaskbarPill(g2, new RectangleF(0, 0, 100, 28), "native", "tricolor", true, backdrop, "card", 100, 1000L, 0f, 0f, null, null, "standard", "inline");
            int diffPx = 0;
            for (int y = 0; y < 28; y++) for (int x = 0; x < 100; x++) if (bmpPlain.GetPixel(x, y) != bmpChg.GetPixel(x, y)) diffPx++;
            Check(diffPx > 20, "#2229: TWS inline taskbar pill renders visible charging bolt indicators when earbuds are charging");
        }
    }

    static void TestBatteryNotifierLabelApproxAndBoundedTrack() {
        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var pref = new AudioBindings { LowBatteryNotifications = true, CriticalBatteryNotifications = true, ChargingNotifications = true, WarningThreshold = 20, CriticalThreshold = 10 };
        var notifier = new BatteryNotifier(new LowBatteryPolicy());
        Check(!notifier.IsMuted(null, pref, null, t0), "IsMuted tolerates null deviceKey");

        var batchBlank = new BatteryAlertBatch();
        var viewLow = new BatteryView { Name = "   ", Percent = 8, Fresh = true, Charging = false };
        var sev = notifier.ObserveDevice("blank-dev", "blank-dev", "   ", viewLow, true, pref, null, t0, batchBlank);
        Check(sev == BatteryAlertSeverity.Critical && batchBlank.CriticalMessages.Count == 1 && batchBlank.CriticalMessages[0].StartsWith("无线设备剩余"), "blank displayLabel falls back to 无线设备");
        Check(batchBlank.LowBatteryLatchChanged, "critical latch change marks LowBatteryLatchChanged");

        var batchApproxCharge = new BatteryAlertBatch();
        var approxOff = new BatteryView { Name = "Rough Mouse", Percent = 67, Fresh = true, Approximate = true, Charging = false };
        var approxOn = new BatteryView { Name = "Rough Mouse", Percent = 67, Fresh = true, Approximate = true, Charging = true };
        notifier.ObserveDevice("approx-chg", "approx-chg", "Rough Mouse", approxOff, true, pref, null, t0, batchApproxCharge);
        var chgSev = notifier.ObserveDevice("approx-chg", "approx-chg", "Rough Mouse", approxOn, true, pref, null, t0.AddSeconds(10), batchApproxCharge);
        Check(chgSev == BatteryAlertSeverity.StartedCharging && batchApproxCharge.ChargingStartedMessages.Count == 1 && batchApproxCharge.ChargingStartedMessages[0].Contains("约67%"), "StartedCharging discloses approximate reading with 约 prefix");

        // Bounded charging-state map survives >600 transient device IDs without unbounded growth.
        for (int i = 0; i < 600; i++) {
            notifier.ObserveDevice("ephemeral-" + i, "ephemeral-" + i, "Dev", new BatteryView { Name = "Dev", Percent = 80, Fresh = true, Charging = false }, true, pref, null, t0, null);
        }
        var field = typeof(BatteryNotifier).GetField("lastChargingState", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var map = (System.Collections.IDictionary)field.GetValue(notifier);
        Check(map.Count <= 512, "lastChargingState map stays bounded across ephemeral device churn: " + map.Count);

        // C0/C1 control chars, Bidi overrides, line separators, and lone surrogates are stripped while preserving valid surrogate pairs.
        Check(notifier.ObserveDevice("   ", null, "Mouse", viewLow, true, pref, null, t0, null) == BatteryAlertSeverity.None,
            "whitespace-only latchKey is safely ignored");
        var batchSan = new BatteryAlertBatch();
        var viewSan = new BatteryView { Name = "Fallback\u202EName", Percent = 7, Fresh = true, Charging = false };
        var sevSan = notifier.ObserveDevice("san-dev-1", "san-dev-1", "Mouse\r\n\u0085\u202E\u2066\u200F\u061C\u2028\uD800\uD83D\uDD0B", viewSan, true, pref, null, t0, batchSan);
        Check(sevSan == BatteryAlertSeverity.Critical && batchSan.Items.Count == 1
            && batchSan.Items[0].DisplayName == "Mouse\uD83D\uDD0B"
            && batchSan.CriticalMessages[0].StartsWith("Mouse\uD83D\uDD0B剩余"),
            "ObserveDevice strips C0/C1/Bidi/lone surrogates while preserving valid emoji surrogate pairs");

        var batchFallback = new BatteryAlertBatch();
        var sevFallback = notifier.ObserveDevice("san-dev-2", "san-dev-2", "\r\n\u202E\u200F", viewSan, true, pref, null, t0, batchFallback);
        Check(sevFallback == BatteryAlertSeverity.Critical && batchFallback.Items.Count == 1
            && batchFallback.Items[0].DisplayName == "FallbackName",
            "control/Bidi-only displayLabel falls back to sanitized view.Name");

        var batchFull = new BatteryAlertBatch();
        var prefFull = new AudioBindings { FullChargeNotifications = true, ChargingNotifications = true };
        notifier.ObserveDevice("san-full", "san-full", "Headset\u202E\tPro", new BatteryView { Name = "Headset", Percent = 90, Fresh = true, Charging = true }, true, prefFull, null, t0, batchFull);
        var sevFull = notifier.ObserveDevice("san-full", "san-full", "Headset\u202E\tPro", new BatteryView { Name = "Headset", Percent = 100, Fresh = true, Charging = true }, true, prefFull, null, t0.AddMinutes(1), batchFull);
        Check(sevFull == BatteryAlertSeverity.FullCharge && batchFull.FullChargeMessages.Count == 1
            && batchFull.FullChargeMessages[0] == "HeadsetPro",
            "FullChargeMessages receives sanitized displayLabel");
    }

    static void TestHistoryFileHardeningAndCapacity(string outDir) {
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        string dir = Path.Combine(outDir, "history-hardening-" + Guid.NewGuid().ToString("N"));
        string realDir = Path.Combine(dir, "real");
        string juncDir = Path.Combine(dir, "junc");
        Directory.CreateDirectory(realDir);

        // 1. Worst-case capacity (64 devices x 300 points) fits within MaxFileBytes and round-trips through LoadFromFile.
        var fullStore = new BatteryHistoryStore();
        DateTime start = now.AddDays(-6);
        for (int d = 0; d < BatteryHistoryStore.MaxDevices; d++) {
            string id = "device-" + d.ToString("x24");
            for (int p = 0; p < BatteryHistoryStore.MaxPointsPerDevice; p++) {
                fullStore.Record(id, (p * 7 + d) % 101, (p % 5) == 0, start.AddMinutes(p * 25));
            }
        }
        string fullJson = fullStore.EncodeJson(now);
        int fullBytes = System.Text.Encoding.UTF8.GetByteCount(fullJson);
        Check(fullBytes > 512 * 1024 && fullBytes <= BatteryHistoryStore.MaxFileBytes,
            "full-capacity history (" + fullBytes + " B) exceeds legacy 512 KB cap yet fits within MaxFileBytes");
        string fullPath = Path.Combine(realDir, "full-history.json");
        File.WriteAllText(fullPath, fullJson);
        var loadedFull = new BatteryHistoryStore();
        Check(loadedFull.LoadFromFile(fullPath, now), "LoadFromFile restores full-capacity 64x300 history");
        Check(loadedFull.Snapshot("device-" + (BatteryHistoryStore.MaxDevices - 1).ToString("x24"), now).Count == BatteryHistoryStore.MaxPointsPerDevice,
            "restored full-capacity store retains all 300 points for 64th device");

        // 2. UNC and control-char paths fail closed; an ancestor junction (moved AppData) still loads.
        var guardStore = new BatteryHistoryStore();
        Check(!guardStore.LoadFromFile(@"\\192.0.2.1\share\history.json", now), "LoadFromFile rejects UNC path");
        Check(!guardStore.LoadFromFile(fullPath + "\0", now), "LoadFromFile rejects NUL control characters");
        Check(!guardStore.LoadFromFile(fullPath + "\n", now), "LoadFromFile rejects trailing newline control characters");

        using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + juncDir + "\" \"" + realDir + "\"") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })) {
            Check(mk != null && mk.WaitForExit(5000) && mk.ExitCode == 0, "create BatteryHistory ancestor junction fixture");
        }
        try {
            string viaJunction = Path.Combine(juncDir, "full-history.json");
            Check(guardStore.LoadFromFile(viaJunction, now), "LoadFromFile still loads history through an ancestor directory junction");
        } finally {
            try { if (Directory.Exists(juncDir)) Directory.Delete(juncDir, false); }
            catch (IOException ex) { SafeDiagnostic.Transition("battery_history", "test_cleanup:" + ex.GetType().Name); }
        }
    }

    static void TestHistoryOverflowBoundsSanitizationAndClockGuards() {
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        long nowMs = BatteryHistoryStore.ToUnixMs(now);

        // 1. LoadJson rejects TimestampSec values that would overflow long * 1000L and wrap into valid range.
        long wrapSec = 18446744073709552L + (nowMs / 1000L) - 60L;
        string wrappedJson = "{\"schema\":1,\"devices\":[{\"id\":\"wrap-dev\",\"points\":[{\"t\":0,\"c\":77,\"ts\":" + wrapSec + "}]}]}";
        var wrapStore = new BatteryHistoryStore();
        Check(wrapStore.LoadJson(wrappedJson, now) && wrapStore.Snapshot("wrap-dev", now).Count == 0,
            "LoadJson rejects TimestampSec overflow wrapping into current epoch");

        // 2. FromUnixMs clamps extreme timestamps without throwing ArgumentOutOfRangeException.
        Check(BatteryHistoryStore.FromUnixMs(long.MinValue) == DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc)
            && BatteryHistoryStore.FromUnixMs(long.MaxValue) == DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc),
            "FromUnixMs clamps out-of-range Unix milliseconds safely");

        // 3. NormalizeKey & LoadFromFile reject Bidi controls, line separators, lone surrogates, and mixed-slash UNC while preserving ZWNJ/ZWJ.
        Check(BatteryHistoryStore.NormalizeKey("dev\u202E1") == null
            && BatteryHistoryStore.NormalizeKey("dev\u061C1") == null
            && BatteryHistoryStore.NormalizeKey("dev\u20281") == null
            && BatteryHistoryStore.NormalizeKey("dev\uD8001") == null
            && BatteryHistoryStore.NormalizeKey("dev\u200C\u200D1") == "dev\u200C\u200D1",
            "NormalizeKey rejects Bidi controls, line separators, and lone surrogates while allowing ZWNJ/ZWJ");
        Check(!wrapStore.LoadFromFile(@"\/192.0.2.1\share\history.json", now)
            && !wrapStore.LoadFromFile(@"/\192.0.2.1/share/history.json", now)
            && !wrapStore.LoadFromFile("C:\\temp\\h\u202E.json", now),
            "LoadFromFile rejects mixed-slash UNC and Bidi-spoofed paths");

        // 4. Record tolerates -5s NTP clock skew while rejecting >5s rollbacks, and preserves pendingSessionStart across deduped heartbeats.
        var skewStore = new BatteryHistoryStore();
        Check(skewStore.Record("skew-dev", 80, false, now), "initial skew point records");
        Check(skewStore.Record("skew-dev", 79, false, now.AddSeconds(-3)), "minor -3s NTP backward skew is clamped and recorded");
        Check(!skewStore.Record("skew-dev", 78, false, now.AddSeconds(-10)), "rollback beyond -5s is rejected");
        var skewSnap = skewStore.Snapshot("skew-dev", now.AddMinutes(1));
        Check(skewSnap.Count == 2 && skewSnap[1].TimestampMs == skewSnap[0].TimestampMs,
            "NTP-clamped sample preserves monotonic timestamp order");

        string restartJson = skewStore.EncodeJson(now.AddMinutes(1));
        string unicodePath = Path.Combine(Path.GetTempPath(), "myfinder-history-\u200C\u200D-" + Guid.NewGuid().ToString("N") + ".json");
        try {
            File.WriteAllText(unicodePath, restartJson);
            var unicodeStore = new BatteryHistoryStore();
            using (var sharedHold = new FileStream(unicodePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) {
                Check(unicodeStore.LoadFromFile(unicodePath, now.AddMinutes(5))
                    && unicodeStore.Snapshot("skew-dev", now.AddMinutes(5)).Count == 2,
                    "LoadFromFile preserves history from paths containing ZWNJ and ZWJ even while shared-open");
            }
        } finally {
            if (File.Exists(unicodePath)) File.Delete(unicodePath);
        }
        var restarted = new BatteryHistoryStore();
        Check(restarted.LoadJson(restartJson, now.AddMinutes(5)), "restarted store loads persisted history");
        Check(!restarted.Record("skew-dev", 79, false, now.AddMinutes(5)), "deduped heartbeat <15m after restart returns false");
        Check(restarted.Record("skew-dev", 78, false, now.AddMinutes(20)), "first real post-restart point >=15m records");
        var restartSnap = restarted.Snapshot("skew-dev", now.AddMinutes(21));
        Check(restartSnap.Count == 3 && restartSnap[2].IsSegmentStart,
            "deduped heartbeat does not prematurely consume pendingSessionStart");

        // 5. DrainRatePerHour and LastChargedUtc ignore TimestampMs <= 0 corrupted points.
        var badPts = new List<BatteryHistoryPoint> {
            new BatteryHistoryPoint { TimestampMs = 0, Percent = 95, Charging = true },
            new BatteryHistoryPoint { TimestampMs = -1000, Percent = 90, Charging = false }
        };
        Check(!BatteryEstimate.LastChargedUtc(badPts).HasValue && !BatteryEstimate.DrainRatePerHour(badPts).HasValue,
            "LastChargedUtc and DrainRatePerHour ignore non-positive timestamps");

        // 6. Duration & drain formatters guard NaN, Infinity, <=0, and huge double overflow; FormatLastCharged normalizes Local Kind.
        Check(BatteryEstimate.FormatRemaining(double.NaN, false, 50) == "样本收集中"
            && BatteryEstimate.FormatRemaining(double.PositiveInfinity, false, 50) == "样本收集中"
            && BatteryEstimate.FormatRemaining(-5.0, false, 50) == "样本收集中"
            && !BatteryEstimate.FormatRemaining(1e12, false, 50).Contains("-"),
            "FormatRemaining handles NaN, Infinity, <=0, and huge values without overflow");
        Check(BatteryEstimate.FormatShortRemaining(double.NaN, false, 50) == null
            && BatteryEstimate.FormatShortRemaining(0.0, false, 50) == null
            && !BatteryEstimate.FormatShortRemaining(1e12, false, 50).Contains("-"),
            "FormatShortRemaining handles NaN, <=0, and huge values safely");
        Check(!BatteryEstimate.FormatCompactRemaining(1e12).Contains("-")
            && BatteryEstimate.FormatDrainRate(double.NaN) == "样本收集中"
            && BatteryEstimate.FormatDrainRate(-1.0) == "样本收集中",
            "FormatCompactRemaining and FormatDrainRate guard overflow and invalid numbers");
        Check(BatteryEstimate.FormatLastCharged(now.AddMinutes(-2).ToLocalTime(), now) == "刚刚",
            "FormatLastCharged normalizes Local DateTimeKind consistently against UTC now");

        // 7. NotificationMuteTracker validates <=0 durations and clamps extreme durations safely.
        var mute = new NotificationMuteTracker();
        mute.Mute("mute-dev", TimeSpan.FromMinutes(30), now);
        mute.Mute("mute-dev", TimeSpan.Zero, now);
        Check(!mute.IsMuted("mute-dev", now), "Mute with zero/non-positive duration clears mute instead of leaving stale entry");
        mute.Mute("mute-max", TimeSpan.MaxValue, now);
        Check(mute.IsMuted("mute-max", now) && mute.StatusLabel("mute-max", now) == "本次会话已静音",
            "Mute clamps TimeSpan.MaxValue safely to session mute without overflow");
        mute.Mute("mute-long", TimeSpan.FromDays(365 * 5000), now);
        string longLabel = mute.StatusLabel("mute-long", now);
        Check(longLabel != null && !longLabel.Contains("-"), "StatusLabel clamps multi-millennium durations without int overflow");

        var fn = typeof(BatteryHistoryStore).GetMethod("GetFinalPathNameByHandle", BindingFlags.NonPublic | BindingFlags.Static);
        var dllAttr = (System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute)Attribute.GetCustomAttribute(
            fn, typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute));
        Check(dllAttr != null && dllAttr.Paths == System.Runtime.InteropServices.DllImportSearchPath.System32,
            "BatteryHistoryStore kernel32 P/Invoke restricts DLL search order to System32");
    }

    static BatteryHistoryPoint PtSeg(DateTime utc, int pct, bool chg, bool segStart) {
        return new BatteryHistoryPoint {
            TimestampMs = BatteryHistoryStore.ToUnixMs(utc),
            TimestampSec = BatteryHistoryStore.ToUnixMs(utc) / 1000L,
            Percent = pct,
            Charging = chg,
            IsSegmentStart = segStart
        };
    }

    static void TestBatteryHealthAnalyzerAndDailySummary() {
        var now = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        var daily = new BatteryDailySummaryStore();
        for (int d = 6; d >= 0; d--) {
            DateTime day = now.AddDays(-d);
            daily.RecordSample("dev-a", 90, false, day.AddHours(-2));
            daily.RecordSample("dev-a", 84, false, day);
            if (d == 3) daily.RecordSample("dev-a", 85, true, day.AddMinutes(30));
        }
        var recent7 = daily.GetRecentDays("dev-a", now, 7);
        Check(recent7.Count == 7, "BatteryDailySummaryStore retains 7 daily rollup rows");

        var hist = new BatteryHistoryStore();
        hist.Record("dev-a", 90, false, now.AddHours(-6));
        hist.Record("dev-a", 88, false, now.AddHours(-5));
        hist.Record("dev-a", 86, false, now.AddHours(-4));
        hist.Record("dev-a", 84, false, now.AddHours(-3));
        hist.Record("dev-a", 50, false, now.AddHours(-2)); // abnormal 34%/h drop spike

        var inputs = new List<DeviceHealthInput> {
            new DeviceHealthInput { DeviceId = "dev-a", Name = "Pro Mouse", Kind = "mouse", CurrentPercent = 50, Online = true }
        };
        var report = BatteryHealthAnalyzer.Analyze(inputs, hist, daily, now, 7);
        Check(report.Devices.Count == 1 && report.Devices[0].ChargeCount >= 1, "BatteryHealthAnalyzer counts charging events");
        Check(report.Devices[0].HasAnomaly && report.AnomalyCount == 1, "BatteryHealthAnalyzer flags abnormal drain spike");
        string summary = BatteryHealthAnalyzer.FormatTextSummary(report);
        Check(summary.Contains("Pro Mouse") && summary.Contains("MyFinder"), "BatteryHealthAnalyzer formats readable text summary");

        var roundtrip = new BatteryDailySummaryStore();
        string tmpPath = Path.Combine(Path.GetTempPath(), "mf-daily-test-" + Guid.NewGuid().ToString("N") + ".json");
        try {
            File.WriteAllText(tmpPath, daily.EncodeJson());
            roundtrip.LoadFromFile(tmpPath);
            Check(roundtrip.GetRecentDays("dev-a", now, 30).Count == 7, "BatteryDailySummaryStore JSON roundtrips cleanly");
        } finally {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch (IOException) { /* cleanup */ }
        }
    }

    static void TestWp02FirstDayEstimateJitterAndClamp() {
        var t0 = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);
        // First day: 35 minutes, 3% net drop -> estimate is available (old 1h / 5% gate hid it).
        var firstDay = new List<BatteryHistoryPoint> { Pt(t0, 80, false), Pt(t0.AddMinutes(35), 77, false) };
        var rate = BatteryEstimate.DrainRatePerHour(firstDay);
        Check(rate.HasValue && Math.Abs(rate.Value - (3.0 / (35.0 / 60.0))) < 0.01, "WP-02: 35m + 3% drop yields first-day drain rate");
        Check(BatteryEstimate.Summarize(firstDay, 77, false).EstimatedHoursLeft.HasValue, "WP-02: first-day summary shows an ETA");
        Check(BatteryEstimate.MinDurationHours == 0.5 && BatteryEstimate.MinDropPercent == 2.0, "WP-02: gate is 30 minutes and 2% net drop");
        Check(!BatteryEstimate.DrainRatePerHour(new List<BatteryHistoryPoint> { Pt(t0, 80, false), Pt(t0.AddMinutes(25), 70, false) }).HasValue, "WP-02: 25m of discharge stays below the gate");

        // Non-charging jitter 80->79->80->79 is a net 1% drop, never 2%.
        var jitter = new List<BatteryHistoryPoint> {
            Pt(t0, 80, false), Pt(t0.AddMinutes(20), 79, false), PtSeg(t0.AddMinutes(40), 80, false, true), Pt(t0.AddMinutes(60), 79, false)
        };
        Check(!BatteryEstimate.DrainRatePerHour(jitter).HasValue, "WP-02: 80->79->80->79 jitter is counted as 1% net, not 2%");
        var jitterLong = new List<BatteryHistoryPoint> {
            Pt(t0, 80, false), Pt(t0.AddMinutes(30), 78, false), PtSeg(t0.AddMinutes(60), 80, false, true), Pt(t0.AddMinutes(90), 77, false)
        };
        var jr = BatteryEstimate.DrainRatePerHour(jitterLong);
        Check(jr.HasValue && Math.Abs(jr.Value - 3.0) < 0.01, "WP-02: 80->78->80->77 nets to 3% over 1h, not 5%");
        // A genuine unnoticed charge (>15%) still resets jitter netting.
        var charged = new List<BatteryHistoryPoint> {
            Pt(t0, 60, false), Pt(t0.AddHours(1), 57, false), Pt(t0.AddHours(2), 95, false), Pt(t0.AddHours(3), 92, false)
        };
        var cr = BatteryEstimate.DrainRatePerHour(charged);
        Check(cr.HasValue && Math.Abs(cr.Value - 3.0) < 0.01, "WP-02: real recharge jump does not offset later drain");

        // Clamp to [0.5h, 45 days].
        Check(BatteryEstimate.ClampEstimateHours(0.1) == 0.5, "WP-02: ETA below 30 minutes clamps to 0.5h");
        Check(BatteryEstimate.ClampEstimateHours(24.0 * 400) == 45.0 * 24.0, "WP-02: ETA above 45 days clamps to 45 days");
        Check(!BatteryEstimate.ClampEstimateHours(Double.NaN).HasValue && !BatteryEstimate.ClampEstimateHours(-1).HasValue, "WP-02: invalid ETA stays empty");
        var slow = new List<BatteryHistoryPoint> { Pt(t0, 100, false), Pt(t0.AddHours(70), 98, false) };
        var slowSum = BatteryEstimate.Summarize(slow, 98, false);
        Check(slowSum.EstimatedHoursLeft.HasValue && slowSum.EstimatedHoursLeft.Value == 45.0 * 24.0, "WP-02: absurdly long ETA is capped at 45 days");
        var fast = new List<BatteryHistoryPoint> { Pt(t0, 60, false), Pt(t0.AddMinutes(30), 10, false) };
        var fastSum = BatteryEstimate.Summarize(fast, 1, false);
        Check(fastSum.EstimatedHoursLeft.HasValue && fastSum.EstimatedHoursLeft.Value == 0.5, "WP-02: tiny ETA is floored at 30 minutes");
        Check(BatteryEstimate.ReportTitle == "电池续航与耗电统计", "WP-02: report title is 电池续航与耗电统计");
    }

    static void TestWp02CycleDedupePersistenceResumeAndQuiet(string outDir) {
        var t0 = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var pref = new AudioBindings { LowBatteryNotifications = true, CriticalBatteryNotifications = true, WarningThreshold = 20, CriticalThreshold = 10 };
        Func<int, bool, DateTime, BatteryView> V = delegate(int pct, bool chg, DateTime at) {
            return new BatteryView { Name = "鼠标", Fresh = true, Percent = pct, Charging = chg, ConfirmedAt = at };
        };

        // 1. Same discharge cycle: 9 -> 15 (latch hysteresis rearm) -> 9 must not re-alert any channel.
        var n = new BatteryNotifier(new LowBatteryPolicy());
        var b = new BatteryAlertBatch();
        Check(n.ObserveDevice("m", "m", "鼠标", V(9, false, t0), true, pref, null, t0, b) == BatteryAlertSeverity.Critical, "WP-02: first 9% fires critical");
        n.ObserveDevice("m", "m", "鼠标", V(15, false, t0.AddMinutes(1)), true, pref, null, t0.AddMinutes(1), new BatteryAlertBatch());
        Check(!n.CriticalPolicy.IsLatched("m"), "WP-02: 15% rearms the raw critical latch");
        var b2 = new BatteryAlertBatch();
        n.ObserveDevice("m", "m", "鼠标", V(9, false, t0.AddMinutes(2)), true, pref, null, t0.AddMinutes(2), b2);
        Check(b2.Items.Count == 0 && b2.CriticalMessages.Count == 0 && b2.WarningMessages.Count == 0, "WP-02: bounce within one cycle produces no batch item (sound/vibration/toast/webhook all silent)");
        n.ObserveDevice("m", "m", "鼠标", V(19, false, t0.AddMinutes(3)), true, pref, null, t0.AddMinutes(3), new BatteryAlertBatch());
        var b3 = new BatteryAlertBatch();
        n.ObserveDevice("m", "m", "鼠标", V(18, false, t0.AddMinutes(4)), true, pref, null, t0.AddMinutes(4), b3);
        Check(b3.Items.Count == 0, "WP-02: warning is not re-sent after critical in the same cycle");
        // Charging ends the cycle; next discharge alerts again.
        n.ObserveDevice("m", "m", "鼠标", V(40, true, t0.AddMinutes(30)), true, pref, null, t0.AddMinutes(30), new BatteryAlertBatch());
        Check(n.CycleFiredMask("m") == 0, "WP-02: charging resets the discharge cycle");
        var b4 = new BatteryAlertBatch();
        Check(n.ObserveDevice("m", "m", "鼠标", V(9, false, t0.AddHours(5)), true, pref, null, t0.AddHours(5), b4) == BatteryAlertSeverity.Critical && b4.Items.Count == 1, "WP-02: new cycle after charging alerts again");
        // A clear rise of >= 15% above the cycle low without a charging flag also ends the cycle.
        n.ObserveDevice("m", "m", "鼠标", V(30, false, t0.AddHours(6)), true, pref, null, t0.AddHours(6), new BatteryAlertBatch());
        Check(n.CycleFiredMask("m") == 0, "WP-02: unnoticed recharge (>=15% above cycle low) ends the cycle");

        // 2. Persistence: restart in the same cycle does not re-fire critical; charging rise clears persisted state.
        string statePath = Path.Combine(outDir, "wp02-alert-state-" + Guid.NewGuid().ToString("N") + ".txt");
        try {
            var writes = new List<string>();
            var p1 = new BatteryNotifier(new LowBatteryPolicy());
            p1.EnablePersistence(statePath, delegate(string path, string text) { writes.Add(text); File.WriteAllText(path, text); });
            p1.ObserveDevice("device-abc", "device-abc", "键盘", V(8, false, t0), true, pref, null, t0, new BatteryAlertBatch());
            Check(writes.Count >= 1 && File.ReadAllText(statePath).Contains("c|device-abc=1") && File.ReadAllText(statePath).Contains("f|device-abc=3,8"), "WP-02: critical latch and cycle record are written to disk");
            int before = writes.Count;
            p1.ObserveDevice("device-abc", "device-abc", "键盘", V(8, false, t0.AddMinutes(1)), true, pref, null, t0.AddMinutes(1), new BatteryAlertBatch());
            Check(writes.Count == before, "WP-02: unchanged state is not rewritten every poll");

            var p2 = new BatteryNotifier(new LowBatteryPolicy());
            p2.EnablePersistence(statePath, delegate(string path, string text) { File.WriteAllText(path, text); });
            Check(p2.CriticalPolicy.IsLatched("device-abc") && p2.CycleFiredMask("device-abc") == 3, "WP-02: restart restores critical latch from disk");
            var pb = new BatteryAlertBatch();
            p2.ObserveDevice("device-abc", "device-abc", "键盘", V(7, false, t0.AddMinutes(10)), true, pref, null, t0.AddMinutes(10), pb);
            Check(pb.Items.Count == 0, "WP-02: restarted app does not re-bombard the same discharge cycle");
            p2.ObserveDevice("device-abc", "device-abc", "键盘", V(50, true, t0.AddHours(2)), true, pref, null, t0.AddHours(2), new BatteryAlertBatch());
            Check(!File.ReadAllText(statePath).Contains("device-abc"), "WP-02: charging recovery clears the persisted latch");

            var junk = new BatteryNotifier(new LowBatteryPolicy());
            junk.RestoreState("c|bad key=1\nf|ok-key=9\nc|ok2=2\nf|x=1,500\nf|good=1,12\n" + new string('z', 300));
            Check(!junk.CriticalPolicy.IsLatched("bad key") && junk.CycleFiredMask("ok-key") == 0 && !junk.CriticalPolicy.IsLatched("ok2") && junk.CycleFiredMask("x") == 0 && junk.CycleFiredMask("good") == 1, "WP-02: malformed persisted lines are ignored");
        } finally {
            if (File.Exists(statePath)) File.Delete(statePath);
        }

        // 3. Resume: alerts wait ~4s and for a reading confirmed after wake; the view itself is untouched.
        var r = new BatteryNotifier(new LowBatteryPolicy());
        DateTime wake = t0.AddHours(10);
        r.NotifyResume(wake);
        var stale = V(9, false, wake.AddMinutes(-30));
        var rb = new BatteryAlertBatch();
        Check(r.ObserveDevice("r", "r", "鼠标", stale, true, pref, null, wake.AddSeconds(1), rb) == BatteryAlertSeverity.None && rb.Items.Count == 0, "WP-02: no alert within the post-wake hold");
        Check(stale.Percent == 9 && stale.Fresh, "WP-02: resume hold never masks the reading shown in the UI");
        Check(!r.CriticalPolicy.IsLatched("r"), "WP-02: deferred alert is not consumed during the hold");
        var rb2 = new BatteryAlertBatch();
        r.ObserveDevice("r", "r", "鼠标", stale, true, pref, null, wake.AddSeconds(6), rb2);
        Check(rb2.Items.Count == 0, "WP-02: pre-sleep reading still cannot alert after the hold");
        var rb3 = new BatteryAlertBatch();
        Check(r.ObserveDevice("r", "r", "鼠标", V(9, false, wake.AddSeconds(5)), true, pref, null, wake.AddSeconds(6), rb3) == BatteryAlertSeverity.Critical && rb3.Items.Count == 1, "WP-02: first fresh post-wake reading alerts normally");
        Check(r.ResumeHoldUntil.HasValue && r.ResumeHoldUntil.Value == wake + BatteryNotifier.ResumeHold && BatteryNotifier.ResumeHold.TotalSeconds >= 3 && BatteryNotifier.ResumeHold.TotalSeconds <= 5, "WP-02: hold is within 3-5 seconds");

        // 4. Fullscreen / Focus Assist defers non-urgent alerts; <=5% critical still gets through unless muted by scene.
        var q = new BatteryNotifier(new LowBatteryPolicy());
        q.UrgentMayBypassQuiet = true;
        var qb = new BatteryAlertBatch();
        Check(q.ObserveDevice("q", "q", "鼠标", V(15, false, t0), false, pref, null, t0, qb) == BatteryAlertSeverity.None && !q.WarningPolicy.IsLatched("q"), "WP-02: fullscreen defers warning without consuming it");
        var qb2 = new BatteryAlertBatch();
        Check(q.ObserveDevice("q", "q", "鼠标", V(15, false, t0.AddMinutes(5)), true, pref, null, t0.AddMinutes(5), qb2) == BatteryAlertSeverity.Warning, "WP-02: deferred warning fires once fullscreen ends");
        var qb3 = new BatteryAlertBatch();
        Check(q.ObserveDevice("q", "q", "鼠标", V(8, false, t0.AddMinutes(6)), false, pref, null, t0.AddMinutes(6), qb3) == BatteryAlertSeverity.None, "WP-02: 8% critical is deferred during fullscreen");
        var qb4 = new BatteryAlertBatch();
        Check(q.ObserveDevice("q", "q", "鼠标", V(5, false, t0.AddMinutes(7)), false, pref, null, t0.AddMinutes(7), qb4) == BatteryAlertSeverity.Critical && qb4.Items.Count == 1, "WP-02: <=5% critical still alerts during fullscreen");
        var muteScene = new BatteryNotifier(new LowBatteryPolicy());
        muteScene.UrgentMayBypassQuiet = false;
        Check(muteScene.ObserveDevice("s", "s", "鼠标", V(3, false, t0), false, pref, null, t0, new BatteryAlertBatch()) == BatteryAlertSeverity.None, "WP-02: scene popup mute keeps even urgent alerts silent");
        var muted = new BatteryNotifier(new LowBatteryPolicy());
        muted.UrgentMayBypassQuiet = true;
        var mpref = new AudioBindings { LowBatteryNotifications = true, CriticalBatteryNotifications = true, WarningThreshold = 20, CriticalThreshold = 10 };
        mpref.SetDeviceNotificationMuted("mm", true);
        Check(muted.ObserveDevice("mm", "mm", "鼠标", V(3, false, t0), false, mpref, null, t0, new BatteryAlertBatch()) == BatteryAlertSeverity.None, "WP-02: per-device mute is respected for urgent alerts");

        // Charge-guard reminder is deferred (not consumed) while quiet.
        var g = new BatteryNotifier(new LowBatteryPolicy());
        var gpref = new AudioBindings { ChargeGuardTargetPercent = 80 };
        g.ObserveDevice("g", "g", "鼠标", V(70, true, t0), true, gpref, null, t0, new BatteryAlertBatch());
        var gb = new BatteryAlertBatch();
        g.ObserveDevice("g", "g", "鼠标", V(81, true, t0.AddMinutes(10)), false, gpref, null, t0.AddMinutes(10), gb);
        var gb2 = new BatteryAlertBatch();
        g.ObserveDevice("g", "g", "鼠标", V(82, true, t0.AddMinutes(12)), true, gpref, null, t0.AddMinutes(12), gb2);
        Check(gb.ChargeGuardMessages.Count == 0 && gb2.ChargeGuardMessages.Count == 1, "WP-02: charge-guard reminder waits for fullscreen to end");
    }

    static BatteryHistoryPoint Pt(DateTime utc, int pct, bool chg) {
        return new BatteryHistoryPoint {
            TimestampMs = BatteryHistoryStore.ToUnixMs(utc),
            Percent = pct,
            Charging = chg
        };
    }
}
