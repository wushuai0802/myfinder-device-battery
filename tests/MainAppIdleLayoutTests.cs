using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class MainAppIdleLayoutTests {
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    const uint GR_GDIOBJECTS = 0;

    [DllImport("user32.dll")]
    static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    static int checks;
    static int failures;

    static void Check(bool condition, string message) {
        if (!condition) throw new Exception(message);
        checks++;
    }

    static void RunCase(string name, Action body) {
        try {
            body();
            Console.WriteLine("PASS " + name);
        } catch (Exception ex) {
            failures++;
            Console.WriteLine("FAIL " + name + ": " + ex.Message);
        }
    }

    static Control FindByName(Control root, string name) {
        if (root == null) return null;
        if (root.Name == name) return root;
        for (int i = 0; i < root.Controls.Count; i++) {
            var hit = FindByName(root.Controls[i], name);
            if (hit != null) return hit;
        }
        return null;
    }

    static uint ReadGdiHandleCount() {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GetGuiResources(GetCurrentProcess(), GR_GDIOBJECTS);
    }

    static TrayContext CreateOfflineOwner() {
        var owner = new TrayContext(
            false,
            delegate(bool b) {
                return new MouseSnapshot {
                    Battery = new BatteryReading {
                        Percent = 82,
                        TimestampUtc = DateTime.UtcNow
                    }
                };
            },
            delegate(int s) { return null; });
        var refreshTimer = typeof(TrayContext).GetField("refresh", Private).GetValue(owner) as Timer;
        if (refreshTimer != null) refreshTimer.Stop();
        owner.Current = new BatteryReading { Percent = 82, TimestampUtc = DateTime.UtcNow };
        owner.NativeMousePresent = true;
        return owner;
    }

    // 1. ControlCenterWidgets: Showcase ambient one-shot sweep (0% idle CPU) + D3-B signal bar & capsule
    static void TestWidgetsIdleAmbientAndD3Signal() {
        var origPref = DeviceSettings.Current.Clone();
        try {
            var pref = DeviceSettings.Current.Clone();
            pref.ReducedMotion = false;
            pref.VisualTactileMode = "standard";
            DeviceSettings.UseTransientConfiguration(pref);
            PopupPages.ReducedOverride = false;

            // 1A. InputPulseVisuals D3-B spec & zero title overlap
            Check(Math.Abs(InputPulseVisuals.FadeInSeconds - 0.16f) < 0.001f, "InputPulseVisuals FadeInSeconds == 0.16s (160ms)");
            Check(Math.Abs(InputPulseVisuals.FadeOutSeconds - 0.24f) < 0.001f, "InputPulseVisuals FadeOutSeconds == 0.24s (240ms)");
            Check(Math.Abs(InputPulseVisuals.LeftBarWidthPx - 3f) < 0.001f, "InputPulseVisuals LeftBarWidthPx == 3px");
            Check(Math.Abs(InputPulseVisuals.CapsuleDotDiameterPx - 6f) < 0.001f, "InputPulseVisuals CapsuleDotDiameterPx == 6px");

            var cardRect = new RectangleF(10f, 10f, 210f, 210f);
            var leftBar = InputPulseVisuals.ComputeLeftSignalBarRect(cardRect, 10f);
            Check(Math.Abs(leftBar.Width - 3f) < 0.001f && Math.Abs(leftBar.X - cardRect.X) < 0.001f && leftBar.Height > 100f,
                "ComputeLeftSignalBarRect produces crisp 3px left-edge signal bar");

            // Same-row inline capsule never overlaps title (maxTitleOverlapPx == 0)
            var rowBounds = new RectangleF(0f, 0f, 260f, 44f);
            var titleBounds = new RectangleF(48f, 12f, 110f, 20f);
            var capRect = InputPulseVisuals.ComputeInlineCapsuleRect(rowBounds, titleBounds, 76f, 19f, 10f);
            Check(!capRect.IsEmpty && capRect.Left >= titleBounds.Right + InputPulseVisuals.MinTitleCapsuleGapPx,
                "Inline capsule maintains >= 4px gap from title right edge");
            Check(InputPulseVisuals.ComputeTitleOverlapPx(titleBounds, capRect) == 0f,
                "Same-row inline capsule has maxTitleOverlapPx == 0");

            // Ultra-narrow row clamping still enforces maxTitleOverlapPx == 0
            var narrowRow = new RectangleF(0f, 0f, 180f, 44f);
            var narrowTitle = new RectangleF(48f, 12f, 100f, 20f);
            var narrowCap = InputPulseVisuals.ComputeInlineCapsuleRect(narrowRow, narrowTitle, 76f, 19f, 8f);
            Check(InputPulseVisuals.ComputeTitleOverlapPx(narrowTitle, narrowCap) == 0f,
                "Narrow row inline capsule still enforces maxTitleOverlapPx == 0");

            // DrawJewel must NOT emit legacy r*3.4 (~8.8px radius) neon fuzzy orb
            using (var bmp = new Bitmap(40, 40, PixelFormat.Format32bppArgb)) {
                using (var g = Graphics.FromImage(bmp)) {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    InputPulseVisuals.DrawJewel(g, 20f, 20f, 2.6f, InputPulseVisuals.AccentColor("mouse", false), 1f, false);
                }
                int centerA = bmp.GetPixel(20, 20).A;
                int outerA1 = bmp.GetPixel(26, 20).A; // 6px from center (was glowing under r*3.4=8.84)
                int outerA2 = bmp.GetPixel(14, 20).A;
                int outerA3 = bmp.GetPixel(20, 26).A;
                Check(centerA > 200, "DrawJewel paints solid crisp center dot");
                Check(outerA1 == 0 && outerA2 == 0 && outerA3 == 0,
                    "DrawJewel has zero fuzzy neon glow beyond 3px radius (outer alphas: " + outerA1 + "," + outerA2 + "," + outerA3 + ")");
            }

            // DrawLeftSignalBar & DrawInlineSignalCapsule smoke test in day and night modes
            foreach (bool isDark in new[] { false, true }) {
                using (var bmp = new Bitmap(260, 120, PixelFormat.Format32bppArgb))
                using (var g = Graphics.FromImage(bmp)) {
                    g.Clear(isDark ? Color.FromArgb(20, 24, 32) : Color.White);
                    InputPulseVisuals.DrawLeftSignalBar(g, new RectangleF(4f, 4f, 252f, 112f), InputPulseVisuals.AccentColor("keyboard", isDark), 1f, 8f);
                    InputPulseVisuals.DrawInlineSignalCapsule(g, new RectangleF(164f, 14f, 82f, 19f), "keyboard", InputPulseVisuals.AccentColor("keyboard", isDark), 1f, isDark);
                }
                checks++;
            }

            // 1B. Showcase card SyncAmbientMotion settles deterministically and unsubscribes (0% idle CPU)
            var showcaseEntry = new ShowcaseDeviceEntry {
                Id = "showcase-test-1",
                Name = "ATK RS7 Pro",
                Kind = "keyboard",
                AmbientStyle = "subtle"
            };
            var cardItem = new ControlCenterDeviceItem {
                Key = showcaseEntry.Id,
                Name = showcaseEntry.Name,
                Kind = "keyboard",
                Transport = "桌面展示",
                IsShowcase = true,
                Card = new WirelessCard { Showcase = showcaseEntry }
            };
            using (var host = new Form { Opacity = 0, ShowInTaskbar = false, Size = new Size(320, 320) })
            using (var card = new ControlCenterOverviewCard(cardItem, ThemePalette.Current(true), true, 1f, 20, null, null, null, DateTime.UtcNow, null, null, false)) {
                host.Controls.Add(card);
                host.Show();
                Application.DoEvents();

                // One-shot sweep subscribes on trigger, then settles & unsubscribes (0% idle CPU)
                card.TriggerAmbientSweepForTest(0.25f);
                Check(card.IsAmbientMotionSubscribedForTest,
                    "ControlCenterOverviewCard subscribes to SharedMotionDriver during active one-shot sweep");
                bool stillRunning = true;
                for (int step = 0; step < 80; step++) {
                    stillRunning = card.StepAmbientSweepForTest(0.02f);
                    if (!stillRunning) break;
                }
                Check(!stillRunning && !card.IsAmbientMotionSubscribedForTest,
                    "ControlCenterOverviewCard ambient sweep settles and unsubscribes from SharedMotionDriver for 0% idle CPU");

                // Re-triggering (e.g. style change / hover) wakes briefly and settles back to idle again
                card.RefreshShowcaseAmbient("subtle");
                Check(card.IsAmbientMotionSubscribedForTest,
                    "RefreshShowcaseAmbient triggers a fresh bounded one-shot sweep");
                for (int step = 0; step < 80; step++) {
                    if (!card.StepAmbientSweepForTest(0.02f)) break;
                }
                Check(!card.IsAmbientMotionSubscribedForTest,
                    "Re-triggered ambient sweep also unsubscribes cleanly after settle");

                // Input pulse draws without crashing or overlapping title
                card.SetInputPulse(DateTime.UtcNow.AddSeconds(2), "mouse");
                using (var bmp = new Bitmap(card.Width, card.Height)) {
                    card.DrawToBitmap(bmp, new Rectangle(0, 0, card.Width, card.Height));
                    Check(bmp.Width == card.Width && bmp.Height == card.Height, "ControlCenterOverviewCard renders D3 pulse cleanly");
                }
                host.Close();
            }
        } finally {
            PopupPages.ReducedOverride = null;
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    // 2. TaskbarBatteryOverlay: 0% idle timer stop + oleacc thread stability + DisplayFusion 48px vertical @ 200% DPI
    static void TestTaskbarIdleAndDisplayFusionVertical() {
        var origPref = DeviceSettings.Current.Clone();
        try {
            var pref = DeviceSettings.Current.Clone();
            pref.TaskbarOverlay.Enabled = true;
            pref.TaskbarOverlay.ShowIcons = true;
            pref.TaskbarOverlay.AutoCrowdFallback = true;
            DeviceSettings.UseTransientConfiguration(pref);

            // 2A. DisplayFusion 48px vertical taskbar at 200% DPI clamping
            int clamped200 = TaskbarOverlayEvaluator.ResolveClampedVerticalLogicalWidth(36, 48, 2.0f);
            Size phys200 = LayeredSurface.ComputePhysicalSize(new Size(clamped200, 48), 2.0f);
            Check(clamped200 >= TaskbarOverlayEvaluator.MinVerticalLogicalWidth && clamped200 <= 23 && phys200.Width <= 48,
                "48px vertical taskbar @ 200% DPI clamps logical width to <=23 and physical width <=48 (got logical=" + clamped200 + ", phys=" + phys200.Width + ")");

            var dfSnap = new TaskbarEnvironmentSnapshot {
                HasTaskbarWindow = true,
                TaskbarHwnd = new IntPtr(0x1234),
                TaskbarRect = new Rectangle(0, 0, 48, 2160),
                PrimaryMonitorBounds = new Rectangle(0, 0, 3840, 2160),
                TaskbarEdge = TaskbarEnvironmentProbe.EdgeLeft,
                TaskbarVisible = true,
                IsThirdPartyTaskbar = true,
                OccupiedRects = new List<Rectangle>()
            };
            var testItems = new List<TaskbarOverlayRenderer.Item> {
                new TaskbarOverlayRenderer.Item { Id = "m1", Name = "ATK", Kind = "mouse", Percent = 100, Fresh = true, Charging = true },
                new TaskbarOverlayRenderer.Item { Id = "k1", Name = "KB", Kind = "keyboard", Percent = 42, Fresh = true, Charging = false }
            };
            List<TaskbarOverlayRenderer.Item> fitted;
            Size logSz, physSz;
            var dfPlacement = TaskbarOverlayEvaluator.EvaluateFittingItems(dfSnap, testItems, true, true, 48f / 2.0f, 2.0f, 0, "standard", out fitted, out logSz, out physSz, "right", "native");
            Check(dfPlacement.CanDisplay && physSz.Width <= 48 && logSz.Width <= 24,
                "DisplayFusion 48px vertical @ 200% DPI evaluates CanDisplay=true without overflow (status=" + dfPlacement.StatusCode + ", phys=" + physSz + ", log=" + logSz + ")");

            foreach (string style in new[] { "native", "ring", "matrix" }) {
                foreach (bool showIcons in new[] { true, false }) {
                    Size s = TaskbarOverlayRenderer.ComputeLogicalSize(testItems, showIcons, true, 24f, "standard", style);
                    int cw = TaskbarOverlayEvaluator.ResolveClampedVerticalLogicalWidth(s.Width, 48, 2.0f);
                    var renderSz = new Size(cw, s.Height);
                    using (var bmp = LayeredSurface.RenderToBitmap(renderSz, 2.0f, delegate(Graphics g, SizeF sz) {
                        TaskbarOverlayRenderer.Paint(g, sz, testItems, showIcons, ThemePalette.Current(true), true, true, null, "card", 100, "tricolor", null, null, "sleep_label", style);
                    })) {
                        Check(bmp.Width <= 48 && bmp.Height > 0, "Vertical 48px@200% renders cleanly for style=" + style + ", icons=" + showIcons + " (" + bmp.Width + "x" + bmp.Height + ")");
                    }
                }
            }

            // 2B. Watch timer stops in steady idle state and wakes on flyout / behind-taskbar transitions
            bool flyoutActive = false;
            bool behind = false;
            var snapFactory = new Func<TaskbarEnvironmentSnapshot>(delegate {
                return new TaskbarEnvironmentSnapshot {
                    HasTaskbarWindow = true,
                    TaskbarHwnd = new IntPtr(0x5555),
                    TaskbarRect = new Rectangle(0, 1032, 1920, 48),
                    TrayNotifyRect = new Rectangle(1700, 1032, 220, 48),
                    HasTrayNotifyRect = true,
                    PrimaryMonitorBounds = new Rectangle(0, 0, 1920, 1080),
                    TaskbarEdge = TaskbarEnvironmentProbe.EdgeBottom,
                    TaskbarVisible = true,
                    ShellFlyoutActive = flyoutActive,
                    SelfBehindTaskbar = behind,
                    OccupiedRects = new List<Rectangle>()
                };
            });
            var commitFunc = new TaskbarOverlayCommitFunc(delegate(IntPtr hwnd, Point loc, Size logical, float scale, byte opacity, Action<Graphics, SizeF> paint, out int err) {
                err = 0;
                return true;
            });

            using (var owner = CreateOfflineOwner()) {
                var policy = new TaskbarOverlayRecoveryPolicy();
                using (var form = new TaskbarBatteryOverlayForm(owner, snapFactory, commitFunc, policy, null)) {
                    form.StartWatching();
                    Application.DoEvents();
                    Check(form.OverlayVisible && form.WatchTimerIntervalForTest == 400 && !form.IsWatchTimerRunningForTest,
                        "TaskbarBatteryOverlayForm stops 400ms watchTimer when idle & healthy (0% idle CPU)");

                    flyoutActive = true;
                    behind = true;
                    form.RefreshNow(false);
                    Check(form.WatchTimerIntervalForTest == 120 && form.IsWatchTimerRunningForTest,
                        "TaskbarBatteryOverlayForm wakes 120ms watchTimer during active flyout");

                    flyoutActive = false;
                    behind = false;
                    form.ExpireFlyoutExitGraceForTest();
                    form.RefreshNow(false);
                    Check(form.WatchTimerIntervalForTest == 400 && !form.IsWatchTimerRunningForTest,
                        "TaskbarBatteryOverlayForm stops watchTimer again once flyout settles");
                }
                owner.ExitThread();
            }

            // 2C. oleacc STA worker never spawns repeated threads across idle captures
            TaskbarEnvironmentProbe.ResetButtonProbeStatsForTest();
            int beforeSpawns = TaskbarEnvironmentProbe.ButtonProbeThreadSpawnCountForTest;
            for (int i = 0; i < 6; i++) {
                TaskbarEnvironmentProbe.Capture(IntPtr.Zero, null);
            }
            int afterSpawns = TaskbarEnvironmentProbe.ButtonProbeThreadSpawnCountForTest;
            Check(afterSpawns - beforeSpawns <= 1,
                "TaskbarEnvironmentProbe spawns at most 1 persistent STA worker across repeated captures (delta=" + (afterSpawns - beforeSpawns) + ")");
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    // 3. DesktopWidget: 0% idle CPU (stops 650ms watchTimer & 100ms hoverWatchTimer when idle)
    static void TestDesktopWidgetIdleTimers() {
        var origPref = DeviceSettings.Current.Clone();
        try {
            var pref = DeviceSettings.Current.Clone();
            pref.DesktopWidget.Enabled = true;
            pref.DesktopWidget.ClickThrough = false;
            pref.DesktopWidget.AutoHideOnEdge = false;
            pref.DesktopWidget.DockEdge = "none";
            pref.ReducedMotion = true;
            DeviceSettings.UseTransientConfiguration(pref);

            using (var owner = CreateOfflineOwner()) {
                using (var widget = new DesktopWidgetForm(owner)) {
                    var unused = widget.Handle;
                    widget.StartWatching();
                    Application.DoEvents();
                    Check(widget.HasDisplayEventHookForTest, "DesktopWidgetForm installs WinEvent display hooks");
                    Check(!widget.IsWatchTimerRunningForTest, "DesktopWidgetForm stops 650ms watchTimer while idle");
                    Check(!widget.IsHoverWatchTimerRunningForTest, "DesktopWidgetForm stops 100ms hoverWatchTimer while idle");
                    Check(widget.IsIdleStoppedForTest, "DesktopWidgetForm is completely idle-stopped (0% CPU)");

                    // Docked edge auto-hide: once retracted (autoHiddenOnEdge=true), timers must stay stopped
                    pref.DesktopWidget.DockEdge = "right";
                    pref.DesktopWidget.AutoHideOnEdge = true;
                    DeviceSettings.UseTransientConfiguration(pref);
                    widget.RefreshFromSettingsOrData(true);
                    var t0 = DateTime.UtcNow;
                    widget.EvaluateEdgeAutoHideTick(new Point(-9999, -9999), t0);
                    widget.EvaluateEdgeAutoHideTick(new Point(-9999, -9999), t0.AddMilliseconds(500));
                    Application.DoEvents();
                    Check(widget.IsAutoHiddenOnEdge && !widget.IsHoverWatchTimerRunningForTest && !widget.IsWatchTimerRunningForTest,
                        "Docked DesktopWidget stops hoverWatchTimer & watchTimer once retracted on edge");
                }
                owner.ExitThread();
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    // 4. ControlCenterForm: D2 search dropdown hosted in pageViewport (overlapRailPx == 0) + 560/780/960px breakpoints
    static void TestControlCenterBreakpointsAndSearchViewport() {
        var origPref = DeviceSettings.Current.Clone();
        try {
            var pref = DeviceSettings.Current.Clone();
            pref.ReducedMotion = true;
            pref.VisualTactileMode = "minimal";
            pref.Theme = "light";
            pref.ThemeStyle = "graphite";
            DeviceSettings.UseTransientConfiguration(pref);

            // Pure breakpoint & minimum size contract checks (560 / 780 / 960px)
            var min100 = ControlCenterForm.ResolveMinimumSize(new Rectangle(0, 0, 1920, 1040), 1.0f);
            Check(min100.Width == 560 && min100.Height == 500, "ResolveMinimumSize allows 560x500 split-screen at 100% DPI (got " + min100 + ")");
            var min200 = ControlCenterForm.ResolveMinimumSize(new Rectangle(0, 0, 3840, 2160), 2.0f);
            Check(min200.Width == 1120 && min200.Height == 1000, "ResolveMinimumSize scales 560x500 cleanly to 1120x1000 at 200% DPI (got " + min200 + ")");

            Check(ControlCenterForm.ResolveLayoutBreakpoint(560) == "compact" && ControlCenterForm.ResolveSidebarLogicalWidth(560) == 64,
                "560px breakpoint uses compact mode with 64px collapsed icon rail");
            Check(ControlCenterForm.ResolveLayoutBreakpoint(779) == "compact" && ControlCenterForm.ResolveSidebarLogicalWidth(779) == 64,
                "779px stays compact with 64px collapsed icon rail (+124px content width)");
            Check(ControlCenterForm.ResolveLayoutBreakpoint(780) == "standard" && ControlCenterForm.ResolveSidebarLogicalWidth(780) == ControlCenterTokens.SidebarWidth,
                "780px switches to standard mode with 188px rail");
            Check(ControlCenterForm.ResolveLayoutBreakpoint(960) == "wide" && ControlCenterForm.ResolveSidebarLogicalWidth(960) == ControlCenterTokens.SidebarWidth,
                "960px switches to wide mode with 188px rail");
            Check(ControlCenterTokens.SidebarWidth - ControlCenterRail.CollapsedSidebarWidth == 124,
                "Collapsed rail releases exactly +124px of content width");

            // Pure viewport clamp check at 560px narrow window (viewport width = 560 - 64 = 496)
            var narrowDd = ControlCenterForm.ComputeSearchDropdownBoundsInViewport(new Size(496, 452), 420, 300, 1f, 1f);
            Check(narrowDd.Left >= 8 && narrowDd.Right <= 496 - 8 && narrowDd.Top >= 0 && narrowDd.Bottom <= 452,
                "ComputeSearchDropdownBoundsInViewport clamps dropdown strictly inside 560px viewport (" + narrowDd + ")");

            // Live form check across 560, 780, 960 widths
            var prevDpi = DialogDpi.DeviceDpiReader;
            try {
                DialogDpi.DeviceDpiReader = delegate { return 96; };
                using (var owner = CreateOfflineOwner())
                using (var form = new ControlCenterForm(owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                    form.Opacity = 0;
                    form.ShowInTaskbar = false;
                    form.Show();
                    Application.DoEvents();

                    var rail = typeof(ControlCenterForm).GetField("rail", Private).GetValue(form) as ControlCenterRail;
                    var viewport = typeof(ControlCenterForm).GetField("pageViewport", Private).GetValue(form) as Panel;
                    var dd = FindByName(form, "GlobalSearchDropdown");
                    Check(rail != null && viewport != null && dd != null, "ControlCenterForm exposes rail, pageViewport, and GlobalSearchDropdown");
                    Check(ReferenceEquals(dd.Parent, viewport), "GlobalSearchDropdown is hosted inside pageViewport.Controls instead of Form.Controls");

                    int[] testWidths = new[] { 560, 780, 960 };
                    for (int i = 0; i < testWidths.Length; i++) {
                        int w = testWidths[i];
                        form.ClientSize = new Size(w, 540);
                        Application.DoEvents();
                        bool expectCompact = w < 780;
                        int expectedRailW = expectCompact ? 64 : ControlCenterTokens.SidebarWidth;
                        Check(rail.CompactMode == expectCompact && rail.Width == expectedRailW,
                            "ClientWidth=" + w + " sets rail.CompactMode=" + expectCompact + " and width=" + expectedRailW + " (actual=" + rail.Width + ")");

                        form.ExpandGlobalSearch(false);
                        Application.DoEvents();
                        Check(dd.Visible && dd.Region != null,
                            "Expanded dropdown is visible with rounded Region at width=" + w);
                        Rectangle ddOnForm = form.RectangleToClient(dd.RectangleToScreen(dd.ClientRectangle));
                        Rectangle railOnForm = rail.Bounds;
                        int overlapRailPx = ControlCenterForm.ComputeRailOverlapPx(railOnForm, ddOnForm);
                        Check(overlapRailPx == 0,
                            "overlapRailPx == 0 at width=" + w + " (rail=" + railOnForm + ", ddOnForm=" + ddOnForm + ", overlap=" + overlapRailPx + ")");
                        Check(dd.Left >= 0 && dd.Right <= viewport.ClientSize.Width,
                            "Dropdown stays strictly inside pageViewport bounds at width=" + w + " (dd=" + dd.Bounds + ", vp=" + viewport.ClientSize + ")");
                        form.CollapseGlobalSearch();
                        Application.DoEvents();
                    }

                    form.Close();
                    owner.ExitThread();
                }
            } finally {
                DialogDpi.DeviceDpiReader = prevDpi;
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    // 5. ShowcaseDialogs: 500-round HFONT/GDI handle leak stress check
    static void TestShowcaseDialogs500RoundsNoGdiLeak() {
        var entry = new ShowcaseDeviceEntry {
            Id = "leak-test",
            Name = "ATK F1 Extreme",
            Kind = "mouse",
            BadgeTag = "8K",
            SpecsText = "PAW3950 Ultra",
            AmbientStyle = "gold"
        };
        var pal = ThemePalette.Current(true);

        // Warm up WinForms / GDI+ caches before baseline measurement
        for (int w = 0; w < 5; w++) {
            using (var dlg = new ShowcaseInspectorDialog(entry, null, "contain", null, true)) {
                var unused = dlg.Handle;
            }
            using (var addDlg = new AddShowcaseDeviceDialog(pal, true, 1f, null, DeviceSettings.Current)) {
                var unused = addDlg.Handle;
            }
        }

        uint baseline = ReadGdiHandleCount();
        for (int i = 0; i < 500; i++) {
            using (var dlg = new ShowcaseInspectorDialog(entry, null, "contain", null, (i % 2) == 0)) {
                var unused = dlg.Handle;
                using (var bmp = new Bitmap(120, 120)) {
                    dlg.DrawToBitmap(bmp, new Rectangle(0, 0, 120, 120));
                }
            }
            if (i % 50 == 0) {
                using (var addDlg = new AddShowcaseDeviceDialog(pal, (i % 2) == 0, 1f, null, DeviceSettings.Current)) {
                    var unused = addDlg.Handle;
                }
            }
        }
        uint after = ReadGdiHandleCount();
        int delta = (int)after - (int)baseline;
        Check(delta < 40,
            "500 rounds of ShowcaseInspectorDialog + AddShowcaseDeviceDialog do not leak HFONT/GDI handles (baseline=" + baseline + ", after=" + after + ", delta=" + delta + ")");
    }

    // 6. SkinJsonLivePreviewRenderer: TWS cache key + UTF-16 surrogate-safe truncation + LRU tile cache cap
    static void TestSkinRendererRobustness() {
        SkinJsonLivePreviewRenderer.ClearCache();
        try {
            // 6A. TWS cache key differentiates BudsLeft / BudsRight / BudsCase and per-channel charging flags
            var baseBuds = new List<SkinJsonLivePreviewRenderer.PreviewDeviceData> {
                new SkinJsonLivePreviewRenderer.PreviewDeviceData {
                    Id = "tws-1", Name = "AirPods Pro", Kind = "earbuds", Transport = "BLE",
                    Percent = 80, Online = true, BudsLeft = 90, BudsRight = 80, BudsCase = 60,
                    BudsLeftCharging = false, BudsRightCharging = false, BudsCaseCharging = false
                }
            };
            var diffLeft = new List<SkinJsonLivePreviewRenderer.PreviewDeviceData> {
                new SkinJsonLivePreviewRenderer.PreviewDeviceData {
                    Id = "tws-1", Name = "AirPods Pro", Kind = "earbuds", Transport = "BLE",
                    Percent = 80, Online = true, BudsLeft = 85, BudsRight = 80, BudsCase = 60,
                    BudsLeftCharging = false, BudsRightCharging = false, BudsCaseCharging = false
                }
            };
            var diffCaseCharge = new List<SkinJsonLivePreviewRenderer.PreviewDeviceData> {
                new SkinJsonLivePreviewRenderer.PreviewDeviceData {
                    Id = "tws-1", Name = "AirPods Pro", Kind = "earbuds", Transport = "BLE",
                    Percent = 80, Online = true, BudsLeft = 90, BudsRight = 80, BudsCase = 60,
                    BudsLeftCharging = false, BudsRightCharging = false, BudsCaseCharging = true
                }
            };
            string kBase = SkinJsonLivePreviewRenderer.BuildCacheKeyForTest(null, "skin.json", 200, 120, "dark", baseBuds);
            string kLeft = SkinJsonLivePreviewRenderer.BuildCacheKeyForTest(null, "skin.json", 200, 120, "dark", diffLeft);
            string kCaseChg = SkinJsonLivePreviewRenderer.BuildCacheKeyForTest(null, "skin.json", 200, 120, "dark", diffCaseCharge);
            Check(kBase != kLeft, "TWS cache key differentiates BudsLeft battery change (" + kBase + " vs " + kLeft + ")");
            Check(kBase != kCaseChg, "TWS cache key differentiates BudsCaseCharging change (" + kBase + " vs " + kCaseChg + ")");

            // Verify DrawCachedPreview creates separate cached entries for differing TWS readings
            using (var bmp = new Bitmap(200, 120))
            using (var g = Graphics.FromImage(bmp)) {
                SkinJsonLivePreviewRenderer.DrawCachedPreview(g, new RectangleF(0, 0, 180, 100), null, "dark", baseBuds, "tws-test.json", 8f, true, 1f);
                int c1 = SkinJsonLivePreviewRenderer.CachedEntryCount;
                SkinJsonLivePreviewRenderer.DrawCachedPreview(g, new RectangleF(0, 0, 180, 100), null, "dark", diffLeft, "tws-test.json", 8f, true, 1f);
                int c2 = SkinJsonLivePreviewRenderer.CachedEntryCount;
                SkinJsonLivePreviewRenderer.DrawCachedPreview(g, new RectangleF(0, 0, 180, 100), null, "dark", diffCaseCharge, "tws-test.json", 8f, true, 1f);
                int c3 = SkinJsonLivePreviewRenderer.CachedEntryCount;
                Check(c1 == 1 && c2 == 2 && c3 == 3, "DrawCachedPreview caches distinct bitmaps for differing TWS bud/case states (" + c1 + "," + c2 + "," + c3 + ")");
            }

            // 6B. UTF-16 surrogate-pair safe truncation
            string emojiAtBoundary = "ABCDEFGH\uD83D\uDD0BXYZ"; // High surrogate at index 8 (cut=9 would split pair!)
            string shortTrunc = SkinJsonLivePreviewRenderer.SafeTruncate(emojiAtBoundary, 10, "…");
            Check(shortTrunc == "ABCDEFGH…" && !Char.IsHighSurrogate(shortTrunc[shortTrunc.Length - 2]),
                "SafeTruncate never splits a UTF-16 surrogate pair at shortName boundary (got len=" + shortTrunc.Length + ")");

            string transportEmoji = "USB-\uD83D\uDD0B-PRO"; // High surrogate at index 4 (cut=5 would split pair!)
            string trTrunc = SkinJsonLivePreviewRenderer.SafeTruncate(transportEmoji, 5, "");
            Check(trTrunc == "USB-" && (trTrunc.Length == 0 || !Char.IsHighSurrogate(trTrunc[trTrunc.Length - 1])),
                "SafeTruncate never splits a UTF-16 surrogate pair without ellipsis (got '" + trTrunc + "')");

            // 6C. Procedural texture cache enforces MaxTileCacheEntries LRU cap and clears cleanly
            using (var bmp = new Bitmap(160, 160))
            using (var g = Graphics.FromImage(bmp))
            using (var path = new GraphicsPath()) {
                path.AddRectangle(new RectangleF(0, 0, 160, 160));
                string[] kinds = new[] { "carbon", "splitflap", "acousticmesh", "noise", "ceramic", "brushedmetal" };
                for (int i = 0; i < 80; i++) {
                    string kind = kinds[i % kinds.Length];
                    float opacity = 0.05f + (i % 40) * 0.015f;
                    bool day = (i % 2) == 0;
                    SkinJsonLivePreviewRenderer.DrawTextureForTest(g, path, kind, opacity, day);
                }
                int tileCount = SkinJsonLivePreviewRenderer.CachedTileCount;
                Check(tileCount > 0 && tileCount <= SkinJsonLivePreviewRenderer.MaxTileCacheEntries,
                    "Procedural texture cache enforces LRU upper bound <= " + SkinJsonLivePreviewRenderer.MaxTileCacheEntries + " (actual=" + tileCount + ")");
            }
            SkinJsonLivePreviewRenderer.ClearCache();
            Check(SkinJsonLivePreviewRenderer.CachedTileCount == 0 && SkinJsonLivePreviewRenderer.CachedEntryCount == 0,
                "ClearCache deterministically disposes all preview bitmaps and procedural texture tiles");
        } finally {
            SkinJsonLivePreviewRenderer.ClearCache();
        }
    }

    [STAThread]
    static int Main(string[] args) {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        RunCase("WidgetsIdleAmbientAndD3Signal", TestWidgetsIdleAmbientAndD3Signal);
        RunCase("TaskbarIdleAndDisplayFusionVertical", TestTaskbarIdleAndDisplayFusionVertical);
        RunCase("DesktopWidgetIdleTimers", TestDesktopWidgetIdleTimers);
        RunCase("ControlCenterBreakpointsAndSearchViewport", TestControlCenterBreakpointsAndSearchViewport);
        RunCase("ShowcaseDialogs500RoundsNoGdiLeak", TestShowcaseDialogs500RoundsNoGdiLeak);
        RunCase("SkinRendererRobustness", TestSkinRendererRobustness);

        Console.WriteLine("MainAppIdleLayoutTests summary: checks=" + checks + ", failures=" + failures);
        return failures == 0 ? 0 : 1;
    }
}
