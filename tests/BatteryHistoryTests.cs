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

    static BatteryHistoryPoint Pt(DateTime utc, int pct, bool chg) {
        return new BatteryHistoryPoint {
            TimestampMs = BatteryHistoryStore.ToUnixMs(utc),
            Percent = pct,
            Charging = chg
        };
    }
}
