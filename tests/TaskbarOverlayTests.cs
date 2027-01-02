using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class TaskbarOverlayTests {
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static int checks, failures;
    static string output;

    static void Check(bool condition, string message) {
        if (!condition) throw new Exception(message);
        checks++;
    }

    static void Run(string name, Action action) {
        try {
            action();
            Console.WriteLine("PASS " + name);
        } catch (Exception e) {
            failures++;
            Console.Error.WriteLine("FAIL " + name + ": " + (e.InnerException ?? e).Message);
        }
    }

    static object Field(object target, string name) {
        return target.GetType().GetField(name, Private).GetValue(target);
    }

    static TaskbarEnvironmentSnapshot MakeValidBottomBar() {
        return new TaskbarEnvironmentSnapshot {
            HasTaskbarWindow = true,
            TaskbarVisible = true,
            AutoHideEnabled = false,
            TaskbarEdge = TaskbarEnvironmentProbe.EdgeBottom,
            TaskbarRect = new Rectangle(0, 1032, 1920, 48),
            HasTrayNotifyRect = true,
            TrayNotifyRect = new Rectangle(1680, 1032, 240, 48),
            PrimaryMonitorBounds = new Rectangle(0, 0, 1920, 1080),
            Obstruction = DisplayObstruction.None
        };
    }

    static TaskbarEnvironmentSnapshot MakeValidTopBar() {
        return new TaskbarEnvironmentSnapshot {
            HasTaskbarWindow = true,
            TaskbarVisible = true,
            AutoHideEnabled = false,
            TaskbarEdge = TaskbarEnvironmentProbe.EdgeTop,
            TaskbarRect = new Rectangle(0, 0, 1920, 48),
            HasTrayNotifyRect = true,
            TrayNotifyRect = new Rectangle(1680, 0, 240, 48),
            PrimaryMonitorBounds = new Rectangle(0, 0, 1920, 1080),
            Obstruction = DisplayObstruction.None
        };
    }

    static TaskbarEnvironmentSnapshot MakeValidLeftBar(int width = 62) {
        return new TaskbarEnvironmentSnapshot {
            HasTaskbarWindow = true,
            TaskbarVisible = true,
            AutoHideEnabled = false,
            TaskbarEdge = TaskbarEnvironmentProbe.EdgeLeft,
            TaskbarRect = new Rectangle(0, 0, width, 1080),
            HasTrayNotifyRect = true,
            TrayNotifyRect = new Rectangle(0, 900, width, 180),
            PrimaryMonitorBounds = new Rectangle(0, 0, 1920, 1080),
            Obstruction = DisplayObstruction.None
        };
    }

    static TaskbarEnvironmentSnapshot MakeValidRightBar(int width = 62) {
        return new TaskbarEnvironmentSnapshot {
            HasTaskbarWindow = true,
            TaskbarVisible = true,
            AutoHideEnabled = false,
            TaskbarEdge = TaskbarEnvironmentProbe.EdgeRight,
            TaskbarRect = new Rectangle(1920 - width, 0, width, 1080),
            HasTrayNotifyRect = true,
            TrayNotifyRect = new Rectangle(1920 - width, 900, width, 180),
            PrimaryMonitorBounds = new Rectangle(0, 0, 1920, 1080),
            Obstruction = DisplayObstruction.None
        };
    }

    static void SettingsDefaultsAndNormalization() {
        var b = new AudioBindings();
        Check(b.TaskbarOverlay != null, "TaskbarOverlay defaults non-null");
        Check(!b.TaskbarOverlay.Enabled, "TaskbarOverlay disabled by default");
        Check(b.TaskbarOverlay.ShowIcons, "ShowIcons defaults true");
        Check(b.TaskbarOverlay.MaxDevices == 3, "MaxDevices defaults 3");
        Check(b.TaskbarOverlay.OffsetX == 0, "OffsetX defaults 0");
        Check(b.TaskbarOverlay.HideOfflineDevices, "HideOfflineDevices defaults true");

        string hideOffPath = Path.Combine(output, "taskbar-hide-offline.json");
        var offBindings = new AudioBindings();
        offBindings.TaskbarOverlay.HideOfflineDevices = false;
        DeviceSettings.SaveBindings(hideOffPath, offBindings);
        Check(!DeviceSettings.LoadBindings(hideOffPath).TaskbarOverlay.HideOfflineDevices, "HideOfflineDevices=false survives SaveBindings/LoadBindings round-trip");
        string legacyJson = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(hideOffPath), ",?\\s*\"HideOfflineDevices\"\\s*:\\s*(true|false)", "");
        File.WriteAllText(hideOffPath, legacyJson);
        Check(DeviceSettings.LoadBindings(hideOffPath).TaskbarOverlay.HideOfflineDevices, "legacy config without HideOfflineDevices defaults to true");

        var cfg = new TaskbarOverlaySettings { Enabled = true, ShowIcons = false, MaxDevices = 99, OffsetX = -9999 };
        cfg.Normalize();
        Check(cfg.MaxDevices == 6, "MaxDevices clamped upper to 6");
        Check(cfg.OffsetX == -1200, "OffsetX clamped lower to -1200");

        cfg.MaxDevices = 6;
        cfg.Normalize();
        Check(cfg.MaxDevices == 6, "MaxDevices=6 is preserved without clamping back to 3");
        string sixPath = Path.Combine(output, "taskbar-max6-roundtrip.json");
        var sixBindings = new AudioBindings();
        sixBindings.TaskbarOverlay.Enabled = true;
        sixBindings.TaskbarOverlay.MaxDevices = 6;
        DeviceSettings.SaveBindings(sixPath, sixBindings);
        var loadedSix = DeviceSettings.LoadBindings(sixPath);
        Check(loadedSix.TaskbarOverlay.MaxDevices == 6, "TaskbarOverlay.MaxDevices=6 survives SaveBindings/LoadBindings round-trip");

        cfg.MaxDevices = 0;
        cfg.OffsetX = 9999;
        cfg.Normalize();
        Check(cfg.MaxDevices == 1, "MaxDevices clamped lower to 1");
        Check(cfg.OffsetX == 0, "OffsetX clamped upper to 0 (flush against notification area)");

        var cloned = b.Clone();
        cloned.TaskbarOverlay.Enabled = true;
        Check(!b.TaskbarOverlay.Enabled, "AudioBindings.Clone deep-copies TaskbarOverlay");

        // Independent tray icon hiding policy & no-lockout invariant (#1129)
        Check(!b.HideTrayIcon, "HideTrayIcon defaults false");
        string hidePath = Path.Combine(output, "hide-tray-invariant.json");
        var onlyHide = new AudioBindings { HideTrayIcon = true };
        DeviceSettings.SaveBindings(hidePath, onlyHide);
        var loadedOnlyHide = DeviceSettings.LoadBindings(hidePath);
        Check(!loadedOnlyHide.HideTrayIcon, "Validate auto-heals HideTrayIcon=false when neither taskbar overlay nor widget is enabled");

        var withTaskbar = new AudioBindings { HideTrayIcon = true };
        withTaskbar.TaskbarOverlay.Enabled = true;
        DeviceSettings.SaveBindings(hidePath, withTaskbar);
        var loadedWithTaskbar = DeviceSettings.LoadBindings(hidePath);
        Check(loadedWithTaskbar.HideTrayIcon && loadedWithTaskbar.TaskbarOverlay.Enabled, "HideTrayIcon persists when TaskbarOverlay is enabled");
        Check(!TrayVisibilityPolicy.ShouldShowTrayIcon(loadedWithTaskbar, "ready"), "tray icon stays hidden when taskbar overlay is ready");
        Check(!TrayVisibilityPolicy.ShouldShowTrayIcon(loadedWithTaskbar, "ready_avoided"), "tray icon stays hidden when taskbar overlay is ready_avoided");
        Check(!TrayVisibilityPolicy.ShouldShowTrayIcon(loadedWithTaskbar, "fullscreen_hidden"), "tray icon stays hidden during temporary fullscreen game hiding");
        Check(TrayVisibilityPolicy.ShouldShowTrayIcon(loadedWithTaskbar, "auto_hide_taskbar"), "tray icon auto-restores when taskbar overlay persistently degrades on auto-hide taskbar");
        Check(TrayVisibilityPolicy.ShouldShowTrayIcon(loadedWithTaskbar, "non_horizontal_taskbar"), "tray icon auto-restores when taskbar overlay persistently degrades on vertical taskbar");
        Check(TrayVisibilityPolicy.ShouldShowTrayIcon(loadedWithTaskbar, "plugin_conflict"), "tray icon auto-restores when taskbar overlay persistently degrades on plugin conflict");
        Check(TrayVisibilityPolicy.ShouldShowTrayIcon(loadedWithTaskbar, "disabled"), "tray icon stays visible while taskbar overlay is still disabled/uninitialized");
        Check(TrayVisibilityPolicy.ShouldShowTrayIcon(loadedWithTaskbar, null), "tray icon fails safe to visible on null/unknown taskbar status");

        loadedWithTaskbar.DesktopWidget.Enabled = true;
        Check(!TrayVisibilityPolicy.ShouldShowTrayIcon(loadedWithTaskbar, "auto_hide_taskbar"), "tray icon stays hidden when desktop widget remains enabled as alternative surface");
        loadedWithTaskbar.DesktopWidget.Enabled = false;
        loadedWithTaskbar.TaskbarOverlay.Enabled = false;
        DeviceSettings.SaveBindings(hidePath, loadedWithTaskbar);
        Check(!DeviceSettings.LoadBindings(hidePath).HideTrayIcon, "disabling last alternative surface auto-restores HideTrayIcon=false");
    }

    static void EnvironmentGatingAndDegradationMatrix() {
        Size overlaySize = new Size(220, 28);

        // 1. Missing Shell_TrayWnd (third-party shell)
        var s1 = MakeValidBottomBar();
        s1.HasTaskbarWindow = false;
        var r1 = TaskbarOverlayEvaluator.Evaluate(s1, overlaySize, 0);
        Check(!r1.CanDisplay && r1.StatusCode == "no_explorer_taskbar", "missing Shell_TrayWnd degrades cleanly");

        // 2. Auto-hide taskbar
        var s2 = MakeValidBottomBar();
        s2.AutoHideEnabled = true;
        var r2 = TaskbarOverlayEvaluator.Evaluate(s2, overlaySize, 0);
        Check(!r2.CanDisplay && r2.StatusCode == "auto_hide_taskbar", "auto-hide taskbar degrades cleanly");

        // 3. Side vertical taskbars (left / right, #1184) and top horizontal taskbar (#1157) are supported; unknown edge degrades cleanly
        var s3Unknown = MakeValidBottomBar();
        s3Unknown.TaskbarEdge = -1;
        var r3Unknown = TaskbarOverlayEvaluator.Evaluate(s3Unknown, overlaySize, 0);
        Check(!r3Unknown.CanDisplay && r3Unknown.StatusCode == "unsupported_taskbar_edge", "unknown taskbar edge degrades cleanly");

        var sideItems = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Kind = "mouse", Percent = 78, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "h1", Kind = "headset", Percent = 42, Fresh = true, Charging = true }
        };
        Size sideSize = TaskbarOverlayRenderer.ComputeLogicalSize(sideItems, true, true, 62f);
        Check(sideSize.Width == 56 && sideSize.Height == 100, "side vertical taskbar computes compact adaptive logical size");
        Size narrowSideSize = TaskbarOverlayRenderer.ComputeLogicalSize(sideItems, true, true, 48f);
        Check(narrowSideSize.Width == 42 && narrowSideSize.Width <= 48, "narrow 48px side taskbar adapts overlay width cleanly");
        Size hiDpiNarrow = TaskbarOverlayRenderer.ComputeLogicalSize(sideItems, true, true, 48f / 1.5f);
        Size hiDpiPhys = LayeredSurface.ComputePhysicalSize(hiDpiNarrow, 1.5f);
        Check(hiDpiPhys.Width <= 48, "150% DPI narrow 48px side taskbar fits within physical taskbar width");
        var negMonSide = new TaskbarEnvironmentSnapshot {
            HasTaskbarWindow = true, TaskbarVisible = true, AutoHideEnabled = false,
            TaskbarEdge = TaskbarEnvironmentProbe.EdgeLeft,
            TaskbarRect = new Rectangle(-1920, 0, 62, 1080),
            HasTrayNotifyRect = true, TrayNotifyRect = new Rectangle(-1920, 900, 62, 180),
            PrimaryMonitorBounds = new Rectangle(-1920, 0, 1920, 1080),
            Obstruction = DisplayObstruction.None
        };
        var rNegMon = TaskbarOverlayEvaluator.Evaluate(negMonSide, sideSize, 0);
        Check(rNegMon.CanDisplay && rNegMon.PhysicalLocation.X == -1920 + (62 - sideSize.Width) / 2 && rNegMon.PhysicalLocation.Y == 900 - 10 - sideSize.Height, "negative-coordinate monitor left taskbar positions accurately");

        var s3Left = MakeValidLeftBar(62);
        var r3Left = TaskbarOverlayEvaluator.Evaluate(s3Left, sideSize, 0);
        Check(r3Left.CanDisplay && r3Left.StatusCode == "ready", "left vertical taskbar (#1184) is supported");
        Check(r3Left.PhysicalLocation.X == (62 - sideSize.Width) / 2, "left taskbar horizontally centers overlay inside side bar");
        Check(r3Left.PhysicalLocation.Y == 900 - 10 - sideSize.Height, "left taskbar anchors overlay 10px above TrayNotifyWnd");
        Check(r3Left.StatusMessage.Contains("左侧") && r3Left.StatusMessage.Contains("上方"), "left taskbar status message reports left edge above notify area");

        var s3Right = MakeValidRightBar(62);
        var r3Right = TaskbarOverlayEvaluator.Evaluate(s3Right, sideSize, -30);
        Check(r3Right.CanDisplay && r3Right.StatusCode == "ready", "right vertical taskbar (#1184) is supported");
        Check(r3Right.PhysicalLocation.X == (1920 - 62) + (62 - sideSize.Width) / 2, "right taskbar horizontally centers overlay inside right side bar");
        Check(r3Right.PhysicalLocation.Y == 900 - 10 - sideSize.Height - 30, "right taskbar applies negative offset upward along vertical axis");
        Check(r3Right.StatusMessage.Contains("右侧"), "right taskbar status message reports right edge");

        // Side taskbar upward avoidance around third-party plugins & insufficient top clearance
        var s3LeftAvoid = MakeValidLeftBar(62);
        s3LeftAvoid.OccupiedRects = new List<Rectangle> { new Rectangle(2, 780, 58, 110) };
        var r3LeftAvoid = TaskbarOverlayEvaluator.Evaluate(s3LeftAvoid, sideSize, 0);
        Check(r3LeftAvoid.CanDisplay && r3LeftAvoid.StatusCode == "ready_avoided" && r3LeftAvoid.PhysicalLocation.Y == 780 - 8 - sideSize.Height, "side taskbar shifts upward to avoid third-party plugins");

        var s3LeftCrowded = MakeValidLeftBar(62);
        s3LeftCrowded.OccupiedRects = new List<Rectangle> { new Rectangle(2, 340, 58, 550) };
        var r3LeftCrowded = TaskbarOverlayEvaluator.Evaluate(s3LeftCrowded, sideSize, 0);
        Check(!r3LeftCrowded.CanDisplay && r3LeftCrowded.StatusCode == "plugin_conflict", "crowded side taskbar degrades cleanly to plugin_conflict");

        // Side taskbar fullscreen vs maximized-next-to-bar distinction
        var monBoundsSide = new Rectangle(0, 0, 1920, 1080);
        Check(!TaskbarEnvironmentProbe.IsFullscreenCoveringTaskbar(new Rectangle(62, 0, 1858, 1080), monBoundsSide, new Rectangle(0, 0, 62, 1080)), "maximized window next to left taskbar does NOT count as fullscreen");
        Check(TaskbarEnvironmentProbe.IsFullscreenCoveringTaskbar(new Rectangle(0, 0, 1920, 1080), monBoundsSide, new Rectangle(0, 0, 62, 1080)), "fullscreen game covering left taskbar hides overlay");

        var s3Top = MakeValidTopBar();
        var r3Top = TaskbarOverlayEvaluator.Evaluate(s3Top, overlaySize, 0);
        Check(r3Top.CanDisplay && r3Top.StatusCode == "ready", "top horizontal taskbar (#1157) is supported");
        Check(r3Top.PhysicalLocation.X == 1680 - 10 - 220, "top taskbar places overlay 10px left of TrayNotifyWnd");
        Check(r3Top.PhysicalLocation.Y == (48 - 28) / 2, "top taskbar vertically centers overlay inside top bar");
        Check(r3Top.StatusMessage.Contains("顶部"), "top taskbar status message reports top edge");

        // Top taskbar plugin avoidance and Windhawk/ExplorerPatcher edge geometry inference
        var s3TopAvoid = MakeValidTopBar();
        s3TopAvoid.OccupiedRects = new List<Rectangle> { new Rectangle(1500, 2, 160, 44) };
        var r3TopAvoid = TaskbarOverlayEvaluator.Evaluate(s3TopAvoid, overlaySize, 0);
        Check(r3TopAvoid.CanDisplay && r3TopAvoid.StatusCode == "ready_avoided" && r3TopAvoid.PhysicalLocation.X == 1500 - 8 - 220 && r3TopAvoid.PhysicalLocation.Y == 10, "top taskbar avoids third-party plugins cleanly");

        var monBounds = new Rectangle(0, 0, 1920, 1080);
        Check(TaskbarEnvironmentProbe.ResolveTaskbarEdge(TaskbarEnvironmentProbe.EdgeBottom, new Rectangle(0, 0, 1920, 48), monBounds) == TaskbarEnvironmentProbe.EdgeTop, "geometry overrides stale ABM bottom edge when Shell_TrayWnd sits on top (Windhawk/ExplorerPatcher)");
        Check(TaskbarEnvironmentProbe.ResolveTaskbarEdge(-1, new Rectangle(0, 0, 1920, 48), monBounds) == TaskbarEnvironmentProbe.EdgeTop, "infers top edge when ABM_GETTASKBARPOS fails");
        Check(TaskbarEnvironmentProbe.ResolveTaskbarEdge(-1, new Rectangle(0, 1032, 1920, 48), monBounds) == TaskbarEnvironmentProbe.EdgeBottom, "infers bottom edge when ABM_GETTASKBARPOS fails");
        Check(TaskbarEnvironmentProbe.ResolveTaskbarEdge(-1, new Rectangle(0, 0, 62, 1080), monBounds) == TaskbarEnvironmentProbe.EdgeLeft, "infers left vertical edge from geometry");
        Check(!TaskbarEnvironmentProbe.IsFullscreenCoveringTaskbar(new Rectangle(0, 48, 1920, 1032), monBounds, new Rectangle(0, 0, 1920, 48)), "maximized window below top taskbar does NOT count as fullscreen");
        Check(TaskbarEnvironmentProbe.IsFullscreenCoveringTaskbar(new Rectangle(0, 0, 1920, 1080), monBounds, new Rectangle(0, 0, 1920, 48)), "fullscreen game covering top taskbar hides overlay");

        // 4. Fullscreen & game obstruction matrix
        var s4 = MakeValidBottomBar();
        s4.Obstruction = DisplayObstruction.Fullscreen;
        var r4 = TaskbarOverlayEvaluator.Evaluate(s4, overlaySize, 0);
        Check(!r4.CanDisplay && r4.StatusCode == "fullscreen_hidden", "fullscreen app hides overlay");

        var s4Uncertain = MakeValidBottomBar();
        s4Uncertain.Obstruction = DisplayObstruction.UncertainFullscreen;
        var r4Uncertain = TaskbarOverlayEvaluator.Evaluate(s4Uncertain, overlaySize, 0);
        Check(!r4Uncertain.CanDisplay && r4Uncertain.StatusCode == "fullscreen_hidden", "uncertain fullscreen (e.g. scaled/non-native game) hides overlay");

        var s4Covered = MakeValidBottomBar();
        s4Covered.Obstruction = DisplayObstruction.None;
        s4Covered.TaskbarCoveredByFullscreen = true;
        var r4Covered = TaskbarOverlayEvaluator.Evaluate(s4Covered, overlaySize, 0);
        Check(!r4Covered.CanDisplay && r4Covered.StatusCode == "fullscreen_hidden", "unfocused borderless game covering taskbar hides overlay");

        var s4D3d = MakeValidBottomBar();
        s4D3d.Obstruction = DisplayObstruction.None;
        s4D3d.NotificationState = 3; // QUNS_RUNNING_D3D_FULLSCREEN
        var r4D3d = TaskbarOverlayEvaluator.Evaluate(s4D3d, overlaySize, 0);
        Check(!r4D3d.CanDisplay && r4D3d.StatusCode == "fullscreen_hidden", "D3D exclusive fullscreen hides overlay");

        var s4Pres = MakeValidBottomBar();
        s4Pres.Obstruction = DisplayObstruction.None;
        s4Pres.NotificationState = 4; // QUNS_PRESENTATION_MODE
        var r4Pres = TaskbarOverlayEvaluator.Evaluate(s4Pres, overlaySize, 0);
        Check(!r4Pres.CanDisplay && r4Pres.StatusCode == "fullscreen_hidden", "presentation mode hides overlay");

        var s4Max = MakeValidBottomBar();
        s4Max.Obstruction = DisplayObstruction.Maximized;
        s4Max.TaskbarCoveredByFullscreen = false;
        s4Max.NotificationState = 5;
        var r4Max = TaskbarOverlayEvaluator.Evaluate(s4Max, overlaySize, 0);
        Check(r4Max.CanDisplay && r4Max.StatusCode == "ready", "normal maximized window keeps overlay visible");

        // Multi-monitor & taskbar intersection geometry checks
        var mon1 = new Rectangle(0, 0, 1920, 1080);
        var bar1 = new Rectangle(0, 1032, 1920, 48);
        Check(TaskbarEnvironmentProbe.IsFullscreenCoveringTaskbar(new Rectangle(0, 0, 1920, 1080), mon1, bar1), "borderless game covering primary monitor covers taskbar");
        Check(!TaskbarEnvironmentProbe.IsFullscreenCoveringTaskbar(new Rectangle(1920, 0, 1920, 1080), mon1, bar1), "fullscreen window on side-by-side secondary monitor does NOT cover primary taskbar");
        Check(!TaskbarEnvironmentProbe.IsFullscreenCoveringTaskbar(new Rectangle(0, 0, 1920, 1032), mon1, bar1), "normal maximized window ending at taskbar top does NOT cover taskbar");
        Check(!TaskbarEnvironmentProbe.IsFullscreenCoveringTaskbar(new Rectangle(1500, 1034, 160, 44), mon1, bar1), "third-party taskbar plugin does NOT count as fullscreen");

        // 5. Insufficient horizontal width
        var s5 = MakeValidBottomBar();
        s5.TaskbarRect = new Rectangle(0, 1032, 640, 48);
        s5.TrayNotifyRect = new Rectangle(350, 1032, 290, 48);
        var r5 = TaskbarOverlayEvaluator.Evaluate(s5, new Size(240, 28), 0);
        Check(!r5.CanDisplay && r5.StatusCode == "insufficient_space", "insufficient taskbar width degrades cleanly");

        // 6. Standard bottom taskbar placement & vertical centering
        var s6 = MakeValidBottomBar();
        var r6 = TaskbarOverlayEvaluator.Evaluate(s6, overlaySize, 0);
        Check(r6.CanDisplay && r6.StatusCode == "ready", "valid bottom taskbar is ready");
        Check(r6.PhysicalLocation.X == 1680 - 10 - 220, "placed 10px left of TrayNotifyWnd");
        Check(r6.PhysicalLocation.Y == 1032 + (48 - 28) / 2, "vertically centered inside taskbar");

        // 7. Offset clamping keeps overlay inside safe zone ([-1200, 0] and safeMinX)
        var r7Left = TaskbarOverlayEvaluator.Evaluate(s6, overlaySize, -400);
        Check(r7Left.CanDisplay && r7Left.PhysicalLocation.X == 1680 - 10 - 220 - 400, "negative offset -400 shifts left cleanly within 1920px safe area");
        var r7SafeMin = TaskbarOverlayEvaluator.Evaluate(s6, overlaySize, -1500);
        Check(r7SafeMin.CanDisplay && r7SafeMin.PhysicalLocation.X == 1920 / 3, "large negative offset clamps at safeMinX");

        var s4k = MakeValidBottomBar();
        s4k.TaskbarRect = new Rectangle(0, 2112, 3840, 48);
        s4k.TrayNotifyRect = new Rectangle(3500, 2112, 340, 48);
        s4k.PrimaryMonitorBounds = new Rectangle(0, 0, 3840, 2160);
        var r7MinClamp = TaskbarOverlayEvaluator.Evaluate(s4k, overlaySize, -1500);
        Check(r7MinClamp.CanDisplay && r7MinClamp.PhysicalLocation.X == 3500 - 10 - 220 - 1200, "4K taskbar clamps negative offset at -1200");

        var r7Right = TaskbarOverlayEvaluator.Evaluate(s6, overlaySize, 200);
        Check(r7Right.CanDisplay && r7Right.PhysicalLocation.X == 1680 - 10 - 220, "positive offset never overlaps TrayNotifyWnd");

        // 8. Third-party plugin collision avoidance (5 scenarios)
        var c1 = MakeValidBottomBar();
        c1.OccupiedRects = new List<Rectangle> { new Rectangle(1500, 1034, 160, 44) };
        var cr1 = TaskbarOverlayEvaluator.Evaluate(c1, overlaySize, 0);
        Check(cr1.CanDisplay && cr1.StatusCode == "ready_avoided" && cr1.PhysicalLocation.X == 1500 - 8 - 220, "single overlapping plugin triggers left avoidance (ready_avoided)");

        var c2 = MakeValidBottomBar();
        c2.OccupiedRects = new List<Rectangle> {
            new Rectangle(1500, 1034, 160, 44),
            new Rectangle(1240, 1034, 180, 44)
        };
        var cr2 = TaskbarOverlayEvaluator.Evaluate(c2, overlaySize, 0);
        Check(cr2.CanDisplay && cr2.StatusCode == "ready_avoided" && cr2.PhysicalLocation.X == 1240 - 8 - 220, "two plugins trigger chained left avoidance");

        var c3 = MakeValidBottomBar();
        c3.OccupiedRects = new List<Rectangle> { new Rectangle(800, 1034, 160, 44) };
        var cr3 = TaskbarOverlayEvaluator.Evaluate(c3, overlaySize, 0);
        Check(cr3.CanDisplay && cr3.StatusCode == "ready" && cr3.PhysicalLocation.X == 1680 - 10 - 220, "distant plugin does not trigger avoidance");

        var c4 = MakeValidBottomBar();
        c4.OccupiedRects = new List<Rectangle> { new Rectangle(750, 1034, 900, 44) };
        var cr4 = TaskbarOverlayEvaluator.Evaluate(c4, overlaySize, 0);
        Check(!cr4.CanDisplay && cr4.StatusCode == "plugin_conflict", "insufficient space after plugin avoidance degrades to plugin_conflict");

        var c5 = MakeValidBottomBar();
        c5.OccupiedRects = new List<Rectangle> { new Rectangle(1250, 1034, 150, 44) };
        var cr5 = TaskbarOverlayEvaluator.Evaluate(c5, overlaySize, -200);
        Check(cr5.CanDisplay && cr5.StatusCode == "ready_avoided" && cr5.PhysicalLocation.X == 1250 - 8 - 220, "manual negative offset still avoids overlapping plugin to the left");
    }

    static void LiveControllerLifecycleAndDegradation() {
        var pref = new AudioBindings { ThemeStyle = "graphite", Theme = "dark", RememberReadings = false };
        DeviceSettings.UseTransientConfiguration(pref);
        string settingsPath = Path.Combine(output, "tb-settings.json");

        using (var owner = new TrayContext(false,
            delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 84, TimestampUtc = DateTime.UtcNow } }; },
            delegate(int s) { return null; },
            null, null, false, null, null, null, delegate { return false; },
            null, null, null, null,
            delegate(AudioBindings s) { DeviceSettings.SaveBindings(settingsPath, s); DeviceSettings.UseTransientConfiguration(s); })) {
            ((System.Windows.Forms.Timer)Field(owner, "refresh")).Stop();
            owner.Current = new BatteryReading { Percent = 84, TimestampUtc = DateTime.UtcNow };
            owner.NativeMousePresent = true;
            owner.GenericReady = true;
            owner.WirelessDevices = new[] {
                new WirelessDevice { Id = "kb-1", Name = "ATK75", Kind = "keyboard", Transport = "2.4 GHz", Percent = 62, Fresh = true, Online = true, ConnectionState = "connected" },
                new WirelessDevice { Id = "hs-1", Name = "ROG Delta II", Kind = "headset", Transport = "2.4 GHz", Percent = 14, Fresh = true, Online = true, ConnectionState = "connected", Charging = true }
            };

            // Use deterministic injected probe on a standalone controller
            bool autoHide = false;
            bool gameFullscreen = false;
            using (var ctrl = new TaskbarBatteryOverlayController(owner, delegate {
                var snap = MakeValidBottomBar();
                snap.AutoHideEnabled = autoHide;
                snap.TaskbarCoveredByFullscreen = gameFullscreen;
                return snap;
            })) {
                ctrl.ApplySettings();
                Check(!ctrl.IsRunning && ctrl.StatusCode == "disabled", "controller stays inactive when disabled");

                var next = DeviceSettings.Current;
                next.TaskbarOverlay.Enabled = true;
                owner.SavePreferences(next);
                ctrl.ApplySettings();
                Check(ctrl.IsRunning && ctrl.StatusCode == "ready" && ctrl.ActiveForm.OverlayVisible, "controller creates and shows overlay when enabled on valid taskbar");

                // Simulate entering fullscreen/borderless game covering taskbar
                gameFullscreen = true;
                ctrl.NotifyDataChanged();
                Check(ctrl.StatusCode == "fullscreen_hidden" && !ctrl.ActiveForm.OverlayVisible, "controller automatically hides overlay during fullscreen game");

                // Recover when leaving game
                gameFullscreen = false;
                ctrl.NotifyDataChanged();
                Check(ctrl.StatusCode == "ready" && ctrl.ActiveForm.OverlayVisible, "controller restores overlay after exiting fullscreen game");

                // Simulate system switching to auto-hide taskbar
                autoHide = true;
                ctrl.NotifyDataChanged();
                Check(ctrl.StatusCode == "auto_hide_taskbar" && !ctrl.ActiveForm.OverlayVisible, "controller automatically hides overlay on auto-hide taskbar");

                // Recover when auto-hide turned off
                autoHide = false;
                ctrl.NotifyTaskbarRecreated();
                Check(ctrl.StatusCode == "ready" && ctrl.ActiveForm.OverlayVisible, "controller recovers on TaskbarCreated");

                // Disable -> closes & disposes form cleanly
                next = DeviceSettings.Current;
                next.TaskbarOverlay.Enabled = false;
                owner.SavePreferences(next);
                ctrl.ApplySettings();
                Check(!ctrl.IsRunning && ctrl.StatusCode == "disabled", "disabling disposes overlay form cleanly");

                // Live TrayContext tray visibility with DesktopWidget + HideTrayIcon (#1129)
                Check(owner.EffectiveTrayIconVisible, "tray icon starts visible");
                next = DeviceSettings.Current;
                next.DesktopWidget.Enabled = true;
                next.HideTrayIcon = true;
                owner.SavePreferences(next);
                owner.ConfigurationChanged(false);
                Check(!owner.EffectiveTrayIconVisible, "tray icon hides when HideTrayIcon=true and alternative surface is active");
                next = DeviceSettings.Current;
                next.DesktopWidget.Enabled = false;
                owner.SavePreferences(next);
                owner.ConfigurationChanged(false);
                Check(!DeviceSettings.Current.HideTrayIcon && owner.EffectiveTrayIconVisible, "disabling last alternative surface automatically restores tray icon");
            }
            owner.ExitThread();
        }
    }

    static void RecoveryPolicyStateMachine() {
        var policy = new TaskbarOverlayRecoveryPolicy(3);
        Check(!policy.IsPersistentlyDegraded && policy.RecreateCount == 0, "policy starts clean");

        // Commit failures: 1st degrades transiently, 2nd requests handle recreation
        Check(policy.ObserveCommitResult(false, 87) == TaskbarOverlayRecoveryAction.DegradeCommitFailed, "first commit failure degrades cleanly");
        Check(!policy.IsPersistentlyDegraded && policy.LastWin32Error == 87, "records Win32 error without persistent latch yet");
        Check(policy.ObserveCommitResult(false, 87) == TaskbarOverlayRecoveryAction.RecreateHandle, "second consecutive commit failure triggers recreate");
        Check(policy.RecreateCount == 1 && policy.ConsecutiveCommitFailures == 0, "recreate increments budget and resets consecutive counter");

        // Commit recovery resets error and counters; sustained healthy frames replenish budget
        Check(policy.ObserveCommitResult(true, 0) == TaskbarOverlayRecoveryAction.None, "successful commit clears error");
        Check(policy.LastWin32Error == 0, "last Win32 error cleared on success");
        for (int i = 0; i < TaskbarOverlayRecoveryPolicy.HealthyFramesBeforeBudgetReset; i++) policy.RecordHealthyFrame();
        Check(policy.RecreateCount == 0, "sustained healthy frames replenish recreate budget");

        // Exhaust commit recreate budget -> persistent degradation latch (no infinite loop)
        for (int r = 0; r < 3; r++) {
            Check(policy.ObserveCommitResult(false, 1400) == TaskbarOverlayRecoveryAction.DegradeCommitFailed, "pre-recreate failure #" + r);
            Check(policy.ObserveCommitResult(false, 1400) == TaskbarOverlayRecoveryAction.RecreateHandle, "bounded recreate #" + (r + 1));
        }
        Check(policy.RecreateCount == 3 && !policy.IsPersistentlyDegraded, "budget reached 3");
        Check(policy.ObserveCommitResult(false, 1400) == TaskbarOverlayRecoveryAction.DegradeCommitFailed, "post-budget failure 1");
        Check(policy.ObserveCommitResult(false, 1400) == TaskbarOverlayRecoveryAction.DegradeCommitFailed, "post-budget failure 2 stays degraded instead of recreating");
        Check(policy.IsPersistentlyDegraded && policy.IsDegradedCommitFailed && policy.RecreateCount == 3, "commit failure latches persistent degradation at cap");

        policy.ResetForManualRecreate();
        Check(!policy.IsPersistentlyDegraded && policy.RecreateCount == 0, "manual reset clears persistent latch and budget");

        // Z-order behind Shell_TrayWnd: 2 promotes -> 3rd triggers recreate -> cap latches zorder_occluded
        for (int r = 0; r < 3; r++) {
            Check(policy.ObserveVisibility(true, true) == TaskbarOverlayRecoveryAction.PromoteZOrder, "behind tick 1 promotes Z-order");
            Check(policy.ObserveVisibility(true, true) == TaskbarOverlayRecoveryAction.PromoteZOrder, "behind tick 2 promotes Z-order");
            Check(policy.ObserveVisibility(true, true) == TaskbarOverlayRecoveryAction.RecreateHandle, "behind tick 3 triggers recreate #" + (r + 1));
        }
        Check(policy.ObserveVisibility(true, true) == TaskbarOverlayRecoveryAction.PromoteZOrder, "post-budget behind tick 1");
        Check(policy.ObserveVisibility(true, true) == TaskbarOverlayRecoveryAction.PromoteZOrder, "post-budget behind tick 2");
        Check(policy.ObserveVisibility(true, true) == TaskbarOverlayRecoveryAction.DegradeOccluded, "post-budget behind tick 3 degrades to occluded");
        Check(policy.IsPersistentlyDegraded && policy.IsDegradedOccluded && policy.RecreateCount == 3, "Z-order occlusion latches persistent degradation at cap");

        // Fail-safe tray icon restoration for all new degraded statuses (#1193)
        var pref = new AudioBindings { HideTrayIcon = true };
        pref.TaskbarOverlay.Enabled = true;
        Check(TrayVisibilityPolicy.ShouldShowTrayIcon(pref, "commit_failed"), "tray icon auto-restores when overlay commit fails");
        Check(TrayVisibilityPolicy.ShouldShowTrayIcon(pref, "zorder_occluded"), "tray icon auto-restores when overlay is occluded behind taskbar");
        Check(TrayVisibilityPolicy.ShouldShowTrayIcon(pref, "dwm_cloaked"), "tray icon auto-restores when overlay is DWM cloaked");
    }

    static void ControllerRecoveryAndDiagnosticsExposure() {
        var pref = new AudioBindings { ThemeStyle = "graphite", Theme = "dark", RememberReadings = false };
        pref.TaskbarOverlay.Enabled = false;
        DeviceSettings.UseTransientConfiguration(pref);
        string settingsPath = Path.Combine(output, "tb-recovery-settings.json");

        using (var owner = new TrayContext(false,
            delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 84, TimestampUtc = DateTime.UtcNow } }; },
            delegate(int s) { return null; },
            null, null, false, null, null, null, delegate { return false; },
            null, null, null, null,
            delegate(AudioBindings s) { DeviceSettings.SaveBindings(settingsPath, s); DeviceSettings.UseTransientConfiguration(s); })) {
            ((System.Windows.Forms.Timer)Field(owner, "refresh")).Stop();
            owner.Current = new BatteryReading { Percent = 84, TimestampUtc = DateTime.UtcNow };
            owner.NativeMousePresent = true;
            owner.GenericReady = true;

            // Default disabled: taskbar overlay status stays disabled until opted in
            Check(owner.TaskbarOverlayStatusCode == "disabled", "TaskbarOverlayStatusCode is disabled when feature is off");

            // 1. Commit failure -> bounded auto-recreate -> automatic recovery + managed Visible sync
            var next = DeviceSettings.Current;
            next.TaskbarOverlay.Enabled = true;
            owner.SavePreferences(next);

            int commitAttempts = 0;
            int failCount = 2;
            bool behindTaskbar = false;
            bool selfCloaked = false;
            bool shellFlyoutActive = false;
            using (var ctrl = new TaskbarBatteryOverlayController(
                owner,
                delegate {
                    var snap = MakeValidTopBar();
                    snap.SelfBehindTaskbar = behindTaskbar;
                    snap.SelfCloaked = selfCloaked;
                    snap.ShellFlyoutActive = shellFlyoutActive;
                    return snap;
                },
                delegate(IntPtr hwnd, Point loc, Size logical, float scale, byte opacity, Action<Graphics, SizeF> paint, out int err) {
                    commitAttempts++;
                    if (commitAttempts <= failCount) {
                        err = 87;
                        return false;
                    }
                    err = 0;
                    return true;
                })) {
                ctrl.ApplySettings();
                Check(ctrl.IsRunning && ctrl.StatusCode == "commit_failed" && !ctrl.ActiveForm.OverlayVisible, "first commit failure surfaces commit_failed instead of pretending visible");
                Check(ctrl.ActiveForm.LastCommitError == 87, "captures exact Win32 error code");
                Check(ctrl.ShortStatusLabel == "像素提交失败", "exposes concise short status label for commit failure");
                Check(ctrl.DiagnosticText.Contains("commit_failed") && ctrl.DiagnosticText.Contains("Win32错误=87"), "DiagnosticText includes status code and Win32 error");

                var firstForm = ctrl.ActiveForm;
                ctrl.NotifyDataChanged();
                Check(ctrl.RecreateCount == 1 && ctrl.LastRecoveryReason == "commit_failed", "second consecutive commit failure auto-recreates overlay form");
                Check(ctrl.ActiveForm != null && ctrl.ActiveForm != firstForm, "auto-recreate replaces the underlying HWND form instance");
                Check(ctrl.StatusCode == "ready" && ctrl.ActiveForm.OverlayVisible && ctrl.ActiveForm.Visible, "recreated form commits cleanly and keeps managed Form.Visible synced");
                Check(ctrl.ActiveForm.LastCommittedHandle == ctrl.ActiveForm.Handle && ctrl.ActiveForm.LastCommittedHandle != IntPtr.Zero, "tracks handle generation of last successful commit");

                // 1b. DWM cloaked detection waits without spinning recreates, then repaints cleanly on uncloak
                selfCloaked = true;
                int recreatesBeforeCloak = ctrl.RecreateCount;
                ctrl.NotifyPopupStateChanged();
                Check(ctrl.StatusCode == "dwm_cloaked" && ctrl.ShortStatusLabel == "被系统合成隐藏" && ctrl.RecreateCount == recreatesBeforeCloak, "DWM cloaked state surfaces dwm_cloaked without spinning recreations");
                selfCloaked = false;
                int commitsBeforeUncloak = commitAttempts;
                ctrl.NotifyPopupStateChanged();
                Check(ctrl.StatusCode == "ready" && commitAttempts > commitsBeforeUncloak, "uncloaking forces fresh pixel commit and returns to ready");

                // 1c. Win11 Quick Settings / WiFi / Volume shell flyout (#1468):
                // While a transient shell flyout is active, pause occlusion counting so we never hide or burn recreate budget.
                Check(DesktopDisplayWatch.IsShellClassName("ControlCenterWindow") && DesktopDisplayWatch.IsShellClassName("XamlExplorerHostIslandWindow"), "Win11 Quick Settings / XAML flyout classes are recognized as shell windows");
                Check(DesktopDisplayWatch.IsShellFlyoutClassName("ControlCenterWindow") && DesktopDisplayWatch.IsShellFlyoutClassName("XamlExplorerHostIslandWindow") && DesktopDisplayWatch.IsShellFlyoutClassName("TopLevelWindowForOverflowXamlIsland"), "Win11 flyout classes are recognized by IsShellFlyoutClassName");
                shellFlyoutActive = true;
                behindTaskbar = true;
                int recreatesBeforeFlyout = ctrl.RecreateCount;
                int bouncesBeforeFlyout = ctrl.ActiveForm.ZBounceCount;
                int commitsBeforeFlyout = commitAttempts;
                for (int i = 0; i < 10; i++) ctrl.NotifyPopupStateChanged();
                Check(ctrl.StatusCode == "ready" && ctrl.ActiveForm.OverlayVisible && ctrl.ActiveForm.Visible, "Win11 WiFi/Volume flyout keeps overlay healthy and never degrades to zorder_occluded (#1468)");
                Check(ctrl.RecreateCount == recreatesBeforeFlyout && ctrl.ActiveForm.ZBounceCount == bouncesBeforeFlyout && commitAttempts == commitsBeforeFlyout, "shell flyout pauses recreate budget, Z-bounce, and redundant commits");
                shellFlyoutActive = false;

                // 2. Z-order occlusion behind top Shell_TrayWnd (#1193 + #1468):
                // Tick 1 lifts gently via HWND_TOPMOST only (no NOTOPMOST bounce, no redundant repaint) to avoid hover/click flicker;
                // Tick 2 falls back to NOTOPMOST->TOPMOST bounce; Tick 3 triggers bounded auto-recreate.
                int beforePromotes = ctrl.ActiveForm.ZPromoteCount;
                int beforeBounces = ctrl.ActiveForm.ZBounceCount;
                int beforeGentleCommits = commitAttempts;
                ctrl.NotifyPopupStateChanged(); // behind tick 1 -> gentle HWND_TOPMOST lift only
                Check(ctrl.ActiveForm.ZPromoteCount == beforePromotes + 1 && ctrl.ActiveForm.ZBounceCount == beforeBounces && commitAttempts == beforeGentleCommits && ctrl.StatusCode == "ready", "behind tick 1 lifts gently without NOTOPMOST bounce or redundant commit (#1468)");
                ctrl.NotifyPopupStateChanged(); // behind tick 2 -> fallback NOTOPMOST->TOPMOST bounce
                Check(ctrl.ActiveForm.ZBounceCount == beforeBounces + 1 && ctrl.StatusCode == "ready", "behind tick 2 falls back to NOTOPMOST->TOPMOST bounce");
                int recreatesBefore = ctrl.RecreateCount;
                ctrl.NotifyPopupStateChanged(); // behind tick 3 -> auto recreate #2
                Check(ctrl.RecreateCount == recreatesBefore + 1 && ctrl.LastRecoveryReason == "zorder_occluded", "persistent behind-taskbar triggers bounded auto-recreate");

                // Exhaust remaining recreate budget while still behind taskbar
                for (int i = 0; i < 8; i++) ctrl.NotifyDataChanged();
                Check(ctrl.StatusCode == "zorder_occluded" && !ctrl.ActiveForm.OverlayVisible && !ctrl.ActiveForm.Visible, "exhausted Z-order recovery degrades cleanly to zorder_occluded and hides");
                Check(ctrl.ShortStatusLabel == "被任务栏遮挡", "exposes concise short status label for Z-order occlusion");
                int commitsAtLatch = commitAttempts;
                ctrl.NotifyDataChanged();
                ctrl.NotifyDataChanged();
                Check(commitAttempts == commitsAtLatch && ctrl.StatusCode == "zorder_occluded", "persistent degradation latch prevents 400ms show/hide churn");

                // Manual recreate clears latch and recovers cleanly
                behindTaskbar = false;
                Check(ctrl.RecreateOverlay("manual", true), "manual recreate succeeds");
                Check(ctrl.StatusCode == "ready" && ctrl.ActiveForm.OverlayVisible && ctrl.ActiveForm.Visible, "manual recreate restores overlay cleanly");

                // 3. Post-update (--show-updated) scheduled recovery
                int beforePostUpdate = ctrl.RecreateCount;
                ctrl.SchedulePostUpdateRecovery(60);
                var deadline = DateTime.UtcNow.AddMilliseconds(1200);
                while (ctrl.RecreateCount == beforePostUpdate && DateTime.UtcNow < deadline) {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(20);
                }
                Check(ctrl.RecreateCount == beforePostUpdate + 1 && ctrl.LastRecoveryReason == "post_update", "post-update recovery timer recreates overlay once message loop is active");
                Check(ctrl.StatusCode == "ready" && ctrl.ActiveForm.OverlayVisible, "overlay remains healthy after post-update recreate");
            }

            // 4. Diagnostics exposure across DiagnosticSummary and ControlCenterForm
            string summary = owner.DiagnosticSummary();
            Check(summary.Contains("任务栏浮层："), "DiagnosticSummary includes taskbar overlay line when enabled");

            using (var cc = new ControlCenterForm(owner, ControlCenterPage.Diagnostics, delegate { }, delegate { })) {
                bool foundStatus = false;
                bool foundRecreateBtn = false;
                Action<Control> walk = null;
                walk = delegate(Control parent) {
                    foreach (Control child in parent.Controls) {
                        if (child.Text != null) {
                            if (child.Text.Contains("任务栏浮层状态")) foundStatus = true;
                            if (child.Text == "重建浮层") foundRecreateBtn = true;
                        }
                        if (child.HasChildren) walk(child);
                    }
                };
                walk(cc);
                Check(foundStatus && foundRecreateBtn, "Control Center Diagnostics page surfaces taskbar overlay status and manual recreate button");
            }

            owner.ExitThread();
        }
    }

    static void SixDeviceCapacityAndSpaceStepDown() {
        var six = new List<TaskbarOverlayRenderer.Item>();
        for (int i = 0; i < 6; i++) {
            six.Add(new TaskbarOverlayRenderer.Item {
                Id = "dev-" + i,
                Name = "Device " + (i + 1),
                Kind = i % 3 == 0 ? "mouse" : (i % 3 == 1 ? "keyboard" : "headset"),
                Percent = 100 - i * 12,
                Fresh = true,
                Charging = i == 0
            });
        }
        Size sz6Icons = TaskbarOverlayRenderer.ComputeLogicalSize(six, true);
        Size sz6Nums = TaskbarOverlayRenderer.ComputeLogicalSize(six, false);
        Check(sz6Icons.Width == 442 && sz6Icons.Height == 28, "6-device horizontal overlay with icons measures 442x28");
        Check(sz6Nums.Width == 322 && sz6Nums.Height == 28, "6-device horizontal overlay numbers-only measures 322x28");
        var darkPal = ThemePalette.For("graphite", true);
        using (var bmp = LayeredSurface.RenderToBitmap(sz6Icons, 1f, delegate(Graphics g, SizeF s) { TaskbarOverlayRenderer.Paint(g, s, six, true, darkPal, true); })) {
            Check(bmp.Width == 442 && bmp.Height == 28 && bmp.GetPixel(bmp.Width - 20, bmp.Height / 2).A > 0, "6-device taskbar overlay renders full width cleanly");
        }

        // Standard 1920x1080 taskbar fits all 6 devices without step-down
        var wideSnap = MakeValidBottomBar();
        List<TaskbarOverlayRenderer.Item> fittedWide;
        Size logWide, physWide;
        var wideRes = TaskbarOverlayEvaluator.EvaluateFittingItems(wideSnap, six, true, false, 48f, 1f, 0, out fittedWide, out logWide, out physWide);
        Check(wideRes.CanDisplay && fittedWide.Count == 6 && !wideRes.StatusMessage.Contains("自动展示前"),
            "1920px horizontal taskbar displays all 6 devices when configured");

        // Tight horizontal taskbar (e.g. narrow screen / wide tray area) steps down gracefully instead of hiding entirely
        var tightSnap = MakeValidBottomBar();
        tightSnap.TaskbarRect = new Rectangle(0, 1032, 960, 48);
        tightSnap.TrayNotifyRect = new Rectangle(620, 1032, 340, 48);
        tightSnap.PrimaryMonitorBounds = new Rectangle(0, 0, 960, 1080);
        List<TaskbarOverlayRenderer.Item> fittedTight;
        Size logTight, physTight;
        var tightRes = TaskbarOverlayEvaluator.EvaluateFittingItems(tightSnap, six, true, false, 48f, 1f, 0, out fittedTight, out logTight, out physTight);
        Check(tightRes.CanDisplay && fittedTight.Count >= 1 && fittedTight.Count < 6 && tightRes.StatusMessage.Contains("自动展示前"),
            "Narrow horizontal taskbar steps down gracefully from 6 items to " + fittedTight.Count + " instead of disappearing");

        // Impossibly cramped taskbar still fails safely with insufficient_space
        var tinySnap = MakeValidBottomBar();
        tinySnap.TaskbarRect = new Rectangle(0, 1032, 400, 48);
        tinySnap.TrayNotifyRect = new Rectangle(210, 1032, 190, 48);
        tinySnap.PrimaryMonitorBounds = new Rectangle(0, 0, 400, 1080);
        List<TaskbarOverlayRenderer.Item> fittedTiny;
        Size logTiny, physTiny;
        var tinyRes = TaskbarOverlayEvaluator.EvaluateFittingItems(tinySnap, six, true, false, 48f, 1f, 0, out fittedTiny, out logTiny, out physTiny);
        Check(!tinyRes.CanDisplay && tinyRes.StatusCode == "insufficient_space" && fittedTiny.Count == 1,
            "Taskbar unable to fit even 1 item still degrades with insufficient_space");
    }

    static void ShowcaseIsolationFromTaskbarOverlay() {
        var origPref = DeviceSettings.Current.Clone();
        try {
            var pref = origPref.Clone();
            pref.ShowcaseDevices = new List<ShowcaseDeviceEntry> {
                new ShowcaseDeviceEntry { Id = "showcase:custom:TBWALL01", Name = "Desk Keyboard", Kind = "keyboard", AudioRole = "none", ShowInTrayPanel = true },
                new ShowcaseDeviceEntry { Id = "showcase:audio:TBMIC001", Name = "Desk USB Mic", Kind = "mic", AudioRole = "input", InputEndpointId = "ep-mic-tb", ShowInTrayPanel = true }
            };
            DeviceSettings.UseTransientConfiguration(pref);
            using (var owner = new TrayContext(false,
                delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 80, TimestampUtc = DateTime.UtcNow } }; },
                null, null,
                delegate { return new AudioReading { Devices = new[] { new AudioDeviceChoice { Id = "ep-mic-tb", Name = "Desk USB Mic", Flow = 1, Muted = false } } }; },
                false, null, null, null, delegate { return false; }, null, null, null, null, null)) {
                owner.NativeMousePresent = true;
                owner.Current = new BatteryReading { Percent = 80, TimestampUtc = DateTime.UtcNow };
                var collected = TaskbarOverlayRenderer.CollectItems(owner, 6, false);
                Check(collected.Exists(delegate(TaskbarOverlayRenderer.Item it) { return it.Id == "native:mouse"; }), "taskbar overlay keeps real battery mouse");
                Check(!collected.Exists(delegate(TaskbarOverlayRenderer.Item it) { return AudioBindings.IsShowcaseDeviceKey(it.Id); }),
                    "taskbar overlay strictly excludes both pure and tray-synced showcase cards");
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }

    static void RenderShowcasePng() {
        var items = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Name = "ATK A9 Air+", Kind = "mouse", Percent = 84, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "k1", Name = "ATK75", Kind = "keyboard", Percent = 62, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "h1", Name = "ROG Delta II", Kind = "headset", Percent = 14, Fresh = true, Charging = true, Low = true }
        };

        Size szIcons = TaskbarOverlayRenderer.ComputeLogicalSize(items, true);
        Size szNums = TaskbarOverlayRenderer.ComputeLogicalSize(items, false);
        Size szVertIcons = TaskbarOverlayRenderer.ComputeLogicalSize(items, true, true, 62f);
        Size szVertNums = TaskbarOverlayRenderer.ComputeLogicalSize(items, false, true, 54f);
        var darkPal = ThemePalette.For("graphite", true);
        var lightPal = ThemePalette.For("graphite", false);

        using (var bVertDark = LayeredSurface.RenderToBitmap(szVertIcons, 2f, delegate(Graphics g, SizeF s) { TaskbarOverlayRenderer.Paint(g, s, items, true, darkPal, true, true); }))
        using (var bVertLight = LayeredSurface.RenderToBitmap(szVertNums, 2f, delegate(Graphics g, SizeF s) { TaskbarOverlayRenderer.Paint(g, s, items, false, lightPal, false, true); })) {
            Check(bVertDark.Width == szVertIcons.Width * 2 && bVertDark.Height == szVertIcons.Height * 2 && bVertDark.GetPixel(bVertDark.Width / 2, bVertDark.Height / 2).A > 0, "vertical side taskbar overlay renders non-empty dark bitmap");
            Check(bVertLight.Width == szVertNums.Width * 2 && bVertLight.Height == szVertNums.Height * 2 && bVertLight.GetPixel(bVertLight.Width / 2, bVertLight.Height / 2).A > 0, "vertical side taskbar overlay renders non-empty light bitmap");
        }

        using (var bDarkIcons = LayeredSurface.RenderToBitmap(szIcons, 2f, delegate(Graphics g, SizeF s) { TaskbarOverlayRenderer.Paint(g, s, items, true, darkPal, true); }))
        using (var bDarkNums = LayeredSurface.RenderToBitmap(szNums, 2f, delegate(Graphics g, SizeF s) { TaskbarOverlayRenderer.Paint(g, s, items, false, darkPal, true); }))
        using (var bLightIcons = LayeredSurface.RenderToBitmap(szIcons, 2f, delegate(Graphics g, SizeF s) { TaskbarOverlayRenderer.Paint(g, s, items, true, lightPal, false); }))
        using (var bLightNums = LayeredSurface.RenderToBitmap(szNums, 2f, delegate(Graphics g, SizeF s) { TaskbarOverlayRenderer.Paint(g, s, items, false, lightPal, false); }))
        using (var canvas = new Bitmap(960, 320, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(canvas)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.FromArgb(20, 22, 26));
                using (var titleFont = new Font("Segoe UI", 16f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var subFont = new Font("Segoe UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var fg = new SolidBrush(Color.FromArgb(236, 238, 242)))
                using (var muted = new SolidBrush(Color.FromArgb(156, 162, 174))) {
                    g.DrawString("Wave 4 — Clean-Room Taskbar Battery Overlay (Graphite Dark / Light, 200% DPI)", titleFont, fg, 24, 18);

                    // Simulated Dark Win11 Taskbar strip
                    g.DrawString("Dark Taskbar Strip (Icons + Numbers / Numbers Only)", subFont, muted, 24, 52);
                    using (var barBrush = new SolidBrush(Color.FromArgb(30, 32, 36))) g.FillRectangle(barBrush, 24, 74, 912, 88);
                    g.DrawImage(bDarkIcons, 44, 90, szIcons.Width * 2, szIcons.Height * 2);
                    g.DrawImage(bDarkNums, 540, 90, szNums.Width * 2, szNums.Height * 2);

                    // Simulated Light Win11 Taskbar strip
                    g.DrawString("Light Taskbar Strip (Icons + Numbers / Numbers Only)", subFont, muted, 24, 182);
                    using (var barBrush = new SolidBrush(Color.FromArgb(238, 241, 246))) g.FillRectangle(barBrush, 24, 204, 912, 88);
                    g.DrawImage(bLightIcons, 44, 220, szIcons.Width * 2, szIcons.Height * 2);
                    g.DrawImage(bLightNums, 540, 220, szNums.Width * 2, szNums.Height * 2);
                }
            }
            string shotPath = Path.Combine(output, "taskbar-overlay-showcase-graphite.png");
            canvas.Save(shotPath, ImageFormat.Png);
            Check(File.Exists(shotPath) && new FileInfo(shotPath).Length > 4000, "rendered taskbar overlay showcase PNG");
        }
    }

    static bool BitmapsDiffer(Bitmap a, Bitmap b) {
        if (a.Width != b.Width || a.Height != b.Height) return true;
        for (int y = 0; y < a.Height; y++) {
            for (int x = 0; x < a.Width; x++) {
                if (a.GetPixel(x, y) != b.GetPixel(x, y)) return true;
            }
        }
        return false;
    }

    static void InstantDisconnectHotplugAndChargingAudit() {
        // 1. HotplugDebouncePolicy classification & 350ms burst coalescing
        Check(HotplugDebouncePolicy.IsHotplugDeviceChange(0x0219, 0x8000), "DBT_DEVICEARRIVAL recognized as hotplug");
        Check(HotplugDebouncePolicy.IsHotplugDeviceChange(0x0219, 0x8004), "DBT_DEVICEREMOVECOMPLETE recognized as hotplug");
        Check(HotplugDebouncePolicy.IsHotplugDeviceChange(0x0219, 0x0007), "DBT_DEVNODES_CHANGED recognized as hotplug");
        Check(!HotplugDebouncePolicy.IsHotplugDeviceChange(0x0219, 0x0018), "non-hotplug WM_DEVICECHANGE ignored");
        Check(!HotplugDebouncePolicy.IsHotplugDeviceChange(0x0218, 7), "WM_POWERBROADCAST is not classified as hotplug");
        Check(HotplugDebouncePolicy.IsPowerResume(0x0218, 7) && HotplugDebouncePolicy.IsPowerResume(0x0218, 18), "WM_POWERBROADCAST resume classified cleanly");

        var debouncer = new HotplugDebouncePolicy();
        Check(debouncer.DebounceMs == 350, "default hotplug debounce interval is 350ms");
        var t0 = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 5; i++) debouncer.Observe(t0.AddMilliseconds(i * 40));
        Check(debouncer.Pending && debouncer.CoalescedCount == 4, "5 rapid hotplug events coalesce with 4 merged");
        Check(!debouncer.IsDue(t0.AddMilliseconds(160 + 349)), "not due before 350ms after last burst event");
        Check(debouncer.TryConsume(t0.AddMilliseconds(160 + 350)), "fires once at 350ms after last burst event");
        Check(!debouncer.Pending && !debouncer.TryConsume(t0.AddMilliseconds(1000)), "subsequent consume returns false until new event");

        // 2. DeviceEventsWindow Win32 RegisterDeviceNotification + separate onHotplug routing
        int powerHits = 0, hotplugHits = 0;
        var win = new DeviceEventsWindow(
            delegate { powerHits++; },
            null, null, null, null, null, null,
            delegate { hotplugHits++; });
        try {
            Check(win.RegisteredDeviceNotificationCount > 0, "DeviceEventsWindow registers Win32 HID/USB/Bluetooth device notifications");
            var wndProc = typeof(DeviceEventsWindow).GetMethod("WndProc", Private);
            var msgArrival = Message.Create(win.Handle, 0x0219, new IntPtr(0x8000), IntPtr.Zero);
            var msgRemoval = Message.Create(win.Handle, 0x0219, new IntPtr(0x8004), IntPtr.Zero);
            var msgResume = Message.Create(win.Handle, 0x0218, new IntPtr(7), IntPtr.Zero);
            var msgNoise = Message.Create(win.Handle, 0x0219, new IntPtr(0x0018), IntPtr.Zero);
            wndProc.Invoke(win, new object[] { msgArrival });
            wndProc.Invoke(win, new object[] { msgRemoval });
            wndProc.Invoke(win, new object[] { msgResume });
            wndProc.Invoke(win, new object[] { msgNoise });
            Check(hotplugHits == 2 && powerHits == 1, "WM_DEVICECHANGE routes to onHotplug while WM_POWERBROADCAST routes to power callback");
        } finally {
            win.Dispose();
            win.Dispose();
        }
        Check(win.RegisteredDeviceNotificationCount == 0, "Dispose is idempotent and unregisters all Win32 device notification handles");

        // 3. Engine hotplug_sync capability detection (compatible fallback for older engines)
        Check(!GenericBatteryWorker.SnapshotAdvertisesHotplugSync(new WirelessSnapshot { Schema = 2 }), "older engine snapshot without capability degrades to Poll");
        Check(GenericBatteryWorker.SnapshotAdvertisesHotplugSync(new WirelessSnapshot { Schema = 2, SupportsHotplugSync = true }), "supportsHotplugSync flag enables incremental hotplug_sync");
        Check(GenericBatteryWorker.SnapshotAdvertisesHotplugSync(new WirelessSnapshot { Schema = 2, Capabilities = new[] { "hotplug_sync" } }), "capabilities array advertising hotplug_sync enables incremental hotplug_sync");

        // 4. Instant single-device disconnect on TaskbarOverlay without affecting remaining online devices
        var pref = new AudioBindings { ThemeStyle = "graphite", Theme = "dark", RememberReadings = false };
        pref.TaskbarOverlay.Enabled = true;
        pref.TaskbarOverlay.HideOfflineDevices = true;
        DeviceSettings.UseTransientConfiguration(pref);
        string nowIso = DateTime.UtcNow.ToString("o");
        using (var owner = new TrayContext(false,
            delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 88, TimestampUtc = DateTime.UtcNow } }; },
            delegate(int s) { return null; })) {
            ((System.Windows.Forms.Timer)Field(owner, "refresh")).Stop();
            owner.Current = new BatteryReading { Percent = 88, TimestampUtc = DateTime.UtcNow };
            owner.NativeMousePresent = true;
            owner.GenericReady = true;
            owner.WirelessDevices = new[] {
                new WirelessDevice {
                    Id = "device-aaaaaaaaaaaaaaaaaaaaaaaa", Name = "Keyboard A", Kind = "keyboard", Transport = "2.4 GHz",
                    Percent = 64, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current",
                    ConfirmedAtUtc = nowIso
                },
                new WirelessDevice {
                    Id = "device-bbbbbbbbbbbbbbbbbbbbbbbb", Name = "Headset B", Kind = "headset", Transport = "2.4 GHz",
                    Percent = 45, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current",
                    ConfirmedAtUtc = nowIso, Charging = true, ChargingCheckedAtUtc = nowIso,
                    ChargingTwinId = "device-cccccccccccccccccccccccc"
                }
            };

            var onlineAll = TaskbarOverlayRenderer.CollectItems(owner, 6, true);
            Check(onlineAll.Count == 3 && onlineAll[0].Id == "native:mouse" && onlineAll[1].Id == "device-aaaaaaaaaaaaaaaaaaaaaaaa" && onlineAll[2].Id == "device-bbbbbbbbbbbbbbbbbbbbbbbb", "all 3 online devices appear in exact order");
            Check(onlineAll[2].Charging && onlineAll[2].WiredCharging, "wired charging twin flag propagates to taskbar item");

            // Disconnect only Keyboard A -> vanishes immediately while Mouse & Headset B remain intact
            owner.WirelessDevices[0].Fresh = false;
            owner.WirelessDevices[0].Online = false;
            owner.WirelessDevices[0].ConnectionState = "disconnected";
            var afterOneDisconnect = TaskbarOverlayRenderer.CollectItems(owner, 6, true);
            Check(afterOneDisconnect.Count == 2 && afterOneDisconnect[0].Id == "native:mouse" && afterOneDisconnect[0].Percent == 88 && afterOneDisconnect[1].Id == "device-bbbbbbbbbbbbbbbbbbbbbbbb" && afterOneDisconnect[1].Percent == 45 && afterOneDisconnect[1].Charging, "disconnected device vanishes immediately without affecting remaining online devices");

            // With HideOfflineDevices=false, stale device remains visible
            var withOfflineShown = TaskbarOverlayRenderer.CollectItems(owner, 6, false);
            Check(withOfflineShown.Count == 3 && !withOfflineShown[1].Fresh, "HideOfflineDevices=false preserves offline item");

            // Non-destructive HotplugTopologyChanged keeps unaffected online devices fresh
            owner.HotplugTopologyChanged();
            var afterHotplugSignal = TaskbarOverlayRenderer.CollectItems(owner, 6, true);
            Check(afterHotplugSignal.Count == 2 && afterHotplugSignal[0].Fresh && afterHotplugSignal[1].Fresh, "HotplugTopologyChanged does not disturb unaffected online devices");

            // All devices offline -> empty list renders compact empty state cleanly
            owner.Current = null;
            owner.LastGood = null;
            owner.WirelessDevices[1].Fresh = false;
            owner.WirelessDevices[1].Online = false;
            owner.WirelessDevices[1].ConnectionState = "disconnected";
            var noneOnline = TaskbarOverlayRenderer.CollectItems(owner, 6, true);
            Check(noneOnline.Count == 0, "all offline devices yields empty taskbar item list");
            using (var emptyBmp = LayeredSurface.RenderToBitmap(TaskbarOverlayRenderer.ComputeLogicalSize(noneOnline, true), 1f, delegate(Graphics g, SizeF s) {
                TaskbarOverlayRenderer.Paint(g, s, noneOnline, true, ThemePalette.For("graphite", true), true, false);
            })) {
                Check(emptyBmp.Width > 0 && emptyBmp.Height == 28, "all-offline compact empty taskbar state renders cleanly");
            }

            // Control Center Placement -> Taskbar Overlay exposes HideOfflineDevices toggle
            using (var cc = new ControlCenterForm(owner, ControlCenterPage.Placement, delegate { }, delegate { })) {
                cc.SelectPlacementCard(2);
                bool foundToggle = false;
                Action<Control> walk = null;
                walk = delegate(Control parent) {
                    foreach (Control child in parent.Controls) {
                        if (child.Name == "TaskbarOverlayHideOfflineToggle") foundToggle = true;
                        if (child.HasChildren) walk(child);
                    }
                };
                walk(cc);
                Check(foundToggle, "Control Center Placement -> Taskbar Overlay exposes HideOfflineDevices toggle");
            }
            owner.ExitThread();
        }

        // 5. WiredCharging twin guard: never mislabels non-charging wired device
        var pureWired = new WirelessDevice {
            Id = "device-111111111111111111111111", Name = "Wired Mouse", Kind = "mouse", Transport = "USB",
            Percent = 100, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current",
            ConfirmedAtUtc = nowIso, Charging = false, ChargingCheckedAtUtc = nowIso, ChargingSource = "wired"
        };
        var pureWiredView = WirelessLayout.View(pureWired);
        Check(!pureWiredView.Charging && !pureWiredView.WiredCharging, "non-charging wired device is never mislabeled as charging");

        var wiredTwinCharging = new WirelessDevice {
            Id = "device-222222222222222222222222", Name = "GPW5", Kind = "mouse", Transport = "USB",
            Percent = 72, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current",
            ConfirmedAtUtc = nowIso, Charging = true, ChargingCheckedAtUtc = nowIso, ChargingSource = "wired_twin"
        };
        var wiredTwinView = WirelessLayout.View(wiredTwinCharging);
        Check(wiredTwinView.Charging && wiredTwinView.WiredCharging && wiredTwinView.ChargingLabel == "已插线充电" && wiredTwinView.Tooltip.Contains("已插线充电"), "confirmed wired twin exposes 已插线充电 label");

        // 6. All-view charging visual audit: TaskbarOverlay (H/V, icons/nums), DesktopWidget (capsule/rings/strip/expanded/peek), TrayGlyph (5 styles)
        var pal = ThemePalette.For("graphite", true);
        foreach (bool vertical in new[] { false, true }) {
            foreach (bool showIcons in new[] { true, false }) {
                var itemIdle = new List<TaskbarOverlayRenderer.Item> { new TaskbarOverlayRenderer.Item { Id = "m1", Kind = "mouse", Percent = 52, Fresh = true, Charging = false } };
                var itemChg = new List<TaskbarOverlayRenderer.Item> { new TaskbarOverlayRenderer.Item { Id = "m1", Kind = "mouse", Percent = 52, Fresh = true, Charging = true } };
                var sz = TaskbarOverlayRenderer.ComputeLogicalSize(itemChg, showIcons, vertical, 56f);
                using (var bIdle = LayeredSurface.RenderToBitmap(sz, 1f, delegate(Graphics g, SizeF s) { TaskbarOverlayRenderer.Paint(g, s, itemIdle, showIcons, pal, true, vertical); }))
                using (var bChg = LayeredSurface.RenderToBitmap(sz, 1f, delegate(Graphics g, SizeF s) { TaskbarOverlayRenderer.Paint(g, s, itemChg, showIcons, pal, true, vertical); })) {
                    Check(BitmapsDiffer(bIdle, bChg), "TaskbarOverlay charging renders distinct visual (" + (vertical ? "V" : "H") + "," + (showIcons ? "icons" : "nums") + ")");
                }
            }
        }

        var dwIdle = new List<DesktopWidgetEntry> { new DesktopWidgetEntry { Id = "m1", Name = "Mouse", Kind = "mouse", Subtitle = "2.4 GHz · 在线", Percent = 42, Fresh = true, Charging = false } };
        var dwChg = new List<DesktopWidgetEntry> { new DesktopWidgetEntry { Id = "m1", Name = "Mouse", Kind = "mouse", Subtitle = "充电中 · 2.4 GHz · 在线", Percent = 42, Fresh = true, Charging = true } };
        foreach (string style in new[] { "capsule", "rings", "strip" }) {
            var cfg = new DesktopWidgetSettings { Style = style, BackgroundOpacityPercent = 100 };
            var sz = style == "rings" ? new Size(64, 54) : new Size(106, 34);
            using (var bIdle = LayeredSurface.RenderToBitmap(sz, 1f, delegate(Graphics g, SizeF s) { DesktopWidgetRenderer.Paint(g, s, dwIdle, pal, true, cfg, false, false, false, -1); }))
            using (var bChg = LayeredSurface.RenderToBitmap(sz, 1f, delegate(Graphics g, SizeF s) { DesktopWidgetRenderer.Paint(g, s, dwChg, pal, true, cfg, false, false, false, -1); })) {
                Check(BitmapsDiffer(bIdle, bChg), "DesktopWidget collapsed style=" + style + " renders distinct charging indicator");
            }
        }
        var expLayout = DesktopWidgetExpandedLayout.Build(dwChg, null, false);
        using (var bExpIdle = LayeredSurface.RenderToBitmap(expLayout.LogicalSize, 1f, delegate(Graphics g, SizeF s) { DesktopWidgetRenderer.Paint(g, s, dwIdle, pal, true, new DesktopWidgetSettings(), true, false, false, -1); }))
        using (var bExpChg = LayeredSurface.RenderToBitmap(expLayout.LogicalSize, 1f, delegate(Graphics g, SizeF s) { DesktopWidgetRenderer.Paint(g, s, dwChg, pal, true, new DesktopWidgetSettings(), true, false, false, -1); })) {
            Check(BitmapsDiffer(bExpIdle, bExpChg), "DesktopWidget expanded view renders distinct charging indicator");
        }
        foreach (string trayStyle in new[] { "number", "badge", "minimal", "device", "device_number" }) {
            using (var bIdle = TrayGlyph.RenderStyle(trayStyle, 42, false, true, false, 32, "mouse"))
            using (var bChg = TrayGlyph.RenderStyle(trayStyle, 42, true, true, false, 32, "mouse")) {
                Check(BitmapsDiffer(bIdle, bChg), "TrayGlyph style=" + trayStyle + " renders distinct charging bolt");
            }
        }
    }

    static void SecondaryMonitorSelectionAndFullscreenResilience() {
        var b = new AudioBindings();
        Check(b.TaskbarOverlay.MonitorDeviceName == null, "MonitorDeviceName defaults to null (primary taskbar)");
        b.TaskbarOverlay.MonitorDeviceName = "  \\\\.\\DISPLAY2  ";
        b.TaskbarOverlay.Normalize();
        Check(b.TaskbarOverlay.MonitorDeviceName == "\\\\.\\DISPLAY2", "MonitorDeviceName trims whitespace");
        string monPath = Path.Combine(output, "taskbar-secondary-monitor.json");
        DeviceSettings.SaveBindings(monPath, b);
        var reloaded = DeviceSettings.LoadBindings(monPath);
        Check(reloaded.TaskbarOverlay.MonitorDeviceName == "\\\\.\\DISPLAY2", "MonitorDeviceName survives SaveBindings/LoadBindings round-trip");

        var blank = new TaskbarOverlaySettings { MonitorDeviceName = "   " };
        blank.Normalize();
        Check(blank.MonitorDeviceName == null, "Blank MonitorDeviceName normalizes to null");

        // Secondary taskbar without TrayNotifyWnd stays visible while a D3D fullscreen game runs on primary (NotificationState=3)
        var secondarySnap = new TaskbarEnvironmentSnapshot {
            HasTaskbarWindow = true,
            IsSecondaryTaskbar = true,
            MonitorDeviceName = "\\\\.\\DISPLAY2",
            TaskbarVisible = true,
            AutoHideEnabled = false,
            TaskbarEdge = TaskbarEnvironmentProbe.EdgeBottom,
            TaskbarRect = new Rectangle(1920, 1032, 1920, 48),
            HasTrayNotifyRect = false,
            PrimaryMonitorBounds = new Rectangle(1920, 0, 1920, 1080),
            Obstruction = DisplayObstruction.None,
            TaskbarCoveredByFullscreen = false,
            NotificationState = 3, // QUNS_RUNNING_D3D_FULLSCREEN on primary monitor
            OccupiedRects = new List<Rectangle>()
        };
        var items = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Kind = "mouse", Percent = 80, Fresh = true }
        };
        List<TaskbarOverlayRenderer.Item> fitted;
        Size logicalSize, physicalSize;
        var res = TaskbarOverlayEvaluator.EvaluateFittingItems(secondarySnap, items, true, false, 48f, 1f, 0, out fitted, out logicalSize, out physicalSize);
        Check(res.CanDisplay, "Secondary taskbar stays visible when primary monitor runs D3D fullscreen game (NotificationState=3)");
        Check(res.PhysicalLocation.X >= 1920 + 640 && res.PhysicalLocation.X + physicalSize.Width <= 3840, "Secondary taskbar overlay places inside secondary monitor bounds");

        // Fullscreen covering the secondary monitor itself must STILL hide the secondary taskbar overlay
        secondarySnap.TaskbarCoveredByFullscreen = true;
        var resCovered = TaskbarOverlayEvaluator.EvaluateFittingItems(secondarySnap, items, true, false, 48f, 1f, 0, out fitted, out logicalSize, out physicalSize);
        Check(!resCovered.CanDisplay && resCovered.StatusCode == "fullscreen_hidden", "Secondary taskbar hides when secondary monitor itself is covered by fullscreen");
    }

    static void StackedNarrowAndCrowdFallbackAndMultiMonitor() {
        var items = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Kind = "mouse", Percent = 88, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "h1", Kind = "headset", Percent = 54, Fresh = true, Charging = true },
            new TaskbarOverlayRenderer.Item { Id = "k1", Kind = "keyboard", Percent = 72, Fresh = true }
        };

        // 1. Stacked narrow layout width is ~half of standard layout
        Size stdSize = TaskbarOverlayRenderer.ComputeLogicalSize(items, true, false, 48f, "standard");
        Size stackedSize = TaskbarOverlayRenderer.ComputeLogicalSize(items, true, false, 48f, "stacked");
        Size compactSize = TaskbarOverlayRenderer.ComputeLogicalSize(items, true, false, 48f, "ring_compact");
        Check(stackedSize.Width <= (int)(stdSize.Width * 0.60), "stacked layout narrows horizontal width to ~half (" + stackedSize.Width + " vs " + stdSize.Width + ")");
        Check(compactSize.Width < stackedSize.Width, "ring_compact is narrower than stacked");

        var ctrl = new MicroAnimationController();
        ctrl.ResetImmediate(items, "native", true, "standard");
        float stdPillW = ctrl.CurrentPillWidth;
        ctrl.ResetImmediate(items, "native", true, "stacked");
        float stackedPillW = ctrl.CurrentPillWidth;
        Check(stackedPillW <= stdPillW * 0.60f, "MicroAnimationController continuous pill width narrows to ~half in stacked mode");

        // Render both stacked and ring_compact onto offscreen bitmap cleanly
        using (var bmp = new Bitmap(220, 48))
        using (var g = Graphics.FromImage(bmp)) {
            var sample = BackdropColorSampler.FromSolidColor(Color.FromArgb(24, 26, 30));
            ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(0, 0, stackedPillW, 30f), "native", "neutral", true, sample, "auto_blend", 100, 0.0, 0f, 0f, null, null, "stacked");
            ctrl.ResetImmediate(items, "ring", true, "ring_compact");
            ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(0, 0, ctrl.CurrentPillWidth, 28f), "ring", "neutral", true, sample, "auto_blend", 100, 0.0, 0f, 0f, null, null, "ring_compact");
        }
        checks++;

        // 2. Graded crowding fallback state machine: Normal -> StackedNarrow -> RingCompact -> HiddenTrayFallback -> Recovery
        var snap = MakeValidBottomBar();
        // TrayNotifyRect.Left = 1680 -> rightAnchor = 1670.
        List<TaskbarOverlayRenderer.Item> fitted;
        Size logSz, physSz;
        string effLayout, effStyle;
        TaskbarCrowdTier tier;

        // Plenty of room -> Normal
        snap.AppButtonsRightEdgePx = 1200; // ~462px available
        var r0 = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(snap, items, true, false, 48f, 1f, 0, "standard", "native", true, TaskbarCrowdTier.Normal, out fitted, out logSz, out physSz, out effLayout, out effStyle, out tier);
        Check(r0.CanDisplay && tier == TaskbarCrowdTier.Normal && r0.StatusCode == "ready" && effLayout == "standard", "spacious taskbar keeps Normal standard layout");

        // Moderate crowding (~150px available: too narrow for 226px standard, fits 122px stacked) -> StackedNarrow
        snap.AppButtonsRightEdgePx = 1510; // safeMinAxis=1518, avail=152px
        var r1 = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(snap, items, true, false, 48f, 1f, 0, "standard", "native", true, tier, out fitted, out logSz, out physSz, out effLayout, out effStyle, out tier);
        Check(r1.CanDisplay && tier == TaskbarCrowdTier.StackedNarrow && r1.StatusCode == "ready_crowded_stacked" && effLayout == "stacked" && fitted.Count == 3, "moderately crowded taskbar degrades to StackedNarrow keeping all 3 devices");

        var hidePref = new AudioBindings { HideTrayIcon = true };
        hidePref.TaskbarOverlay.Enabled = true;
        Check(!TrayVisibilityPolicy.ShouldShowTrayIcon(hidePref, r1.StatusCode), "ready_crowded_stacked keeps tray hidden when HideTrayIcon=true");

        // Tighter crowding (~108px available: too narrow for 122px stacked, fits 100px ring_compact) -> RingCompact
        snap.AppButtonsRightEdgePx = 1554; // safeMinAxis=1562, avail=108px
        var r2 = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(snap, items, true, false, 48f, 1f, 0, "standard", "native", true, tier, out fitted, out logSz, out physSz, out effLayout, out effStyle, out tier);
        Check(r2.CanDisplay && tier == TaskbarCrowdTier.RingCompact && r2.StatusCode == "ready_crowded_compact" && effLayout == "ring_compact", "tighter taskbar degrades to RingCompact");
        Check(!TrayVisibilityPolicy.ShouldShowTrayIcon(hidePref, r2.StatusCode), "ready_crowded_compact keeps tray hidden when HideTrayIcon=true");

        // Severe crowding (~20px available: even 1 ring_compact 38px won't fit) -> HiddenTrayFallback + tray auto-restores!
        snap.AppButtonsRightEdgePx = 1642; // safeMinAxis=1650, avail=20px
        var r3 = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(snap, items, true, false, 48f, 1f, 0, "standard", "native", true, tier, out fitted, out logSz, out physSz, out effLayout, out effStyle, out tier);
        Check(!r3.CanDisplay && tier == TaskbarCrowdTier.HiddenTrayFallback && r3.StatusCode == "crowded_hidden", "severely crowded taskbar hides overlay cleanly as crowded_hidden");
        Check(TrayVisibilityPolicy.ShouldShowTrayIcon(hidePref, r3.StatusCode), "crowded_hidden automatically restores tray notification icon");

        // Space opens back up -> auto-recovers back to Normal!
        snap.AppButtonsRightEdgePx = 1100;
        var r4 = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(snap, items, true, false, 48f, 1f, 0, "standard", "native", true, tier, out fitted, out logSz, out physSz, out effLayout, out effStyle, out tier);
        Check(r4.CanDisplay && tier == TaskbarCrowdTier.Normal && r4.StatusCode == "ready", "freeing taskbar space auto-recovers overlay back to Normal");

        // 3. Independent multi-monitor configuration (MirrorOtherMonitors=false + MonitorOverrides roundtrip)
        var multiPref = new AudioBindings();
        multiPref.TaskbarOverlay.Enabled = true;
        multiPref.TaskbarOverlay.LayoutMode = "standard";
        multiPref.TaskbarOverlay.MirrorOtherMonitors = false;
        var ov2 = multiPref.TaskbarOverlay.GetOrCreateMonitorOverride("\\\\.\\DISPLAY2");
        ov2.OffsetX = -120;
        ov2.LayoutMode = "stacked";
        ov2.OverlayStyle = "ring";
        ov2.DeviceOrder = new List<string> { "k1", "m1" };
        string mpPath = Path.Combine(output, "taskbar-multi-mon.json");
        DeviceSettings.SaveBindings(mpPath, multiPref);
        var loadedMulti = DeviceSettings.LoadBindings(mpPath);
        Check(!loadedMulti.TaskbarOverlay.MirrorOtherMonitors, "MirrorOtherMonitors=false survives roundtrip");
        Check(loadedMulti.TaskbarOverlay.EffectiveOffsetX("\\\\.\\DISPLAY2") == -120, "secondary monitor retains independent OffsetX");
        Check(loadedMulti.TaskbarOverlay.EffectiveLayoutMode("\\\\.\\DISPLAY2") == "stacked", "secondary monitor retains independent LayoutMode");
        Check(loadedMulti.TaskbarOverlay.EffectiveOverlayStyle("\\\\.\\DISPLAY2", "native") == "ring", "secondary monitor retains independent OverlayStyle");
        Check(loadedMulti.TaskbarOverlay.EffectiveLayoutMode("\\\\.\\DISPLAY1") == "standard", "primary monitor keeps default standard LayoutMode");
        var secOrder = loadedMulti.TaskbarOverlay.EffectiveDeviceOrder("\\\\.\\DISPLAY2");
        Check(secOrder != null && secOrder.Count == 2 && secOrder[0] == "k1", "secondary monitor retains independent DeviceOrder");
    }

    static void TwsEarbudsAndPhoneRendering() {
        var b = new AudioBindings();
        Check(b.TaskbarOverlay.EarbudsDisplayMode == "inline", "EarbudsDisplayMode defaults inline");
        b.TaskbarOverlay.EarbudsDisplayMode = "stacked";
        string p = Path.Combine(output, "taskbar-earbuds-mode.json");
        DeviceSettings.SaveBindings(p, b);
        Check(DeviceSettings.LoadBindings(p).TaskbarOverlay.EarbudsDisplayMode == "stacked", "EarbudsDisplayMode roundtrips cleanly");

        var items = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item {
                Id = "pods-1", Name = "AirPods Pro", Kind = "earbuds", Percent = 75, Fresh = true,
                Buds = new WirelessBudsInfo { Left = 80, Right = 75, Case = 92, LeftInCase = true, RightCharging = true, CaseCharging = true }
            },
            new TaskbarOverlayRenderer.Item { Id = "phone-1", Name = "Phone", Kind = "phone", Percent = 64, Fresh = true }
        };
        var ctrl = new MicroAnimationController();
        ctrl.ResetImmediate(items, "native", true, "standard", "inline");
        float inlineW = ctrl.CurrentPillWidth;
        ctrl.ResetImmediate(items, "native", true, "standard", "lowest");
        float lowestW = ctrl.CurrentPillWidth;
        Check(inlineW > lowestW, "inline L/R earbuds mode allocates wider slot than single-value lowest mode");

        using (var bmp = new Bitmap(260, 48))
        using (var g = Graphics.FromImage(bmp)) {
            var sample = BackdropColorSampler.FromSolidColor(Color.FromArgb(24, 26, 30));
            foreach (string mode in new[] { "inline", "stacked", "lowest" }) {
                ctrl.ResetImmediate(items, "native", true, "standard", mode);
                ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(0, 0, ctrl.CurrentPillWidth, 28f), "native", "neutral", true, sample, "auto_blend", 100, 0.0, 0f, 0f, null, null, "standard", mode);
            }
            CompactRenderer.DrawSymbol(g, ControlCenterTokens.SymbolForKind("earbuds"), new RectangleF(4, 4, 16, 16), Color.White);
            CompactRenderer.DrawSymbol(g, ControlCenterTokens.SymbolForKind("phone"), new RectangleF(24, 4, 16, 16), Color.White);
        }
        checks++;
    }

    static void Win1126H2TaskbarFlyoutAndBlankClickStability() {
        // 1. Win11 24H2/26H2 flyout class & process recognition (#1701) — generic UWP/XAML classes must NOT bypass fullscreen gating
        Check(DesktopDisplayWatch.IsShellFlyoutClassName("ControlCenterWindow"), "#1701: recognizes ControlCenterWindow as shell flyout");
        Check(DesktopDisplayWatch.IsShellFlyoutClassName("XamlExplorerHostIslandWindow"), "#1701: recognizes XamlExplorerHostIslandWindow as shell flyout");
        Check(!DesktopDisplayWatch.IsShellFlyoutClassName("TopLevelWindowForXamlIsland") && !DesktopDisplayWatch.IsShellFlyoutClassName("PopupHost"), "#1701: generic UWP/XAML island classes are NOT unconditionally treated as shell flyouts");
        Check(DesktopDisplayWatch.IsShellFlyoutProcessName("ShellHost.exe"), "#1701: recognizes ShellHost.exe as shell flyout host");
        Check(DesktopDisplayWatch.IsShellFlyoutProcessName("ShellExperienceHost.exe"), "#1701: recognizes ShellExperienceHost.exe as shell flyout host");
        Check(DesktopDisplayWatch.IsShellFlyoutProcessName("StartMenuExperienceHost.exe"), "#1701: recognizes StartMenuExperienceHost.exe as shell flyout host");
        Check(!DesktopDisplayWatch.IsShellFlyoutProcessName("notepad.exe"), "#1701: ordinary app process is not treated as shell flyout");
        Check(DesktopDisplayWatch.IsTaskbarClassName("Shell_TrayWnd") && DesktopDisplayWatch.IsTaskbarClassName("Shell_SecondaryTrayWnd"), "#1701: recognizes primary & secondary taskbar classes");

        // 2. Opening Control Center / Notification Center and then clicking blank taskbar must NEVER burn recreate budget, degrade to zorder_occluded, or trigger redundant pixel commits (#1701)
        var settings = new AudioBindings();
        settings.TaskbarOverlay.Enabled = true;
        settings.TaskbarOverlay.HideOfflineDevices = false;
        DeviceSettings.UseTransientConfiguration(settings);

        bool behind = false;
        bool flyoutActive = false;
        bool taskbarFg = false;
        int commitCount = 0;
        int recreateRequests = 0;
        var snapFactory = new Func<TaskbarEnvironmentSnapshot>(delegate {
            return new TaskbarEnvironmentSnapshot {
                HasTaskbarWindow = true,
                TaskbarVisible = true,
                AutoHideEnabled = false,
                TaskbarEdge = TaskbarEnvironmentProbe.EdgeBottom,
                TaskbarRect = new Rectangle(0, 1032, 1920, 48),
                HasTrayNotifyRect = true,
                TrayNotifyRect = new Rectangle(1720, 1032, 200, 48),
                PrimaryMonitorBounds = new Rectangle(0, 0, 1920, 1080),
                Obstruction = DisplayObstruction.None,
                NotificationState = 5,
                SelfBehindTaskbar = behind,
                ShellFlyoutActive = flyoutActive,
                TaskbarForeground = taskbarFg,
                OccupiedRects = new List<Rectangle>()
            };
        });
        var commitFunc = new TaskbarOverlayCommitFunc(delegate(IntPtr hwnd, Point loc, Size logical, float scale, byte opacity, Action<Graphics, SizeF> paint, out int err) {
            commitCount++;
            err = 0;
            return true;
        });

        using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 82, TimestampUtc = DateTime.UtcNow } }; }, delegate(int s) { return null; })) {
            var policy = new TaskbarOverlayRecoveryPolicy();
            using (var form = new TaskbarBatteryOverlayForm(owner, snapFactory, commitFunc, policy, delegate(string reason) { recreateRequests++; })) {
                form.StartWatching();
                Application.DoEvents();
                Check(form.OverlayVisible && commitCount == 1, "#1701: initial overlay renders once");

                // Simulate Control Center / Notification Center opened (flyout active, taskbar elevated above overlay)
                behind = true;
                flyoutActive = true;
                taskbarFg = false;
                for (int i = 0; i < 6; i++) form.RefreshNow(false);
                Check(form.OverlayVisible && policy.ConsecutiveBehindTaskbar == 0 && recreateRequests == 0 && commitCount == 1, "#1701: shell flyout open pauses occlusion budget with zero redundant pixel commits");

                // Simulate user clicking blank taskbar to dismiss flyout (flyout closes, Shell_TrayWnd holds foreground)
                flyoutActive = false;
                taskbarFg = true;
                for (int i = 0; i < 6; i++) form.RefreshNow(false);
                Check(form.OverlayVisible && policy.ConsecutiveBehindTaskbar == 0 && recreateRequests == 0 && !policy.IsPersistentlyDegraded && commitCount == 1, "#1701: clicking blank taskbar after flyout never degrades or triggers flicker repaints");

                // Simulate non-shell occlusion on consecutive ticks: tick 1 gentle lift, tick 2 Z-bounce WITHOUT redundant pixel commit
                taskbarFg = false;
                form.RefreshNow(false);
                int commitsAfterTick1 = commitCount;
                form.RefreshNow(false);
                Check(commitCount == commitsAfterTick1 && form.ZBounceCount >= 1, "#1701: Z-order bounce lifts existing layered surface without forcing redundant CommitPixels repaint");
            }
            owner.ExitThread();
        }
    }

    static void FullscreenToWindowedZeroFlickerAndGraceRecovery() {
        bool isFullscreen = false;
        bool behind = false;
        int commitCount = 0;
        int recreateRequests = 0;
        bool visibleDuringCommit = false;
        TaskbarBatteryOverlayForm formRef = null;

        Func<TaskbarEnvironmentSnapshot> snapFactory = delegate {
            return new TaskbarEnvironmentSnapshot {
                HasTaskbarWindow = true,
                TaskbarVisible = true,
                AutoHideEnabled = false,
                TaskbarEdge = TaskbarEnvironmentProbe.EdgeBottom,
                TaskbarRect = new Rectangle(0, 1032, 1920, 48),
                HasTrayNotifyRect = true,
                TrayNotifyRect = new Rectangle(1680, 1032, 240, 48),
                PrimaryMonitorBounds = new Rectangle(0, 0, 1920, 1080),
                Obstruction = isFullscreen ? DisplayObstruction.Fullscreen : DisplayObstruction.None,
                TaskbarCoveredByFullscreen = isFullscreen,
                NotificationState = isFullscreen ? 3 : 5,
                SelfBehindTaskbar = behind,
                ShellFlyoutActive = false,
                TaskbarForeground = false,
                OccupiedRects = new List<Rectangle>()
            };
        };

        TaskbarOverlayCommitFunc commitFunc = delegate(IntPtr hwnd, Point loc, Size logical, float scale, byte opacity, Action<Graphics, SizeF> paint, out int err) {
            commitCount++;
            if (formRef != null && !formRef.OverlayVisible && formRef.Visible) {
                visibleDuringCommit = true;
            }
            err = 0;
            return true;
        };

        using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 76, TimestampUtc = DateTime.UtcNow } }; }, delegate(int s) { return null; })) {
            var policy = new TaskbarOverlayRecoveryPolicy();
            using (var form = new TaskbarBatteryOverlayForm(owner, snapFactory, commitFunc, policy, delegate(string reason) { recreateRequests++; })) {
                formRef = form;
                form.StartWatching();
                Application.DoEvents();
                Check(form.OverlayVisible && form.Visible && commitCount == 1, "fullscreen regression: initial overlay displays cleanly");
                Check(!visibleDuringCommit, "fullscreen regression: CommitPixels executes offscreen BEFORE Form.Visible becomes true");
                int bouncesInitial = form.ZBounceCount;

                // Enter fullscreen: overlay hides cleanly
                isFullscreen = true;
                behind = false;
                form.RefreshNow(false);
                Check(!form.OverlayVisible && !form.Visible && form.LastPlacement.StatusCode == "fullscreen_hidden", "fullscreen regression: fullscreen hides overlay cleanly");

                // Exit fullscreen -> small window: commits pixels before showing, zero blind NOTOPMOST bounce, enters grace window
                visibleDuringCommit = false;
                isFullscreen = false;
                form.RefreshNow(false);
                Check(form.OverlayVisible && form.Visible && form.LastPlacement.StatusCode == "ready", "fullscreen regression: exiting fullscreen to small window restores overlay");
                Check(!visibleDuringCommit, "fullscreen regression: restoring from fullscreen commits pixels BEFORE Form.Show() (zero stale-frame flash)");
                Check(form.ZBounceCount == bouncesInitial, "fullscreen regression: restoring from fullscreen does NOT trigger blind NOTOPMOST->TOPMOST Z-bounce flicker");
                Check(form.IsInFullscreenExitGrace, "fullscreen regression: restoring from fullscreen arms transient Shell_TrayWnd grace window");

                // Simulate Explorer re-elevating Shell_TrayWnd immediately after fullscreen -> windowed transition
                behind = true;
                int commitsAfterRestore = commitCount;
                for (int i = 0; i < 6; i++) form.RefreshNow(false);
                Check(form.OverlayVisible && form.LastPlacement.StatusCode == "ready" && policy.ConsecutiveBehindTaskbar == 0 && recreateRequests == 0 && !policy.IsPersistentlyDegraded && commitCount == commitsAfterRestore,
                    "fullscreen regression: transient Shell_TrayWnd re-elevation after fullscreen exit lifts cleanly without burning recreate budget or degrading to zorder_occluded");

                // Once grace window expires, genuine persistent occlusion still engages normal bounded recovery
                form.ExpireFullscreenExitGraceForTest();
                form.RefreshNow(false); // behind tick 1 -> gentle lift
                Check(policy.ConsecutiveBehindTaskbar == 1, "fullscreen regression: after grace expires, persistent occlusion resumes bounded recovery");
            }
            owner.ExitThread();
        }
    }

    static void AutoHideTaskbarRevealSupport2256() {
        var mon = new Rectangle(0, 0, 1920, 1080);
        // Geometry detector distinguishes retracted (2px sliver), mid-slide (18px), and fully revealed (48px)
        Check(!TaskbarEnvironmentProbe.IsAutoHideBarRevealed(new Rectangle(0, 1078, 1920, 48), mon, TaskbarEnvironmentProbe.EdgeBottom),
            "#2256: retracted bottom auto-hide bar (2px sliver) is not revealed");
        Check(!TaskbarEnvironmentProbe.IsAutoHideBarRevealed(new Rectangle(0, 1062, 1920, 48), mon, TaskbarEnvironmentProbe.EdgeBottom),
            "#2256: mid-animation bottom auto-hide bar (18px) waits until fully revealed");
        Check(TaskbarEnvironmentProbe.IsAutoHideBarRevealed(new Rectangle(0, 1032, 1920, 48), mon, TaskbarEnvironmentProbe.EdgeBottom),
            "#2256: fully slid-out bottom auto-hide bar is revealed");
        Check(TaskbarEnvironmentProbe.IsAutoHideBarRevealed(new Rectangle(0, 0, 1920, 48), mon, TaskbarEnvironmentProbe.EdgeTop),
            "#2256: fully slid-out top auto-hide bar is revealed");
        Check(!TaskbarEnvironmentProbe.IsAutoHideBarRevealed(new Rectangle(0, -46, 1920, 48), mon, TaskbarEnvironmentProbe.EdgeTop),
            "#2256: retracted top auto-hide bar is not revealed");
        Check(TaskbarEnvironmentProbe.IsAutoHideBarRevealed(new Rectangle(0, 0, 62, 1080), mon, TaskbarEnvironmentProbe.EdgeLeft),
            "#2256: fully slid-out left auto-hide bar is revealed");
        Check(!TaskbarEnvironmentProbe.IsAutoHideBarRevealed(new Rectangle(-60, 0, 62, 1080), mon, TaskbarEnvironmentProbe.EdgeLeft),
            "#2256: retracted left auto-hide bar is not revealed");

        Size overlaySize = new Size(220, 28);
        var retracted = MakeValidBottomBar();
        retracted.AutoHideEnabled = true;
        retracted.AutoHideRevealed = false;
        var rRetracted = TaskbarOverlayEvaluator.Evaluate(retracted, overlaySize, 0);
        Check(!rRetracted.CanDisplay && rRetracted.StatusCode == "auto_hide_taskbar",
            "#2256: retracted auto-hide taskbar stays cleanly hidden without floating");

        var revealed = MakeValidBottomBar();
        revealed.AutoHideEnabled = true;
        revealed.AutoHideRevealed = true;
        var rRevealed = TaskbarOverlayEvaluator.Evaluate(revealed, overlaySize, 0);
        Check(rRevealed.CanDisplay && rRevealed.StatusCode == "ready",
            "#2256: revealed auto-hide taskbar renders overlay cleanly on the slid-out bar");
    }

    static void AutostartThemeAndStartupBackdropSettle2484() {
        var settings = new AudioBindings();
        settings.TaskbarOverlay.Enabled = true;
        settings.TaskbarOverlay.SurfaceMode = "auto_blend";
        settings.TaskbarOverlay.HideOfflineDevices = false;
        DeviceSettings.UseTransientConfiguration(settings);

        int commitCount = 0;
        var snapFactory = new Func<TaskbarEnvironmentSnapshot>(delegate {
            return new TaskbarEnvironmentSnapshot {
                HasTaskbarWindow = true,
                TaskbarVisible = true,
                AutoHideEnabled = false,
                TaskbarEdge = TaskbarEnvironmentProbe.EdgeBottom,
                TaskbarRect = new Rectangle(0, 1032, 1920, 48),
                HasTrayNotifyRect = true,
                TrayNotifyRect = new Rectangle(1720, 1032, 200, 48),
                PrimaryMonitorBounds = new Rectangle(0, 0, 1920, 1080),
                Obstruction = DisplayObstruction.None,
                NotificationState = 5,
                SelfBehindTaskbar = false,
                OccupiedRects = new List<Rectangle>()
            };
        });
        var commitFunc = new TaskbarOverlayCommitFunc(delegate(IntPtr hwnd, Point loc, Size logical, float scale, byte opacity, Action<Graphics, SizeF> paint, out int err) {
            commitCount++;
            err = 0;
            return true;
        });

        using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 76, TimestampUtc = DateTime.UtcNow } }; }, delegate(int s) { return null; })) {
            using (var ctrl = new TaskbarBatteryOverlayController(owner, snapFactory, commitFunc)) {
                ctrl.ApplySettings();
                Application.DoEvents();
                var form = ctrl.ActiveForm;
                Check(form != null && form.OverlayVisible && commitCount == 1, "#2484: taskbar overlay renders initial frame");

                var stale = BackdropColorSampler.FromSolidColor(Color.FromArgb(255, 255, 0, 255));
                var backdropField = form.GetType().GetField("currentBackdrop", BindingFlags.Instance | BindingFlags.NonPublic);
                backdropField.SetValue(form, stale);
                Check(Object.ReferenceEquals(backdropField.GetValue(form), stale), "#2484: taskbar stale sentinel planted");

                // NotifyThemeChanged() must invalidate instance currentBackdrop and re-commit
                ctrl.NotifyThemeChanged();
                Application.DoEvents();
                Check(!Object.ReferenceEquals(backdropField.GetValue(form), stale) && commitCount >= 2, "#2484: TaskbarBatteryOverlayController.NotifyThemeChanged invalidates currentBackdrop and repaints");

                // Startup verify tick must also invalidate stale cold-boot backdrop
                backdropField.SetValue(form, stale);
                var startupTimer = (System.Windows.Forms.Timer)form.GetType().GetField("startupVerifyTimer", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
                typeof(System.Windows.Forms.Timer).GetMethod("OnTick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(startupTimer, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(!Object.ReferenceEquals(backdropField.GetValue(form), stale), "#2484: taskbar startupVerifyTimer invalidates and resamples cold-boot backdrop");
            }
            owner.ExitThread();
        }
    }

    static void MinimalTransparent100PercentNoClip2389() {
        var snap = MakeValidBottomBar();
        snap.AppButtonsRightEdgePx = 900;
        var sample = BackdropColorSampler.FromSolidColor(Color.FromArgb(26, 28, 34));
        foreach (int devCount in new[] { 1, 2, 3 }) {
            var items = new List<TaskbarOverlayRenderer.Item>();
            for (int i = 0; i < devCount; i++) {
                items.Add(new TaskbarOverlayRenderer.Item {
                    Id = "d" + i,
                    Name = i == 0 ? "Mouse" : (i == 1 ? "Keyboard" : "Headset"),
                    Kind = i == 0 ? "mouse" : (i == 1 ? "keyboard" : "headset"),
                    Percent = 100,
                    Fresh = true,
                    Charging = (i % 2 == 1)
                });
            }
            foreach (string style in new[] { "native", "ring", "matrix" }) {
                foreach (bool showIcons in new[] { true, false }) {
                    List<TaskbarOverlayRenderer.Item> fitted;
                    Size logSz, physSz;
                    string effLayout, effStyle;
                    TaskbarCrowdTier tier;
                    var place = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(
                        snap, items, showIcons, false, 48f, 1f, 0, "standard", style, true,
                        TaskbarCrowdTier.Normal, out fitted, out logSz, out physSz, out effLayout, out effStyle, out tier);
                    var ctrl = new MicroAnimationController();
                    ctrl.ResetImmediate(fitted, effStyle, showIcons, effLayout);
                    int requiredW = (int)Math.Ceiling(ctrl.CurrentPillWidth);
                    Check(place.CanDisplay && logSz.Width >= requiredW,
                        "#2389: " + style + " showIcons=" + showIcons + " count=" + devCount + " allocates full pill width (" + logSz.Width + " >= " + requiredW + ")");

                    var observed = new List<DrawnLabel>();
                    var prevObs = CompactRenderer.LabelObserver;
                    try {
                        CompactRenderer.LabelObserver = delegate(DrawnLabel lbl) { observed.Add(lbl); };
                        using (var bmp = LayeredSurface.RenderToBitmap(logSz, 1.5f, delegate(Graphics g, SizeF sz) {
                            ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(0f, 0f, sz.Width, sz.Height), effStyle, "neutral", showIcons, sample, "transparent", 0, 0.0, 0f, 0f, null, null, effLayout);
                        })) {
                            int opaquePixels = 0;
                            for (int y = 0; y < bmp.Height; y++) {
                                for (int x = 0; x < bmp.Width; x++) {
                                    if (bmp.GetPixel(x, y).A > 20) opaquePixels++;
                                }
                            }
                            Check(opaquePixels > 20, "#2389: transparent " + style + " 100% renders visible pixels");
                        }
                    } finally {
                        CompactRenderer.LabelObserver = prevObs;
                    }
                    if (style != "matrix") {
                        int count100 = 0;
                        foreach (var lbl in observed) {
                            if (lbl.Text == "100%") {
                                count100++;
                                Check(lbl.LogicalRect.Left >= 0f && lbl.LogicalRect.Right <= logSz.Width - 0.5f,
                                    "#2389: 100% label stays inside canvas (" + lbl.LogicalRect.Right + " <= " + logSz.Width + ")");
                            }
                        }
                        Check(count100 >= devCount, "#2389: all " + devCount + " devices rendered 100% labels in " + style);
                    }
                }
            }
        }

        // Stacked and ring_compact transparent 100% modes
        var twoFull = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Name = "Mouse", Kind = "mouse", Percent = 100, Fresh = true, Charging = false },
            new TaskbarOverlayRenderer.Item { Id = "k1", Name = "Keyboard", Kind = "keyboard", Percent = 100, Fresh = true, Charging = false }
        };
        foreach (string layout in new[] { "stacked", "ring_compact" }) {
            Size lsz = TaskbarOverlayRenderer.ComputeLogicalSize(twoFull, true, false, 48f, layout, "ring");
            var ctrl = new MicroAnimationController();
            ctrl.ResetImmediate(twoFull, "ring", true, layout);
            Check(lsz.Width >= (int)Math.Ceiling(ctrl.CurrentPillWidth), "#2389: " + layout + " allocates full width for 100%");
            using (var bmp = LayeredSurface.RenderToBitmap(lsz, 1.5f, delegate(Graphics g, SizeF sz) {
                ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(0f, 0f, sz.Width, sz.Height), "ring", "neutral", true, sample, "transparent", 0, 0.0, 0f, 0f, null, null, layout);
            })) {
                Check(bmp.Width > 0 && bmp.Height > 0, "#2389: transparent " + layout + " 100% renders cleanly");
            }
        }

        // Minimal transparent tray icon ("纯数字") at 100% across 16/20/24/32px, charging & update badge
        foreach (int size in new[] { 16, 20, 24, 32 }) {
            foreach (bool charge in new[] { false, true }) {
                foreach (Color? badge in new Color?[] { null, Color.FromArgb(245, 78, 72) }) {
                    using (var icon = TrayGlyph.RenderMinimal(100, charge, true, false, size, false, badge, true)) {
                        int ink = 0, edgeClip = 0;
                        for (int y = 0; y < icon.Height; y++) {
                            for (int x = 0; x < icon.Width; x++) {
                                byte a = icon.GetPixel(x, y).A;
                                if (a > 24) {
                                    ink++;
                                    if (!charge && !badge.HasValue && size >= 24 && (x == 0 || x == size - 1)) edgeClip++;
                                }
                            }
                        }
                        Check(ink > 12, "#2389: minimal tray icon renders 100 cleanly at size=" + size + " charge=" + charge);
                        Check(edgeClip == 0, "#2389: minimal tray icon 100 has zero horizontal edge clipping at size=" + size);
                    }
                }
            }
        }

        // Desktop widget full-transparent (bgOpacity=0) 100% rendering across capsule/rings/strip
        var dwEntries = new List<DesktopWidgetEntry> {
            new DesktopWidgetEntry { Id = "m1", Name = "Mouse", Kind = "mouse", Percent = 100, Fresh = true, Charging = false },
            new DesktopWidgetEntry { Id = "k1", Name = "Keyboard", Kind = "keyboard", Percent = 100, Fresh = true, Charging = true }
        };
        var pal = ThemePalette.For("graphite", true);
        foreach (string style in new[] { "capsule", "rings", "strip" }) {
            var cfg = new DesktopWidgetSettings { Style = style, SurfaceMode = "transparent", BackgroundOpacityPercent = 0 };
            Size dwSz = style == "rings" ? new Size(104, 54) : (style == "strip" ? new Size(160, 26) : new Size(188, 34));
            var observed = new List<DrawnLabel>();
            var prevObs = CompactRenderer.LabelObserver;
            try {
                CompactRenderer.LabelObserver = delegate(DrawnLabel lbl) { observed.Add(lbl); };
                using (var bmp = LayeredSurface.RenderToBitmap(dwSz, 1.5f, delegate(Graphics g, SizeF sz) {
                    DesktopWidgetRenderer.Paint(g, sz, dwEntries, pal, true, cfg, false, style == "strip", false, null, default(DesktopWidgetExpandedHit), false, sample, "neutral");
                })) {
                    Check(bmp.Width > 0 && bmp.Height > 0, "#2389: transparent desktop widget " + style + " 100% renders cleanly");
                }
            } finally {
                CompactRenderer.LabelObserver = prevObs;
            }
            string expectedText = style == "rings" ? "100" : "100%";
            int seen = 0;
            foreach (var lbl in observed) {
                if (lbl.Text == expectedText) {
                    seen++;
                    Check(lbl.LogicalRect.Left >= 0f && lbl.LogicalRect.Right <= dwSz.Width,
                        "#2389: desktop widget " + style + " " + expectedText + " stays within bounds");
                }
            }
            Check(seen >= 2, "#2389: desktop widget " + style + " rendered 100% for both devices");
        }
    }

    static void TaskbarLeftDockForCenteredTaskbar2563() {
        var prevBindings = DeviceSettings.Current;
        try {
            // 1. Settings normalization, legacy default, and SaveBindings/LoadBindings round-trip
            var defaults = new AudioBindings();
            Check(defaults.TaskbarOverlay.DockSide == "right", "#2563: DockSide defaults to right");
            Check(TaskbarOverlaySettings.NormalizeDockSide("LEFT") == "left", "#2563: NormalizeDockSide normalizes LEFT");
            Check(TaskbarOverlaySettings.NormalizeDockSide("unknown") == "right", "#2563: NormalizeDockSide falls back to right");

            string cfgPath = Path.Combine(output, "taskbar-left-dock-2563.json");
            var leftPref = new AudioBindings { Theme = "auto", ReducedMotion = true, RememberReadings = false };
            leftPref.TaskbarOverlay.Enabled = true;
            leftPref.TaskbarOverlay.DockSide = "left";
            leftPref.TaskbarOverlay.OffsetX = -150;
            leftPref.TaskbarOverlay.Normalize();
            Check(leftPref.TaskbarOverlay.OffsetX == 0, "#2563: left dock clamps negative OffsetX to 0");
            leftPref.TaskbarOverlay.OffsetX = 9999;
            leftPref.TaskbarOverlay.Normalize();
            Check(leftPref.TaskbarOverlay.OffsetX == 1200, "#2563: left dock clamps OffsetX upper bound to 1200");
            leftPref.TaskbarOverlay.OffsetX = 160;
            leftPref.TaskbarOverlay.MirrorOtherMonitors = false;
            var monOv = leftPref.TaskbarOverlay.GetOrCreateMonitorOverride(@"\\.\DISPLAY2");
            monOv.DockSide = "right";
            monOv.OffsetX = -90;
            DeviceSettings.SaveBindings(cfgPath, leftPref);

            var reloaded = DeviceSettings.LoadBindings(cfgPath);
            Check(reloaded.TaskbarOverlay.DockSide == "left" && reloaded.TaskbarOverlay.OffsetX == 160,
                "#2563: left dock settings and positive OffsetX survive JSON round-trip");
            Check(reloaded.TaskbarOverlay.EffectiveDockSide(@"\\.\DISPLAY1") == "left",
                "#2563: monitor without override inherits global left dock");
            Check(reloaded.TaskbarOverlay.EffectiveDockSide(@"\\.\DISPLAY2") == "right" &&
                  reloaded.TaskbarOverlay.EffectiveOffsetX(@"\\.\DISPLAY2") == -90,
                "#2563: secondary monitor retains independent right DockSide override");

            string legacyJson = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(cfgPath), ",?\\s*\"DockSide\"\\s*:\\s*\"[^\"]*\"", "");
            File.WriteAllText(cfgPath, legacyJson);
            var legacyLoaded = DeviceSettings.LoadBindings(cfgPath);
            Check(legacyLoaded.TaskbarOverlay.DockSide == "right",
                "#2563: legacy config missing DockSide safely defaults to right");

            // 2. Left-dock placement math & LeftReservedRightEdgePx
            var snap = MakeValidBottomBar();
            snap.AppButtonsLeftEdgePx = 680;
            var phys = new Size(160, 28);
            var p0 = TaskbarOverlayEvaluator.Evaluate(snap, phys, 0, "left");
            Check(p0.CanDisplay && p0.StatusCode == "ready" && p0.PhysicalLocation.X == 10 && p0.StatusMessage.Contains("左侧边缘"),
                "#2563: horizontal left dock places flush at bar.Left + 10 with left-edge status message");

            var snapWidgets = MakeValidBottomBar();
            snapWidgets.AppButtonsLeftEdgePx = 680;
            snapWidgets.LeftReservedRightEdgePx = 110;
            var pWidgets = TaskbarOverlayEvaluator.Evaluate(snapWidgets, phys, 0, "left");
            Check(pWidgets.CanDisplay && pWidgets.PhysicalLocation.X == 118,
                "#2563: left dock respects LeftReservedRightEdgePx + 8px gap");

            // 3. Positive offset +160 and clamping against AppButtonsLeftEdgePx / right guard
            var pShift = TaskbarOverlayEvaluator.Evaluate(snap, phys, 160, "left");
            Check(pShift.CanDisplay && pShift.PhysicalLocation.X == 170,
                "#2563: left dock applies positive OffsetX=+160 -> X=170");
            var pClamp = TaskbarOverlayEvaluator.Evaluate(snap, phys, 1200, "left");
            Check(pClamp.CanDisplay && pClamp.PhysicalLocation.X + phys.Width <= snap.AppButtonsLeftEdgePx - 8,
                "#2563: left dock clamps extreme positive OffsetX short of centered app buttons");
            var snapExtremeLeft = MakeValidBottomBar();
            snapExtremeLeft.AppButtonsLeftEdgePx = 8;
            var pExtremeLeft = TaskbarOverlayEvaluator.Evaluate(snapExtremeLeft, phys, 0, "left");
            Check(!pExtremeLeft.CanDisplay && pExtremeLeft.StatusCode == "insufficient_space",
                "#2563: left dock reports insufficient_space even when AppButtonsLeftEdgePx collapses below leftAnchor");

            var crossZeroLeftBar = new TaskbarEnvironmentSnapshot {
                HasTaskbarWindow = true,
                IsSecondaryTaskbar = true,
                TaskbarVisible = true,
                TaskbarEdge = TaskbarEnvironmentProbe.EdgeBottom,
                TaskbarRect = new Rectangle(-1000, 1032, 1920, 48),
                HasTrayNotifyRect = true,
                TrayNotifyRect = new Rectangle(720, 1032, 200, 48),
                PrimaryMonitorBounds = new Rectangle(-1000, 0, 1920, 1080),
                Obstruction = DisplayObstruction.None,
                OccupiedRects = new List<Rectangle>()
            };
            var pCrossZero = TaskbarOverlayEvaluator.Evaluate(crossZeroLeftBar, phys, 0, "left");
            Check(pCrossZero.CanDisplay && pCrossZero.StatusCode == "ready" && pCrossZero.PhysicalLocation.X == -990,
                "#2563: left-of-primary monitor spanning x=0 does not confuse null AppButtonsLeftEdgePx with x=0");

            // 4. Left-dock OccupiedRects avoidance pushes right (and conflicts cleanly when out of room)
            var snapAvoid = MakeValidBottomBar();
            snapAvoid.AppButtonsLeftEdgePx = 680;
            snapAvoid.OccupiedRects = new List<Rectangle> { new Rectangle(0, 1032, 120, 48) };
            var pAvoid = TaskbarOverlayEvaluator.Evaluate(snapAvoid, phys, 0, "left");
            Check(pAvoid.CanDisplay && pAvoid.StatusCode == "ready_avoided" && pAvoid.PhysicalLocation.X == 128,
                "#2563: left dock pushes right past left-side plugin band (occ.Right + 8)");

            var snapConflict = MakeValidBottomBar();
            snapConflict.AppButtonsLeftEdgePx = 280;
            snapConflict.OccupiedRects = new List<Rectangle> { new Rectangle(0, 1032, 160, 48) };
            var pConflict = TaskbarOverlayEvaluator.Evaluate(snapConflict, phys, 0, "left");
            Check(!pConflict.CanDisplay && pConflict.StatusCode == "plugin_conflict",
                "#2563: left dock reports plugin_conflict when right-ward push hits centered icons");

            // 5. Left-dock graded crowding fallback with recovery hysteresis
            var items = new List<TaskbarOverlayRenderer.Item> {
                new TaskbarOverlayRenderer.Item { Id = "m1", Kind = "mouse", Percent = 80, Fresh = true },
                new TaskbarOverlayRenderer.Item { Id = "k1", Kind = "keyboard", Percent = 55, Fresh = true }
            };
            Size logSz, physSz;
            string effLayout, effStyle;
            TaskbarCrowdTier tier = TaskbarCrowdTier.Normal;
            List<TaskbarOverlayRenderer.Item> fitted;
            var snapCrowd = MakeValidBottomBar();
            snapCrowd.AppButtonsLeftEdgePx = 140; // ~122px free between x=10 and x=132: fits stacked (~90px), not standard (~160px)
            var c1 = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(
                snapCrowd, items, true, false, 48f, 1f, 0, "standard", "native", true, tier,
                out fitted, out logSz, out physSz, out effLayout, out effStyle, out tier, "left");
            Check(c1.CanDisplay && c1.StatusCode == "ready_crowded_stacked" && tier == TaskbarCrowdTier.StackedNarrow && c1.PhysicalLocation.X == 10,
                "#2563: left dock falls back to stacked narrow while staying on left edge");

            snapCrowd.AppButtonsLeftEdgePx = 92; // ~74px free: stacked (~90px) too wide, fits ring_compact (~64px)
            var c2 = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(
                snapCrowd, items, true, false, 48f, 1f, 0, "standard", "native", true, tier,
                out fitted, out logSz, out physSz, out effLayout, out effStyle, out tier, "left");
            Check(c2.CanDisplay && c2.StatusCode == "ready_crowded_compact" && tier == TaskbarCrowdTier.RingCompact && c2.PhysicalLocation.X == 10,
                "#2563: left dock falls back to ring_compact while staying on left edge");

            snapCrowd.AppButtonsLeftEdgePx = 30; // too narrow even for 1 compact ring
            var c3 = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(
                snapCrowd, items, true, false, 48f, 1f, 0, "standard", "native", true, tier,
                out fitted, out logSz, out physSz, out effLayout, out effStyle, out tier, "left");
            Check(!c3.CanDisplay && c3.StatusCode == "crowded_hidden" && tier == TaskbarCrowdTier.HiddenTrayFallback,
                "#2563: left dock degrades to crowded_hidden when space falls below 1 compact ring");

            // 6. Vertical taskbar ignores DockSide="left"
            var leftBar = MakeValidLeftBar();
            var sideSize = new Size(56, 92);
            var pVertDefault = TaskbarOverlayEvaluator.Evaluate(leftBar, sideSize, 0, "right");
            var pVertLeft = TaskbarOverlayEvaluator.Evaluate(leftBar, sideSize, 0, "left");
            Check(pVertLeft.CanDisplay && pVertLeft.PhysicalLocation == pVertDefault.PhysicalLocation && pVertLeft.StatusMessage.Contains("通知区上方"),
                "#2563: vertical edge taskbar ignores left dock side and stays above notification area");

            // 7. Live controller left dock render + micro-animation width transition stays on left + Style cache invalidation (#2484)
            var liveSettings = new AudioBindings { Theme = "auto", ReducedMotion = false, EnableMicroAnimations = true, RememberReadings = false };
            liveSettings.TaskbarOverlay.Enabled = true;
            liveSettings.TaskbarOverlay.DockSide = "left";
            liveSettings.TaskbarOverlay.OffsetX = 40;
            liveSettings.TaskbarOverlay.HideOfflineDevices = false;
            DeviceSettings.UseTransientConfiguration(liveSettings);

            Point lastCommitLoc = Point.Empty;
            var snapFactory = new Func<TaskbarEnvironmentSnapshot>(delegate {
                var s = MakeValidBottomBar();
                s.AppButtonsLeftEdgePx = 680;
                return s;
            });
            var commitFunc = new TaskbarOverlayCommitFunc(delegate(IntPtr hwnd, Point loc, Size logical, float scale, byte opacity, Action<Graphics, SizeF> paint, out int err) {
                lastCommitLoc = loc;
                err = 0;
                return true;
            });

            var systemDarkField = typeof(Style).GetField("systemDark", BindingFlags.Static | BindingFlags.NonPublic);
            bool realSystemDark = Style.TaskbarDark;
            using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 78, TimestampUtc = DateTime.UtcNow } }; }, delegate(int s) { return null; })) {
                using (var ctrl = new TaskbarBatteryOverlayController(owner, snapFactory, commitFunc)) {
                    ctrl.ApplySettings();
                    Application.DoEvents();
                    var form = ctrl.ActiveForm;
                    Check(form != null && form.OverlayVisible && lastCommitLoc.X == 50,
                        "#2563: live controller commits left-docked overlay at X=50 (10 + 40)");

                    // Simulate mid-transition micro-animation wider pill; must stay on left side, never jump to right
                    var microAnim = form.GetType().GetField("microAnim", Private).GetValue(form);
                    microAnim.GetType().GetField("pillWidthCur", Private).SetValue(microAnim, 180f);
                    form.RefreshNow(true);
                    Application.DoEvents();
                    Check(lastCommitLoc.X == 50,
                        "#2563: micro-animation pill width adjustment preserves left dock position without jumping right");

                    // Verify NotifyThemeChanged and startupVerifyTimer clear Style.systemDark cache (#2484)
                    systemDarkField.SetValue(null, !realSystemDark);
                    ctrl.NotifyThemeChanged();
                    Application.DoEvents();
                    Check((bool?)systemDarkField.GetValue(null) == realSystemDark,
                        "#2484: TaskbarBatteryOverlayController.NotifyThemeChanged refreshes Style.TaskbarDark cache");

                    systemDarkField.SetValue(null, !realSystemDark);
                    var startupTimer = (System.Windows.Forms.Timer)form.GetType().GetField("startupVerifyTimer", Private).GetValue(form);
                    typeof(System.Windows.Forms.Timer).GetMethod("OnTick", Private).Invoke(startupTimer, new object[] { EventArgs.Empty });
                    Application.DoEvents();
                    Check((bool?)systemDarkField.GetValue(null) == realSystemDark,
                        "#2484: TaskbarBatteryOverlay startupVerifyTimer refreshes Style.TaskbarDark cache");
                }
                owner.ExitThread();
            }
        } finally {
            Style.InvalidateTheme();
            DeviceSettings.UseTransientConfiguration(prevBindings);
        }
    }

    static void CenteredButtonProbeLayout() {
        Check(TaskbarEnvironmentProbe.ResolveCenteredAlignment(22631,null),"Win11 missing TaskbarAl defaults to centered");
        Check(!TaskbarEnvironmentProbe.ResolveCenteredAlignment(19045,1)&&!TaskbarEnvironmentProbe.ResolveCenteredAlignment(22631,0),"Win10 and explicit left alignment stay left");
        var snap=MakeValidBottomBar();snap.CenteredAlignment=true;
        TaskbarEnvironmentProbe.ApplyButtonBounds(snap,new[]{new Rectangle(760,1032,400,48),new Rectangle(-100,1032,20,48),new Rectangle(0,0,1920,1080)},new[]{new Rectangle(0,1032,180,48)});
        Check(snap.HasAppButtonBounds&&snap.HasLeftReservedBounds&&snap.AppButtonsLeftEdgePx==760&&snap.AppButtonsRightEdgePx==1160&&snap.LeftReservedRightEdgePx==180,"bounded probe preserves central buttons and widgets separately");
        var left=TaskbarOverlayEvaluator.Evaluate(snap,new Size(160,32),0,"left");
        Check(left.CanDisplay&&left.PhysicalLocation.X>=188&&left.PhysicalLocation.X+160<760,"left overlay avoids Widgets and central icons");
        var right=TaskbarOverlayEvaluator.Evaluate(snap,new Size(160,32),0,"right");
        Check(right.CanDisplay&&right.PhysicalLocation.X>1160&&right.PhysicalLocation.X+160<1680,"right overlay avoids central icons and notification tray");
        snap.LeftReservedRightEdgePx=740;
        Check(!TaskbarOverlayEvaluator.Evaluate(snap,new Size(160,32),0,"left").CanDisplay,"crowded Widgets gap degrades safely");

        // #3433: left-aligned taskbar (Win10 / Win11 left) falls back from left dock to notification-area side instead of flashing hidden.
        var leftAlignedSnap = MakeValidBottomBar();
        leftAlignedSnap.AlignmentKnown = true;
        leftAlignedSnap.CenteredAlignment = false;
        leftAlignedSnap.AppButtonsLeftEdgePx = 8;
        var resLeftFallback = TaskbarOverlayEvaluator.Evaluate(leftAlignedSnap, new Size(160, 28), 0, "left");
        Check(resLeftFallback.CanDisplay && resLeftFallback.StatusCode == "ready_avoided" &&
              resLeftFallback.PhysicalLocation.X == 1680 - 10 - 160 &&
              resLeftFallback.StatusMessage.Contains("左对齐"),
            "#3433: left-aligned taskbar falls back from left dock to notification area with ready_avoided and clear message");
        var hideTrayPref = new AudioBindings { HideTrayIcon = true };
        hideTrayPref.TaskbarOverlay.Enabled = true;
        Check(!TrayVisibilityPolicy.ShouldShowTrayIcon(hideTrayPref, resLeftFallback.StatusCode),
            "#3433: tray icon stays hidden when left-aligned fallback displays safely");
        List<TaskbarOverlayRenderer.Item> fbFitted;
        Size fbLog, fbPhys;
        string fbEffLayout, fbEffStyle;
        TaskbarCrowdTier fbTier;
        var fbItems = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Kind = "mouse", Percent = 50, Fresh = true }
        };
        var resCrowdFallback = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(
            leftAlignedSnap, fbItems, true, false, 48f, 1f, 0, "standard", "native", true, TaskbarCrowdTier.Normal,
            out fbFitted, out fbLog, out fbPhys, out fbEffLayout, out fbEffStyle, out fbTier, "left");
        Check(resCrowdFallback.CanDisplay && resCrowdFallback.StatusCode == "ready_avoided" &&
              resCrowdFallback.StatusMessage.Contains("左对齐") && fbTier == TaskbarCrowdTier.Normal,
            "#3433: crowd fallback keeps left-aligned taskbar visible on notification side");
        var centeredSnap = MakeValidBottomBar();
        centeredSnap.AlignmentKnown = true;
        centeredSnap.CenteredAlignment = true;
        centeredSnap.AppButtonsLeftEdgePx = 680;
        var resCenteredLeft = TaskbarOverlayEvaluator.Evaluate(centeredSnap, new Size(160, 28), 0, "left");
        Check(resCenteredLeft.CanDisplay && resCenteredLeft.StatusCode == "ready" && resCenteredLeft.PhysicalLocation.X == 10,
            "#3433: centered taskbar still honors left dock at X=10");

        // #3432: global QUNS_BUSY (2) does not falsely hide taskbar overlay for normal windows; real fullscreen states still hide.
        var busySnap = MakeValidBottomBar();
        busySnap.Obstruction = DisplayObstruction.UncertainFullscreen;
        busySnap.NotificationState = 2;
        busySnap.TaskbarCoveredByFullscreen = false;
        var resBusy = TaskbarOverlayEvaluator.Evaluate(busySnap, new Size(160, 28), 0);
        Check(resBusy.CanDisplay, "#3432: QUNS_BUSY (2) alone does not hide taskbar overlay");
        foreach (int fsState in new[] { 3, 4 }) {
            var fsSnap = MakeValidBottomBar();
            fsSnap.NotificationState = fsState;
            var resFs = TaskbarOverlayEvaluator.Evaluate(fsSnap, new Size(160, 28), 0);
            Check(!resFs.CanDisplay && resFs.StatusCode == "fullscreen_hidden",
                "#3432: NotificationState=" + fsState + " still hides taskbar overlay");
        }
        var covSnap = MakeValidBottomBar();
        covSnap.TaskbarCoveredByFullscreen = true;
        var resCov = TaskbarOverlayEvaluator.Evaluate(covSnap, new Size(160, 28), 0);
        Check(!resCov.CanDisplay && resCov.StatusCode == "fullscreen_hidden",
            "#3432: TaskbarCoveredByFullscreen still hides taskbar overlay");
        foreach (string shellCls in new[] { "MultitaskingViewFrame", "#32768", "Xaml_WindowedPopupClass", "Microsoft.UI.Content.PopupWindowSiteBridge" }) {
            Check(DesktopDisplayWatch.IsShellFlyoutClassName(shellCls),
                "#3432: recognizes shell flyout class " + shellCls);
        }

        // #3462: Win10 left-aligned MSTaskListWClass container stretching to TrayNotifyWnd must not pollute button bounds.
        var win10Bar = new Rectangle(0, 1032, 1920, 48);
        var stretchedList = new Rectangle(144, 1032, 1266, 48); // Right=1410 == trayLeft
        Check(!TaskbarEnvironmentProbe.ShouldUseTaskListContainerFallback(stretchedList, win10Bar, 1410, 0),
            "#3462: stretched MSTaskListWClass touching TrayNotifyWnd is ignored when IAccessible adds 0 buttons");
        var narrowList = new Rectangle(144, 1032, 600, 48); // Right=744 < trayLeft-24
        Check(TaskbarEnvironmentProbe.ShouldUseTaskListContainerFallback(narrowList, win10Bar, 1410, 0),
            "#3462: compact MSTaskListWClass with clear gap keeps fallback when IAccessible adds 0 buttons");
        Check(!TaskbarEnvironmentProbe.ShouldUseTaskListContainerFallback(narrowList, win10Bar, 1410, 3),
            "#3462: container fallback is skipped whenever IAccessible already reported buttons");

        // #3474: ThemePalette.IsLow includes threshold boundary (<=) and ResolveSemantics honors warning/critical thresholds in all 3 modes.
        var view20 = new BatteryView { Percent = 20, Fresh = true };
        var view21 = new BatteryView { Percent = 21, Fresh = true };
        Check(ThemePalette.IsLow(view20, 20) && !ThemePalette.IsLow(view21, 20),
            "#3474: ThemePalette.IsLow triggers at exact 20% threshold and not at 21%");
        var palDark = MicroAnimPalette.For(true);
        foreach (string semMode in new[] { "neutral", "tricolor", "mono" }) {
            var s20 = MicroAnimationEngine.ResolveSemantics(20, true, false, semMode, palDark, true, 20, 10);
            var s21 = MicroAnimationEngine.ResolveSemantics(21, true, false, semMode, palDark, true, 20, 10);
            Check(s20.Low && s20.Gauge.ToArgb() == palDark.Warn.ToArgb(),
                "#3474: " + semMode + " mode highlights exact 20% warning threshold");
            Check(!s21.Low, "#3474: " + semMode + " mode clears low flag at 21%");
            var sCustom = MicroAnimationEngine.ResolveSemantics(28, true, false, semMode, palDark, true, 30, 15);
            var sAbove = MicroAnimationEngine.ResolveSemantics(31, true, false, semMode, palDark, true, 30, 15);
            Check(sCustom.Low && !sAbove.Low, "#3474: " + semMode + " mode honors custom 30% warning threshold");
        }
    }

    [STAThread]
    static int Main(string[] args) {
        output = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Path.GetTempPath(), "myfinder-taskbar-tests");
        Directory.CreateDirectory(output);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        NativeDisplay.EnableDpiAwareness();

        Run("Win11 centered button probe and Widgets avoidance", CenteredButtonProbeLayout);
        Run("TaskbarOverlaySettings defaults and normalization", SettingsDefaultsAndNormalization);
        Run("Taskbar environment gating and degradation matrix", EnvironmentGatingAndDegradationMatrix);
        Run("Taskbar overlay recovery policy state machine", RecoveryPolicyStateMachine);
        Run("Taskbar overlay controller lifecycle and recovery", LiveControllerLifecycleAndDegradation);
        Run("Taskbar overlay auto-recovery and diagnostics exposure", ControllerRecoveryAndDiagnosticsExposure);
        Run("Taskbar overlay 6-device capacity and narrow-space step-down", SixDeviceCapacityAndSpaceStepDown);
        Run("Taskbar overlay secondary monitor selection and primary-game resilience", SecondaryMonitorSelectionAndFullscreenResilience);
        Run("Taskbar overlay stacked narrow, crowd fallback, and independent multi-monitor", StackedNarrowAndCrowdFallbackAndMultiMonitor);
        Run("Taskbar overlay TWS earbuds dual display and phone icon rendering", TwsEarbudsAndPhoneRendering);
        Run("Win11 26H2 taskbar flyout & blank click zero-flicker/zero-degrade (#1701)", Win1126H2TaskbarFlyoutAndBlankClickStability);
        Run("Fullscreen to windowed zero-flicker commit order and grace recovery", FullscreenToWindowedZeroFlickerAndGraceRecovery);
        Run("Instant disconnect, WM_DEVICECHANGE debounce, and all-view charging audit", InstantDisconnectHotplugAndChargingAudit);
        Run("Auto-hide taskbar reveal/retract dynamic display (#2256)", AutoHideTaskbarRevealSupport2256);
        Run("Minimal transparent 100% battery zero-clip rendering (#2389)", MinimalTransparent100PercentNoClip2389);
        Run("Autostart theme notify and cold-boot backdrop settle (#2484)", AutostartThemeAndStartupBackdropSettle2484);
        Run("Taskbar left-side dock for centered taskbar & theme cache reset (#2563/#2484)", TaskbarLeftDockForCenteredTaskbar2563);
        Run("DesktopDisplayWatch trusted Windows flyout image fail-closed check", DisplayWatchFlyoutImageTrust);
        Run("Taskbar overlay NaN scales, null items, and secondary monitor swap guards", TaskbarOverlayResilienceGuards);
        Run("#128 lowest battery sorting & #1701/#2759 flyout settle intervals", PrioritizeLowestAndFlyoutSettleRegression);
        Run("#3506 offline cached devices persist when HideOfflineDevices=false", OfflineCachedPersistenceRegression3506);
        Run("#3541 offline dimmed percent display mode", OfflineDimmedPercentDisplay3541);
        Run("System monitor network speed and disk read items and formatting", SystemMonitorItemsAndFormatting);
        Run("#3899 Win11 26300 flyout class and exit grace occlusion protection", Win1126300FlyoutExitGraceProtection);
        Run("#3745 taskbar overlay context menu includes refresh action", ContextMenuRefreshItem3745);
        Run("#3994 slim taskbar right-click menu", SlimTaskbarMenuAndSettingsPage3994);
        Run("#3815 left-aligned taskbar isolates detached right-side cluster", Issue3815DetachedRightCluster);
        Run("WP-07 taskbar low-battery charging dual-channel colors and fractional DPI 0.5f hairline alignment", Wp07TaskbarDualColorAndDpiAlignment);
        Run("en-US taskbar overlay and skin watchdog localization has no CJK leaks", EnglishLocalizationNoCjkLeak);
        Run("#3735 third-party vertical secondary taskbar probe and placement", ThirdPartyVerticalSecondaryTaskbar3735);
        Run("#4106 vertical taskbar renders native, matrix, and ring styles distinctly", VerticalGeometricStyles4106);
        Run("#4106 overlay form applies the selected style on a vertical taskbar", VerticalStyleReachesOverlayForm4106);
        Run("Control Center Placement null, save-failure, and monitor label guards", ControlCenterPlacementNullSaveAndMonitorGuards);
        Run("Showcase devices strictly excluded from taskbar overlay", ShowcaseIsolationFromTaskbarOverlay);
        Run("RC8-C studio shell toggle and TWS vector bolt rendering", StudioShellToggleAndTwsVectorBoltRendering);
        Run("v2.3.1 issue triage: startupVerifyTimer, display-off gate, and taskbar feedback diagnostic", IssueTriageV231Hardening);
        Run("#4685 transparent taskbar pill hit backing prevents click-through", TransparentHitBacking4685);
        Run("#4930 in-place fullscreen location change hides and restores taskbar overlay", InPlaceFullscreenLocationChangeRegression4930);
        Run("Taskbar overlay visual showcase render", RenderShowcasePng);

        Console.WriteLine(checks + " checks, " + failures + " failed groups");
        return failures == 0 ? 0 : 1;
    }

    static void Issue3815DetachedRightCluster() {
        var snap = MakeValidBottomBar();
        snap.CenteredAlignment = false;
        snap.AlignmentKnown = true;
        snap.TaskbarRect = new Rectangle(0, 1032, 1920, 48);
        snap.HasTrayNotifyRect = true;
        snap.TrayNotifyRect = new Rectangle(1680, 1032, 240, 48);
        snap.OccupiedRects = new List<Rectangle>();
        // Left app buttons (0..420) plus a detached right-side XAML / lyric button (1620..1660)
        var buttons = new[] {
            new Rectangle(4, 1032, 44, 48),
            new Rectangle(52, 1032, 120, 48),
            new Rectangle(180, 1032, 240, 48),
            new Rectangle(1620, 1032, 40, 48)
        };
        TaskbarEnvironmentProbe.ApplyButtonBounds(snap, buttons, null);
        Check(snap.HasAppButtonBounds && snap.AppButtonsLeftEdgePx == 4 && snap.AppButtonsRightEdgePx == 420,
            "#3815 left-aligned main app cluster stays at 4..420 without stretching to detached right button");
        Check(snap.OccupiedRects.Count == 1 && snap.OccupiedRects[0].Left == 1620 && snap.OccupiedRects[0].Right == 1660,
            "#3815 detached right button is moved to OccupiedRects for avoidance");
        var items = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Name = "Mouse", Kind = "mouse", Percent = 48, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "k1", Name = "Keyboard", Kind = "keyboard", Percent = 80, Fresh = true }
        };
        List<TaskbarOverlayRenderer.Item> fitted;
        Size logSz, physSz;
        string effLayout, effStyle;
        TaskbarCrowdTier tier;
        var res = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(
            snap, items, true, false, 48f, 1f, 0, "standard", "native", true, TaskbarCrowdTier.Normal,
            out fitted, out logSz, out physSz, out effLayout, out effStyle, out tier, "right");
        Check(res.CanDisplay && tier == TaskbarCrowdTier.Normal,
            "#3815 overlay displays in Normal tier instead of crowded_hidden (status=" + res.StatusCode + ")");
        Check(res.PhysicalLocation.X + physSz.Width <= 1620,
            "#3815 overlay sits cleanly to the left of the detached right button (right=" + (res.PhysicalLocation.X + physSz.Width) + ")");
    }

    static void DisplayWatchFlyoutImageTrust() {
        Check(DesktopDisplayWatch.IsTrustedWindowsFlyoutImage(@"C:\Windows\SystemApps\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\StartMenuExperienceHost.exe", @"C:\Windows\"),
            "accepts authentic StartMenuExperienceHost under Windows root");
        Check(DesktopDisplayWatch.IsTrustedWindowsFlyoutImage(@"C:\Windows\System32\ShellHost.exe", @"C:\Windows"),
            "normalizes Windows root without trailing backslash");
        Check(!DesktopDisplayWatch.IsTrustedWindowsFlyoutImage(@"C:\Windows\System32\ShellHost.exe", null),
            "fails closed when Windows root cannot be resolved");
        Check(!DesktopDisplayWatch.IsTrustedWindowsFlyoutImage(@"C:\Windows\System32\ShellHost.exe", "   "),
            "fails closed when Windows root is whitespace");
        Check(!DesktopDisplayWatch.IsTrustedWindowsFlyoutImage(@"C:\WindowsFake\ShellHost.exe", @"C:\Windows"),
            "rejects prefix-spoofed Windows directory");
        Check(!DesktopDisplayWatch.IsTrustedWindowsFlyoutImage(@"C:\Users\Alice\ShellExperienceHost.exe", @"C:\Windows\"),
            "rejects untrusted user-path executable with flyout filename");
        Check(!DesktopDisplayWatch.IsTrustedWindowsFlyoutImage(@"C:\Windows\System32\notepad.exe", @"C:\Windows\"),
            "rejects non-flyout Windows executables");
    }

    static void TaskbarOverlayResilienceGuards() {
        // 1. Non-finite dpiScale / baseDpiScale / taskbarLogicalThickness sanitize cleanly to 1f / 56f
        var snap = MakeValidBottomBar();
        float effNan = TaskbarBatteryOverlayForm.ComputeEffectiveScale(float.NaN, "large", snap, false, new Size(90, 32));
        float effInf = TaskbarBatteryOverlayForm.ComputeEffectiveScale(float.PositiveInfinity, "standard", snap, false, new Size(90, 32));
        Check(!Single.IsNaN(effNan) && !Single.IsInfinity(effNan) && effNan >= 1f && effInf == 1f,
            "ComputeEffectiveScale sanitizes NaN and Infinity baseDpiScale safely");

        Size logNan = TaskbarOverlayRenderer.ComputeLogicalSize(null, true, true, float.NaN, "standard");
        Check(logNan.Width >= 26 && logNan.Height > 0,
            "ComputeLogicalSize handles NaN taskbarLogicalThickness cleanly");

        var sparseItems = new List<TaskbarOverlayRenderer.Item> {
            null,
            new TaskbarOverlayRenderer.Item { Id = "m1", Name = "Mouse", Kind = "mouse", Percent = 88, Fresh = true },
            null
        };
        List<TaskbarOverlayRenderer.Item> fitted;
        Size logSz, physSz;
        string effLayout, effStyle;
        TaskbarCrowdTier tier;
        var pNan = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(
            snap, sparseItems, true, false, float.NaN, float.NaN, 0, "standard", "native", true, TaskbarCrowdTier.Normal,
            out fitted, out logSz, out physSz, out effLayout, out effStyle, out tier);
        Check(pNan.CanDisplay && physSz.Width > 0 && physSz.Height > 0,
            "EvaluateWithCrowdFallback sanitizes NaN scale and thickness cleanly");

        // 2. TaskbarOverlayRenderer.Paint tolerates null items in both horizontal and vertical layouts
        var palette = ThemePalette.For("graphite", true);
        using (var bmpH = LayeredSurface.RenderToBitmap(new Size(160, 36), 1f, delegate(Graphics g, SizeF s) {
            TaskbarOverlayRenderer.Paint(g, s, sparseItems, true, palette, true, false);
        }))
        using (var bmpV = LayeredSurface.RenderToBitmap(new Size(48, 120), 1f, delegate(Graphics g, SizeF s) {
            TaskbarOverlayRenderer.Paint(g, s, sparseItems, true, palette, true, true);
        })) {
            Check(bmpH.Width == 160 && bmpV.Width == 48,
                "TaskbarOverlayRenderer.Paint skips null items without throwing in horizontal and vertical layouts");
        }

        // 3. SecondaryTargetsMatch detects swapped secondary monitor identity even at identical count
        Check(TaskbarBatteryOverlayController.SecondaryTargetsMatch(
                new[] { @"\\.\DISPLAY2" },
                new[] { @"\\.\DISPLAY1", @"\\.\DISPLAY2" }),
            "SecondaryTargetsMatch returns true when monitor identities match");
        Check(!TaskbarBatteryOverlayController.SecondaryTargetsMatch(
                new[] { @"\\.\DISPLAY2" },
                new[] { @"\\.\DISPLAY1", @"\\.\DISPLAY3" }),
            "SecondaryTargetsMatch detects monitor hot-swap at equal secondary monitor count");
        Check(!TaskbarBatteryOverlayController.SecondaryTargetsMatch(
                new[] { @"\\.\DISPLAY2" },
                new[] { @"\\.\DISPLAY1" }),
            "SecondaryTargetsMatch detects removed secondary monitor");
        Check(TaskbarBatteryOverlayController.SecondaryTargetsMatch(
                new string[0],
                new[] { @"\\.\DISPLAY1" }),
            "SecondaryTargetsMatch returns true when single monitor has zero secondary forms");

        // 4. LayeredSurface overflow clamp, re-entrant paint disposal guard, and System32 P/Invoke pinning
        Size clampedPhys = LayeredSurface.ComputePhysicalSize(new Size(Int32.MaxValue, Int32.MaxValue), 4f);
        Check(clampedPhys.Width == LayeredSurface.MaxPhysicalDimension && clampedPhys.Height == LayeredSurface.MaxPhysicalDimension,
            "LayeredSurface.ComputePhysicalSize saturates huge logical dimensions cleanly instead of overflowing to 1x1");
        Size nanPhys = LayeredSurface.ComputePhysicalSize(new Size(120, 40), float.NaN);
        Check(nanPhys.Width == 120 && nanPhys.Height == 40,
            "LayeredSurface.ComputePhysicalSize normalizes NaN DPI scale to 1f");
        using (var dummy = new Form { ShowInTaskbar = false, Opacity = 0, Size = new Size(16, 16) }) {
            var hwnd = dummy.Handle;
            var surface = new LayeredSurface();
            bool reentrantOk = surface.Commit(hwnd, Point.Empty, new Size(24, 24), 1f, 255, delegate {
                surface.Dispose();
            });
            Check(!reentrantOk && !surface.LastCommitSucceeded,
                "LayeredSurface.Commit fails cleanly without throwing if paint disposes the surface");
            surface.Dispose();
        }
        int lsDllCount = 0;
        bool lsAllSys32 = true;
        foreach (var mi in typeof(LayeredSurface).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)) {
            if (Attribute.IsDefined(mi, typeof(System.Runtime.InteropServices.DllImportAttribute))) {
                lsDllCount++;
                var sp = (System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute)Attribute.GetCustomAttribute(mi, typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute));
                if (sp == null || sp.Paths != System.Runtime.InteropServices.DllImportSearchPath.System32) lsAllSys32 = false;
            }
        }
        Check(lsDllCount >= 13 && lsAllSys32,
            "LayeredSurface pins all Win32/GDI P/Invokes to DllImportSearchPath.System32");

        // 4. TaskbarOverlayRenderer.Paint safely no-ops on null Graphics, NaN/Infinity, and tiny/zero dimensions
        TaskbarOverlayRenderer.Paint(null, new SizeF(120, 32), sparseItems, true, palette, true, false);
        using (var tinyBmp = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(tinyBmp)) {
            foreach (SizeF badSize in new[] { new SizeF(0, 0), new SizeF(-10, 20), new SizeF(6, 20), new SizeF(40, 2), new SizeF(float.NaN, 28), new SizeF(80, float.PositiveInfinity) }) {
                TaskbarOverlayRenderer.Paint(g, badSize, sparseItems, true, palette, true, false);
                TaskbarOverlayRenderer.Paint(g, badSize, sparseItems, true, palette, true, true);
                TaskbarOverlayRenderer.Paint(g, badSize, new List<TaskbarOverlayRenderer.Item>(), true, palette, true, false);
            }
        }
        Check(true, "TaskbarOverlayRenderer.Paint guards null Graphics, NaN/Infinity, and zero/tiny bounds without throwing");

        // 5. Disposed TaskbarBatteryOverlayForm tolerates HandleMouseUp (left/right) and ClearAndDisposeMenuItems disposes nested dropdown items
        using (var form = new TaskbarBatteryOverlayForm(null, MakeValidBottomBar, null, null, null, null)) {
            var menu = (ContextMenuStrip)Field(form, "contextMenu");
            bool subDisposed = false, childDisposed = false;
            var sub = new ToolStripMenuItem("sub");
            var child = new ToolStripMenuItem("child");
            sub.Disposed += delegate { subDisposed = true; };
            child.Disposed += delegate { childDisposed = true; };
            sub.DropDownItems.Add(child);
            menu.Items.Add(sub);
            typeof(TaskbarBatteryOverlayForm).GetMethod("ClearAndDisposeMenuItems", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { menu.Items });
            Check(menu.Items.Count == 0 && subDisposed && childDisposed,
                "ClearAndDisposeMenuItems disposes both top-level and nested dropdown menu items");
            form.Dispose();
            var mouseUp = typeof(TaskbarBatteryOverlayForm).GetMethod("HandleMouseUp", Private);
            mouseUp.Invoke(form, new object[] { form, new MouseEventArgs(MouseButtons.Left, 1, 0, 0, 0) });
            mouseUp.Invoke(form, new object[] { form, new MouseEventArgs(MouseButtons.Right, 1, 0, 0, 0) });
            Check(true, "HandleMouseUp safely no-ops on disposed TaskbarBatteryOverlayForm");
        }
    }

    static void PrioritizeLowestAndFlyoutSettleRegression() {
        var prev = DeviceSettings.Current;
        try {
            var pref = new AudioBindings {
                ThemeStyle = "graphite",
                Theme = "dark",
                DeviceSortMode = "manual",
                RememberReadings = false,
                ReducedMotion = true
            };
            DeviceSettings.UseTransientConfiguration(pref);
            using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 85, TimestampUtc = DateTime.UtcNow } }; }, delegate(int s) { return null; })) {
                ((System.Windows.Forms.Timer)Field(owner, "refresh")).Stop();
                owner.NativeMousePresent = true;
                owner.Current = new BatteryReading { Percent = 85, TimestampUtc = DateTime.UtcNow };
                owner.GenericReady = true;
                string nowIso = DateTime.UtcNow.ToString("o");
                owner.WirelessDevices = new[] {
                    new WirelessDevice {
                        Id = "kb-100", Name = "X75 V2", Kind = "keyboard", Percent = 100, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current", ConfirmedAtUtc = nowIso
                    },
                    new WirelessDevice {
                        Id = "hs-50", Name = "WH-1000XM4", Kind = "headset", Percent = 50, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current", ConfirmedAtUtc = nowIso
                    },
                    new WirelessDevice {
                        Id = "chg-15", Name = "Charging Mouse", Kind = "mouse", Percent = 15, Fresh = true, Online = true, Charging = true, ChargingCheckedAtUtc = nowIso, ConnectionState = "connected", MeasurementState = "current", ConfirmedAtUtc = nowIso
                    }
                };

                // Default (PrioritizeLowestBattery=false, DeviceSortMode=manual): preserves card order (native mouse 85% first when maxDevices=1)
                var manualOne = TaskbarOverlayRenderer.CollectItems(owner, 1, true);
                Check(manualOne.Count == 1 && manualOne[0].Id == "native:mouse" && manualOne[0].Percent == 85,
                    "Manual mode retains default native mouse first when maxDevices=1");

                // Urgent sort without custom monitor order: puts lowest discharging battery (50% headset) first (#128)
                pref.DeviceSortMode = "urgent";
                DeviceSettings.UseTransientConfiguration(pref);
                var urgentOne = TaskbarOverlayRenderer.CollectItems(owner, 1, true);
                Check(urgentOne.Count == 1 && urgentOne[0].Id == "hs-50" && urgentOne[0].Percent == 50,
                    "DeviceSortMode=urgent prioritizes lowest non-charging battery (50%) when maxDevices=1");

                // Explicit PrioritizeLowestBattery=true overrides even with customOrder and orders charging after discharging
                pref.DeviceSortMode = "manual";
                pref.TaskbarOverlay.PrioritizeLowestBattery = true;
                DeviceSettings.UseTransientConfiguration(pref);
                var explicitAll = TaskbarOverlayRenderer.CollectItems(owner, 4, true, new[] { "kb-100", "native:mouse", "hs-50", "chg-15" });
                Check(explicitAll.Count == 4 && explicitAll[0].Id == "hs-50" && explicitAll[1].Id == "native:mouse" && explicitAll[2].Id == "kb-100" && explicitAll[3].Id == "chg-15",
                    "PrioritizeLowestBattery=true sorts discharging ascending (50%, 85%, 100%) ahead of charging (15%) even with customOrder (#128)");

                var settleArr = typeof(TaskbarBatteryOverlayForm).GetField("FlyoutSettleIntervalsMs", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) as int[];
                Check(settleArr != null && settleArr.Length >= 4 && settleArr[settleArr.Length - 1] >= 350,
                    "FlyoutSettleIntervalsMs includes >=350ms settle pass for Win11 26H2 flyout dismissal animation (#2759/#1701)");

                owner.ExitThread();
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }

    static void OfflineCachedPersistenceRegression3506() {
        var prev = DeviceSettings.Current;
        try {
            var pref = new AudioBindings {
                ThemeStyle = "graphite",
                Theme = "dark",
                DeviceSortMode = "manual",
                RememberReadings = true,
                ReducedMotion = true,
                TaskbarOverlay = new TaskbarOverlaySettings { Enabled = true, HideOfflineDevices = false, MaxDevices = 3 }
            };
            DeviceSettings.UseTransientConfiguration(pref);
            using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot(); }, delegate(int s) { return null; })) {
                ((System.Windows.Forms.Timer)Field(owner, "refresh")).Stop();
                owner.NativeMousePresent = false;
                owner.GenericReady = true;
                string nowIso = DateTime.UtcNow.ToString("o");
                string oldIso = DateTime.UtcNow.AddMinutes(-30).ToString("o");
                var onlineMouse = new WirelessDevice {
                    Id = "device-000000000000000000000001", Name = "ATK Mouse", Kind = "mouse", Percent = 80,
                    Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current", ConfirmedAtUtc = nowIso
                };
                var agedOutKb = new WirelessDevice {
                    Id = "device-000000000000000000000002", Name = "AULA-F87 5.0", Kind = "keyboard", Percent = 30,
                    Fresh = false, Online = false, ConnectionState = "disconnected", MeasurementState = "cached", ConfirmedAtUtc = oldIso
                };
                var mergedSec = new WirelessDevice {
                    Id = "device-000000000000000000000003", Name = "Mouse Cable", Kind = "mouse", Percent = 79,
                    Fresh = false, Online = false, ConnectionState = "disconnected", MeasurementState = "cached", ConfirmedAtUtc = oldIso
                };
                var agedOutMergedPri = new WirelessDevice {
                    Id = "device-000000000000000000000004", Name = "Merged Pri", Kind = "headset", Percent = 55,
                    Fresh = false, Online = false, ConnectionState = "disconnected", MeasurementState = "cached", ConfirmedAtUtc = oldIso
                };
                var agedOutMergedSec = new WirelessDevice {
                    Id = "device-000000000000000000000005", Name = "Merged Sec", Kind = "headset", Percent = 54,
                    Fresh = false, Online = false, ConnectionState = "disconnected", MeasurementState = "cached", ConfirmedAtUtc = oldIso
                };
                pref.ManualMergedPairs = new List<DeviceMergePair> {
                    new DeviceMergePair { PrimaryId = "device-000000000000000000000001", SecondaryId = "device-000000000000000000000003", PrimaryName = "ATK Mouse", SecondaryName = "Mouse Cable" },
                    new DeviceMergePair { PrimaryId = "device-000000000000000000000004", SecondaryId = "device-000000000000000000000005", PrimaryName = "Merged Pri", SecondaryName = "Merged Sec" }
                };
                DeviceSettings.UseTransientConfiguration(pref);
                owner.WirelessDevices = new[] { onlineMouse };
                var cacheDict = (Dictionary<string, WirelessDevice>)Field(owner, "wirelessCache");
                cacheDict[agedOutKb.Id] = agedOutKb;
                cacheDict[mergedSec.Id] = mergedSec;
                cacheDict[agedOutMergedSec.Id] = agedOutMergedSec;

                // HideOfflineDevices=true excludes aged-out cached devices
                var hidden = TaskbarOverlayRenderer.CollectItems(owner, 5, true);
                Check(hidden.Count == 1 && hidden[0].Id == onlineMouse.Id, "HideOfflineDevices=true excludes aged-out cached device");

                // HideOfflineDevices=false retains cached-kb (30%, Fresh=false), suppresses merged-sec, and projects merged-sec-only under merged-pri
                var shown = TaskbarOverlayRenderer.CollectItems(owner, 5, false);
                Check(shown.Count == 3, "HideOfflineDevices=false backfills aged-out cached devices without duplicating merged partner (got " + shown.Count + ")");
                Check(shown[0].Id == onlineMouse.Id && shown[0].Fresh, "Online device stays ahead of unordered cached offline devices");
                var kbItem = shown.Find(delegate(TaskbarOverlayRenderer.Item i) { return i.Id == agedOutKb.Id; });
                Check(kbItem != null && !kbItem.Fresh && kbItem.Percent == 30 && !kbItem.Charging, "Cached offline keyboard preserves 30% reading with Fresh=false");
                Check(!shown.Exists(delegate(TaskbarOverlayRenderer.Item i) { return i.Id == mergedSec.Id; }), "Merged secondary partner of online device is not backfilled as duplicate");
                var projected = shown.Find(delegate(TaskbarOverlayRenderer.Item i) { return i.Id == agedOutMergedPri.Id; });
                Check(projected != null && !projected.Fresh && projected.Percent == 54, "Orphan merged secondary cached device projects under PrimaryId");

                // When maxDevices=1, online device still wins over unordered cached offline device
                var slot1 = TaskbarOverlayRenderer.CollectItems(owner, 1, false);
                Check(slot1.Count == 1 && slot1[0].Id == onlineMouse.Id, "Unordered cached device never evicts online device from maxDevices slot");

                // Adding cached-kb to HiddenDeviceIds hides it immediately even when HideOfflineDevices=false
                pref.HiddenDeviceIds = new List<string> { agedOutKb.Id };
                DeviceSettings.UseTransientConfiguration(pref);
                var afterHide = TaskbarOverlayRenderer.CollectItems(owner, 5, false);
                Check(!afterHide.Exists(delegate(TaskbarOverlayRenderer.Item i) { return i.Id == agedOutKb.Id; }), "HiddenDeviceIds hides cached offline device even when HideOfflineDevices=false");

                // Both primary and secondary in cache produce only one merged card
                cacheDict[agedOutMergedPri.Id] = agedOutMergedPri;
                var afterBoth = TaskbarOverlayRenderer.CollectItems(owner, 5, false);
                Check(afterBoth.FindAll(delegate(TaskbarOverlayRenderer.Item i) { return i.Id == agedOutMergedPri.Id; }).Count == 1, "Both primary and secondary in cache produce only one merged card");

                owner.ExitThread();
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }

    static void ControlCenterPlacementNullSaveAndMonitorGuards() {
        var prev = DeviceSettings.Current.Clone();
        try {
            // 1. Secondary monitor layout labels are 1-based regardless of Screen.AllScreens order
            Check(ControlCenterForm.FormatMonitorLayoutLabel(true, 0) == "主屏独立排版",
                "primary screen uses 主屏独立排版");
            Check(ControlCenterForm.FormatMonitorLayoutLabel(false, 1) == "副屏 1 独立排版"
                && ControlCenterForm.FormatMonitorLayoutLabel(false, 2) == "副屏 2 独立排版",
                "secondary screens use 1-based 副屏 N 独立排版 without ever emitting 副屏 0");

            // 2. Disconnected tray group members with null/empty aliases, null group entry, and null Members never throw NRE
            var pref = new AudioBindings {
                RememberReadings = false,
                ReducedMotion = true,
                MouseAlias = null,
                HeadsetAlias = "",
                DeviceAliases = null,
                DesktopWidget = new DesktopWidgetSettings { Enabled = true, ClickThrough = false },
                TaskbarOverlay = new TaskbarOverlaySettings { Enabled = true, OffsetX = 0, CustomBackgroundColor = "#112233", CustomTextColor = "#FFFFFF" },
                TrayGroups = new List<TrayGroup> {
                    null,
                    new TrayGroup { Id = "grp-a", Name = "耳机组", Source = "lowest", DeviceId = "native:mouse", Members = new List<string> { null, "native:mouse", "native:headset", "ghost-id" } },
                    new TrayGroup { Id = "grp-null-members", Name = "空成员组", Source = "lowest", Members = null }
                }
            };
            DeviceSettings.UseTransientConfiguration(pref);

            using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot(); }, delegate(int s) { return null; })) {
                ((System.Windows.Forms.Timer)Field(owner, "refresh")).Stop();
                typeof(TrayContext).GetField("saveConfiguration", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(owner, (Action<AudioBindings>)delegate { throw new IOException("disk readonly"); });

                Func<ControlCenterForm, string> noticeText = delegate(ControlCenterForm cc) {
                    var lbl = (Label)Field(cc, "noticeLabel");
                    return lbl != null ? lbl.Text : "";
                };
                Action<Control> invokeClick = delegate(Control c) {
                    typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(c, new object[] { EventArgs.Empty });
                };

                using (var form = new ControlCenterForm(owner, ControlCenterPage.Placement, delegate { }, delegate { })) {
                    form.Opacity = 0; form.ShowInTaskbar = false; form.Show(); Application.DoEvents();

                    // Tray group member candidate collection handles null/blank aliases without null names
                    var collectMethod = typeof(ControlCenterForm).GetMethod("CollectTrayMemberCandidates", BindingFlags.Instance | BindingFlags.NonPublic);
                    var candidates = (List<WirelessCard>)collectMethod.Invoke(form, new object[] { pref });
                    Check(candidates.Count >= 3 && candidates.TrueForAll(delegate(WirelessCard c) { return c != null && !String.IsNullOrWhiteSpace(c.Name); }),
                        "CollectTrayMemberCandidates guarantees non-blank names for disconnected members with null/empty aliases");

                    // Opening pin/member menus on null-alias & null-Members groups must not throw NullReferenceException
                    invokeClick(form.Controls.Find("PinTrayGroupDeviceButton_grp-a", true)[0]);
                    Application.DoEvents();
                    invokeClick(form.Controls.Find("PickTrayGroupMembersButton_grp-null-members", true)[0]);
                    Application.DoEvents();
                    typeof(ControlCenterForm).GetMethod("ClearPickerMenu", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, null);

                    // Save failure on AddTrayGroupButton / DeleteTrayGroupButton preserves save-error notice
                    invokeClick(form.Controls.Find("AddTrayGroupButton", true)[0]);
                    Application.DoEvents();
                    Check(noticeText(form).Contains("设置未保存") && !noticeText(form).Contains("已添加附加托盘图标"),
                        "AddTrayGroupButton failure preserves save-error notice");

                    invokeClick(form.Controls.Find("DeleteTrayGroupButton_grp-a", true)[0]);
                    Application.DoEvents();
                    Check(noticeText(form).Contains("设置未保存") && !noticeText(form).Contains("已删除"),
                        "DeleteTrayGroupButton failure preserves save-error notice");

                    // Desktop widget card: ClickThrough save failure reverts toggle and does not claim click-through enabled
                    typeof(ControlCenterForm).GetField("selectedPlacementCard", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(form, 1);
                    typeof(ControlCenterForm).GetMethod("RebuildCurrentPage", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, new object[] { false });
                    Application.DoEvents();
                    var ctToggle = (ControlCenterToggle)form.Controls.Find("WidgetClickThroughToggle", true)[0];
                    Check(!ctToggle.Checked, "WidgetClickThroughToggle starts unchecked");
                    invokeClick(ctToggle);
                    Application.DoEvents();
                    var ctAfter = (ControlCenterToggle)form.Controls.Find("WidgetClickThroughToggle", true)[0];
                    Check(!ctAfter.Checked && noticeText(form).Contains("设置未保存") && !noticeText(form).Contains("已开启鼠标穿透"),
                        "WidgetClickThroughToggle failure reverts toggle and keeps save-error notice");

                    // Taskbar card: offset stepper & custom color reset stay synced to persisted values on save failure
                    typeof(ControlCenterForm).GetField("selectedPlacementCard", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(form, 2);
                    typeof(ControlCenterForm).GetMethod("RebuildCurrentPage", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, new object[] { false });
                    Application.DoEvents();
                    invokeClick(form.Controls.Find("TaskbarOffsetLeftButton", true)[0]);
                    Application.DoEvents();
                    var valBtn = (ControlCenterButton)form.Controls.Find("TaskbarOffsetValueButton", true)[0];
                    Check(valBtn.Text == "0 px (默认)" && noticeText(form).Contains("设置未保存"),
                        "CreateTaskbarOffsetStepper does not advance displayed offset when save fails");

                    invokeClick(form.Controls.Find("TaskbarCustomResetColorButton", true)[0]);
                    Application.DoEvents();
                    var bgBtnAfter = (ControlCenterButton)form.Controls.Find("TaskbarCustomBgColorButton", true)[0];
                    Check(bgBtnAfter.Text.Contains("#112233") && noticeText(form).Contains("设置未保存"),
                        "CreateCustomColorControl reset preserves persisted color label when save fails");

                    form.Close();
                }
                owner.ExitThread();
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }

    static Bitmap RenderHorizontalMode(List<TaskbarOverlayRenderer.Item> items, string style, string layoutMode, string offlineMode) {
        var ctrl = new MicroAnimationController();
        ctrl.ResetImmediate(items, style, true, layoutMode);
        var sample = BackdropColorSampler.FromSolidColor(Color.FromArgb(24, 26, 30));
        int w = layoutMode == "ring_compact" ? 46 : (layoutMode == "stacked" ? 56 : 100);
        int h = layoutMode == "stacked" ? 30 : 28;
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) {
            g.Clear(Color.Transparent);
            ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(0, 0, w, h), style, "neutral", true, sample, "auto_blend", 100, 1000.0, 0f, 0f, null, null, layoutMode, "inline", offlineMode);
        }
        return bmp;
    }

    static Bitmap RenderVerticalMode(List<TaskbarOverlayRenderer.Item> items, string offlineMode) {
        var sample = BackdropColorSampler.FromSolidColor(Color.FromArgb(24, 26, 30));
        var bmp = new Bitmap(56, 60, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) {
            g.Clear(Color.Transparent);
            TaskbarOverlayRenderer.Paint(g, new SizeF(56, 60), items, true, ThemePalette.Current(true), true, true, sample, "auto_blend", 100, "neutral", null, null, offlineMode);
        }
        return bmp;
    }

    static void OfflineDimmedPercentDisplay3541() {
        var def = new TaskbarOverlaySettings();
        Check(def.OfflineDisplayMode == "sleep_label", "OfflineDisplayMode defaults to sleep_label");
        Check(TaskbarOverlaySettings.NormalizeOfflineDisplayMode(null) == "sleep_label", "null normalizes to sleep_label");
        Check(TaskbarOverlaySettings.NormalizeOfflineDisplayMode("invalid") == "sleep_label", "invalid normalizes to sleep_label");
        Check(TaskbarOverlaySettings.NormalizeOfflineDisplayMode("DIMMED_PERCENT") == "dimmed_percent", "DIMMED_PERCENT normalizes case-insensitively");

        var prev = DeviceSettings.Current;
        try {
            var pref = new AudioBindings {
                TaskbarOverlay = new TaskbarOverlaySettings { HideOfflineDevices = false, OfflineDisplayMode = "dimmed_percent" }
            };
            string tempFile = Path.Combine(Path.GetTempPath(), "myfinder-3541-" + Guid.NewGuid().ToString("N") + ".json");
            try {
                DeviceSettings.SaveBindings(tempFile, pref);
                var loaded = DeviceSettings.LoadBindings(tempFile);
                Check(loaded.TaskbarOverlay != null && loaded.TaskbarOverlay.OfflineDisplayMode == "dimmed_percent",
                    "OfflineDisplayMode round-trips through DeviceSettings serialization");
            } finally {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }

            var sleepingWithPct = new List<TaskbarOverlayRenderer.Item> {
                new TaskbarOverlayRenderer.Item { Id = "device-000000000000000000000041", Name = "ATK Mouse", Kind = "mouse", Percent = 42, Fresh = false }
            };
            foreach (var cfg in new[] {
                new[] { "native", "standard" },
                new[] { "matrix", "standard" },
                new[] { "ring", "standard" },
                new[] { "native", "stacked" },
                new[] { "ring", "ring_compact" }
            }) {
                using (var a = RenderHorizontalMode(sleepingWithPct, cfg[0], cfg[1], "sleep_label"))
                using (var b = RenderHorizontalMode(sleepingWithPct, cfg[0], cfg[1], "dimmed_percent")) {
                    Check(BitmapsDiffer(a, b), "#3541 horizontal " + cfg[0] + "/" + cfg[1] + " differs between sleep_label and dimmed_percent");
                }
            }
            using (var va = RenderVerticalMode(sleepingWithPct, "sleep_label"))
            using (var vb = RenderVerticalMode(sleepingWithPct, "dimmed_percent")) {
                Check(BitmapsDiffer(va, vb), "#3541 vertical renderer differs between sleep_label and dimmed_percent");
            }

            var sleepingNoPct = new List<TaskbarOverlayRenderer.Item> {
                new TaskbarOverlayRenderer.Item { Id = "device-000000000000000000000042", Name = "NoPct", Kind = "mouse", Percent = null, Fresh = false }
            };
            using (var a = RenderHorizontalMode(sleepingNoPct, "native", "standard", "sleep_label"))
            using (var b = RenderHorizontalMode(sleepingNoPct, "native", "standard", "dimmed_percent")) {
                Check(!BitmapsDiffer(a, b), "#3541 sleeping item without percent falls back identically to sleep_label");
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }

    static void SlimTaskbarMenuAndSettingsPage3994() {
        using (var form = new TaskbarBatteryOverlayForm(null, MakeValidBottomBar, null, null, null, null)) {
            var menu = (ContextMenuStrip)Field(form, "contextMenu");
            var onOpening = typeof(ToolStripDropDown).GetMethod("OnOpening", BindingFlags.Instance | BindingFlags.NonPublic);
            onOpening.Invoke(menu, new object[] { new System.ComponentModel.CancelEventArgs() });
            var texts = new List<string>();
            foreach (ToolStripItem item in menu.Items) texts.Add(item is ToolStripSeparator ? "-" : item.Text);
            string actual = String.Join("|", texts.ToArray());
            Check(actual == "打开控制中心|任务栏样式与显示设置|立即刷新电量|-|退出",
                "#3994/#4708 taskbar right-click menu places refresh second-to-last: " + actual);
        }
    }

    static void ContextMenuRefreshItem3745() {
        using (var form = new TaskbarBatteryOverlayForm(null, MakeValidBottomBar, null, null, null, null)) {
            var menu = (ContextMenuStrip)Field(form, "contextMenu");
            var onOpening = typeof(ToolStripDropDown).GetMethod("OnOpening", BindingFlags.Instance | BindingFlags.NonPublic);
            onOpening.Invoke(menu, new object[] { new System.ComponentModel.CancelEventArgs() });
            bool found = false;
            foreach (ToolStripItem item in menu.Items) {
                if (item != null && item.Text == "立即刷新电量") { found = true; break; }
            }
            Check(found, "#3745 context menu includes 立即刷新电量");
        }
    }

    static void ThirdPartyVerticalSecondaryTaskbar3735() {
        Rectangle mon = new Rectangle(1920, 0, 1080, 1920);
        Rectangle strip;
        int edge;

        Check(TaskbarEnvironmentProbe.InferWorkAreaReservedStrip(mon, new Rectangle(1982, 0, 1018, 1920), out strip, out edge) &&
            edge == TaskbarEnvironmentProbe.EdgeLeft && strip == new Rectangle(1920, 0, 62, 1920),
            "#3735 infers left vertical strip");
        Check(TaskbarEnvironmentProbe.InferWorkAreaReservedStrip(mon, new Rectangle(1920, 0, 1018, 1920), out strip, out edge) &&
            edge == TaskbarEnvironmentProbe.EdgeRight && strip == new Rectangle(2938, 0, 62, 1920),
            "#3735 infers right vertical strip");
        Check(TaskbarEnvironmentProbe.InferWorkAreaReservedStrip(mon, new Rectangle(1920, 48, 1080, 1872), out strip, out edge) &&
            edge == TaskbarEnvironmentProbe.EdgeTop,
            "#3735 infers top strip");
        Check(TaskbarEnvironmentProbe.InferWorkAreaReservedStrip(mon, new Rectangle(1920, 0, 1080, 1872), out strip, out edge) &&
            edge == TaskbarEnvironmentProbe.EdgeBottom,
            "#3735 infers bottom strip");
        Check(!TaskbarEnvironmentProbe.InferWorkAreaReservedStrip(mon, mon, out strip, out edge),
            "#3735 returns false when no reserved strip exists");

        int matched;
        Check(TaskbarEnvironmentProbe.MatchThirdPartyTaskbarCandidate(
            mon, mon, "DFTaskbarWindowClass", new Rectangle(1920, 0, 62, 1920), true, false, out matched) &&
            matched == TaskbarEnvironmentProbe.EdgeLeft,
            "#3735 recognizes DisplayFusion left vertical taskbar even with auto-hide work area");
        Check(TaskbarEnvironmentProbe.MatchThirdPartyTaskbarCandidate(
            mon, new Rectangle(1920, 0, 1020, 1920), "CustomAppBarClass", new Rectangle(2940, 0, 60, 1920), true, false, out matched) &&
            matched == TaskbarEnvironmentProbe.EdgeRight,
            "#3735 recognizes unknown-class AppBar right vertical taskbar matching work area strip");
        Check(!TaskbarEnvironmentProbe.MatchThirdPartyTaskbarCandidate(
            mon, new Rectangle(1920, 0, 1020, 1920), "Chrome_WidgetWin_1", new Rectangle(1920, 0, 1080, 1920), true, false, out matched),
            "#3735 rejects maximized browser window");
        Check(!TaskbarEnvironmentProbe.MatchThirdPartyTaskbarCandidate(
            mon, new Rectangle(1920, 0, 1020, 1920), "Chrome_WidgetWin_1", new Rectangle(1920, 0, 500, 1920), true, false, out matched),
            "#3735 rejects half-screen side-snapped window");
        Check(!TaskbarEnvironmentProbe.MatchThirdPartyTaskbarCandidate(
            mon, mon, "DFTaskbarWindowClass", new Rectangle(1920, 0, 62, 1920), false, false, out matched),
            "#3735 rejects invisible taskbar window");
        Check(!TaskbarEnvironmentProbe.MatchThirdPartyTaskbarCandidate(
            mon, mon, "DFTaskbarWindowClass", new Rectangle(1920, 0, 62, 1920), true, true, out matched),
            "#3735 rejects cloaked taskbar window");

        foreach (int testEdge in new[] { TaskbarEnvironmentProbe.EdgeLeft, TaskbarEnvironmentProbe.EdgeRight }) {
            foreach (int barW in new[] { 62, 48 }) {
                int barX = testEdge == TaskbarEnvironmentProbe.EdgeLeft ? mon.Left : (mon.Right - barW);
                var snap = new TaskbarEnvironmentSnapshot {
                    HasTaskbarWindow = true,
                    IsSecondaryTaskbar = true,
                    IsThirdPartyTaskbar = true,
                    TaskbarVisible = true,
                    TaskbarEdge = testEdge,
                    TaskbarRect = new Rectangle(barX, 0, barW, 1920),
                    PrimaryMonitorBounds = mon,
                    HasTrayNotifyRect = false,
                    NotificationState = 5,
                    Obstruction = DisplayObstruction.None,
                    OccupiedRects = new List<Rectangle>()
                };
                var items = new List<TaskbarOverlayRenderer.Item> {
                    new TaskbarOverlayRenderer.Item { Id = "m1", Name = "Mouse", Kind = "mouse", Percent = 80, Fresh = true }
                };
                List<TaskbarOverlayRenderer.Item> fitted;
                Size logicalSz, physSz;
                var place = TaskbarOverlayEvaluator.EvaluateFittingItems(snap, items, true, true, barW, 1f, 0, "standard", out fitted, out logicalSz, out physSz);
                Check(place.CanDisplay, "#3735 places overlay on third-party vertical secondary bar edge=" + testEdge + " w=" + barW);
                Check(place.StatusMessage != null && place.StatusMessage.Contains("第三方"), "#3735 status identifies third-party taskbar");
                Check(place.PhysicalLocation.X >= barX && place.PhysicalLocation.X + physSz.Width <= barX + barW, "#3735 keeps X strictly inside vertical bar");
                Check(place.PhysicalLocation.Y >= 0 && place.PhysicalLocation.Y + physSz.Height <= 1920 - 56, "#3735 keeps Y above default bottom clock guard");
                var dragged = TaskbarOverlayEvaluator.Evaluate(snap, physSz, -1200);
                Check(dragged.CanDisplay && dragged.PhysicalLocation.Y >= 0 && dragged.PhysicalLocation.Y + physSz.Height <= 1920, "#3735 clamps extreme drag offset inside vertical bar");
            }
        }
    }

    static void SystemMonitorItemsAndFormatting() {
        Check(SystemMonitorSampler.FormatRate(0) == "0K/s", "0 bytes/s formats as 0K/s");
        Check(SystemMonitorSampler.FormatRate(512.0 * 1024.0) == "512K/s", "512 KiB/s formats as 512K/s");
        Check(SystemMonitorSampler.FormatRate(12.3 * 1024.0) == "12.3K/s", "values below 100 KiB/s keep one decimal");
        Check(SystemMonitorSampler.FormatRate(12.3 * 1024.0 * 1024.0).StartsWith("12.3M/s"), "12.3 MiB/s formats as 12.3M/s");
        Check(SystemMonitorSampler.FormatRate(-1) == "--", "negative rate formats as --");
        Check(SystemMonitorSampler.FormatRate(Double.NaN) == "--", "NaN rate formats as --");
        Check(SystemMonitorSampler.FormatRateShort(1536.0) == "1.5K", "short rate omits /s suffix");

        var settings = new TaskbarOverlaySettings();
        Check(!settings.ShowNetworkSpeed && !settings.ShowDiskRead, "monitor toggles default off");
        SystemMonitorSampler.SetEnabled(false, false);
        Check(!SystemMonitorSampler.IsRunning && !SystemMonitorSampler.NetworkAvailable && !SystemMonitorSampler.DiskAvailable, "SetEnabled(false, false) stops sampler immediately for 0% idle CPU");
        SystemMonitorSampler.Shutdown();
        Check(!SystemMonitorSampler.IsRunning, "Shutdown leaves sampler stopped");

        var list = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "device-000000000000000000000043", Name = "Mouse", Kind = "mouse", Percent = 80, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "monitor_net", Name = "网速", Kind = "monitor", IsMonitor = true, Fresh = true, ValueText = "↓1.2M/s\n↑512.0K/s" },
            new TaskbarOverlayRenderer.Item { Id = "monitor_disk_read", Name = "硬盘读", Kind = "monitor", IsMonitor = true, Fresh = true, ValueText = "4.5M/s" }
        };
        var size = TaskbarOverlayRenderer.ComputeLogicalSize(list, false, false, 56f, "standard", "native");
        Check(size.Width > 0 && size.Height > 0, "monitor items produce a valid logical size");
        var netOnly = TaskbarOverlayRenderer.ComputeLogicalSize(new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "monitor_net", Name = "网速", Kind = "monitor", IsMonitor = true, Fresh = true, ValueText = "↓1.2M/s\n↑512.0K/s" }
        }, false, false, 56f, "standard", "native");
        var diskOnly = TaskbarOverlayRenderer.ComputeLogicalSize(new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "monitor_disk_read", Name = "硬盘读", Kind = "monitor", IsMonitor = true, Fresh = true, ValueText = "4.5M/s" }
        }, false, false, 56f, "standard", "native");
        Check(netOnly.Width > diskOnly.Width, "merged network item is wider than a single-rate monitor item");
        Check(TaskbarOverlayRenderer.IsNetworkMonitor("monitor_net") && !TaskbarOverlayRenderer.IsNetworkMonitor("monitor_disk_read"), "network monitor id is recognized");
        var monLines = TaskbarOverlayRenderer.MonitorValueLines("↓1.2M/s\n↑512.0K/s");
        Check(monLines.Length == 2 && monLines[0] == "↓1.2M/s" && monLines[1] == "↑512.0K/s", "network value text splits into down and up lines");
        Check(TaskbarOverlayRenderer.MonitorValueCompact("↓1.2M/s\n↑512.0K/s") == "↓1.2M ↑512.0K", "compact network value joins the two lines without /s");
        Check(TaskbarOverlayRenderer.MonitorItemWidth("monitor_disk_read", 46f, false, false, false) > 46f, "disk monitor reserves room for a side-by-side title");

        var alt = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "monitor_net", Name = "网速", Kind = "monitor", IsMonitor = true, Fresh = true, ValueText = "↓2.4M/s\n↑512.0K/s" }
        };
        var baseMonitor = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "monitor_net", Name = "网速", Kind = "monitor", IsMonitor = true, Fresh = true, ValueText = "↓1.2M/s\n↑512.0K/s" }
        };
        foreach (var cfg in new[] {
            new[] { "native", "standard" },
            new[] { "matrix", "stacked" },
            new[] { "ring", "ring_compact" }
        }) {
            using (var a = RenderHorizontalMode(baseMonitor, cfg[0], cfg[1], "sleep_label"))
            using (var b = RenderHorizontalMode(alt, cfg[0], cfg[1], "sleep_label")) {
                Check(BitmapsDiffer(a, b), "horizontal monitor render differs when the rate text changes (" + cfg[0] + "/" + cfg[1] + ")");
            }
        }
        using (var va = RenderVerticalMode(baseMonitor, "sleep_label"))
        using (var vb = RenderVerticalMode(alt, "sleep_label")) {
            Check(BitmapsDiffer(va, vb), "vertical monitor render differs when the rate text changes");
        }

        // #4925: tighten standard network speed width and scale cleanly when LargeFont is enabled.
        var prevCfg = DeviceSettings.Current;
        try {
            DeviceSettings.UseTransientConfiguration(new AudioBindings { FontSize = "normal" });
            float normalNetW = TaskbarOverlayRenderer.NetworkMonitorWidth(46f, false, false, false);
            float normalDiskW = TaskbarOverlayRenderer.MonitorItemWidth("monitor_disk_read", 46f, false, false, false);
            Check(normalNetW < 88f && normalNetW > normalDiskW, "#4925 standard network width is tightened and wider than disk monitor (" + normalNetW + " vs " + normalDiskW + ")");

            DeviceSettings.UseTransientConfiguration(new AudioBindings { FontSize = "large" });
            float largeNetW = TaskbarOverlayRenderer.NetworkMonitorWidth(46f, false, false, false);
            float largeDiskW = TaskbarOverlayRenderer.MonitorItemWidth("monitor_disk_read", 46f, false, false, false);
            Check(largeNetW > normalNetW && largeNetW > largeDiskW, "#4925 LargeFont expands network and disk monitor slots cleanly (" + largeNetW + " vs " + largeDiskW + ")");
            using (var la = RenderHorizontalMode(baseMonitor, "native", "standard", "sleep_label"))
            using (var lb = RenderHorizontalMode(alt, "native", "standard", "sleep_label")) {
                Check(BitmapsDiffer(la, lb), "#4925 LargeFont dual-line network monitor updates when rate text changes");
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prevCfg);
        }
    }

    static void Win1126300FlyoutExitGraceProtection() {
        Check(DesktopDisplayWatch.IsShellFlyoutClassName("Microsoft.UI.Content.DesktopChildSiteBridge"),
            "#3899 recognizes Microsoft.UI.Content.DesktopChildSiteBridge as Win11 shell flyout host");
        Check(DesktopDisplayWatch.IsShellClassName("Microsoft.UI.Content.DesktopChildSiteBridge"),
            "#3899 treats Microsoft.UI.Content.DesktopChildSiteBridge as shell class");

        var settings = new AudioBindings();
        settings.TaskbarOverlay.Enabled = true;
        settings.TaskbarOverlay.HideOfflineDevices = false;
        DeviceSettings.UseTransientConfiguration(settings);

        bool behind = false;
        bool flyoutActive = false;
        int recreateRequests = 0;
        var snapFactory = new Func<TaskbarEnvironmentSnapshot>(delegate {
            return new TaskbarEnvironmentSnapshot {
                HasTaskbarWindow = true,
                TaskbarVisible = true,
                AutoHideEnabled = false,
                TaskbarEdge = TaskbarEnvironmentProbe.EdgeBottom,
                TaskbarRect = new Rectangle(0, 1032, 1920, 48),
                HasTrayNotifyRect = true,
                TrayNotifyRect = new Rectangle(1720, 1032, 200, 48),
                PrimaryMonitorBounds = new Rectangle(0, 0, 1920, 1080),
                Obstruction = DisplayObstruction.None,
                NotificationState = 5,
                SelfBehindTaskbar = behind,
                ShellFlyoutActive = flyoutActive,
                TaskbarForeground = false,
                OccupiedRects = new List<Rectangle>()
            };
        });
        var commitFunc = new TaskbarOverlayCommitFunc(delegate(IntPtr hwnd, Point loc, Size logical, float scale, byte opacity, Action<Graphics, SizeF> paint, out int err) {
            err = 0;
            return true;
        });

        using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 73, TimestampUtc = DateTime.UtcNow } }; }, delegate(int s) { return null; })) {
            var policy = new TaskbarOverlayRecoveryPolicy();
            using (var form = new TaskbarBatteryOverlayForm(owner, snapFactory, commitFunc, policy, delegate(string reason) { recreateRequests++; })) {
                form.StartWatching();
                Application.DoEvents();
                Check(form.OverlayVisible && form.WatchTimerIntervalForTest == 400, "#3899 starts at 400ms idle poll");

                flyoutActive = true;
                behind = true;
                form.RefreshNow(false);
                Check(form.WatchTimerIntervalForTest == 120, "#3899 speeds watchTimer up to 120ms during flyout");

                // Simulate flyout just closed with exit grace active
                flyoutActive = false;
                form.ArmFlyoutExitGraceForTest();
                for (int i = 0; i < 6; i++) form.RefreshNow(false);
                Check(form.OverlayVisible && policy.ConsecutiveBehindTaskbar == 0 && recreateRequests == 0 && form.WatchTimerIntervalForTest == 120,
                    "#3899 flyout exit grace keeps overlay healthy without burning recreate budget");

                // Once grace expires, timer returns to 400ms when not behind/active
                form.ExpireFlyoutExitGraceForTest();
                behind = false;
                form.RefreshNow(false);
                Check(form.WatchTimerIntervalForTest == 400, "#3899 restores 400ms watchTimer once flyout exit grace expires");
            }
            owner.ExitThread();
        }
    }

    const int VerticalMargin = 6;

    // Renders with a transparent margin around the pill so anything painted outside its bounds is detectable.
    static Bitmap RenderVerticalStyle(List<TaskbarOverlayRenderer.Item> items, string style, bool showIcons, bool dark, int thickness, float scale) {
        Size pill = TaskbarOverlayRenderer.ComputeLogicalSize(items, showIcons, true, thickness, "standard", style);
        var backdrop = BackdropColorSampler.FromSolidColor(dark ? Color.FromArgb(24, 26, 30) : Color.FromArgb(246, 247, 249));
        return LayeredSurface.RenderToBitmap(new Size(pill.Width + VerticalMargin * 2, pill.Height + VerticalMargin * 2), scale, delegate(Graphics g, SizeF s) {
            g.TranslateTransform(VerticalMargin, VerticalMargin);
            TaskbarOverlayRenderer.Paint(g, pill, items, showIcons, ThemePalette.For("graphite", dark), dark, true, backdrop, "card", 100, "tricolor", null, null, "sleep_label", style);
        });
    }

    static int DifferingPixels(Bitmap a, Bitmap b) {
        int count = 0;
        for (int y = 0; y < a.Height; y++) for (int x = 0; x < a.Width; x++) if (a.GetPixel(x, y) != b.GetPixel(x, y)) count++;
        return count;
    }

    static bool ContainsColor(Bitmap bmp, Color color) {
        for (int y = 0; y < bmp.Height; y++) for (int x = 0; x < bmp.Width; x++) {
            Color c = bmp.GetPixel(x, y);
            if (c.A > 250 && Math.Abs(c.R - color.R) <= 3 && Math.Abs(c.G - color.G) <= 3 && Math.Abs(c.B - color.B) <= 3) return true;
        }
        return false;
    }

    static bool MarginIsEmpty(Bitmap bmp, float scale) {
        int m = (int)Math.Floor(VerticalMargin * scale) - 1;
        for (int y = 0; y < bmp.Height; y++) for (int x = 0; x < bmp.Width; x++) {
            bool outside = x < m || y < m || x >= bmp.Width - m || y >= bmp.Height - m;
            if (outside && bmp.GetPixel(x, y).A != 0) return false;
        }
        return true;
    }

    static List<TaskbarOverlayRenderer.Item> VerticalStyleItems(int percent, bool charging) {
        return new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "device-000000000000000000004106", Name = "Mouse", Kind = "mouse", Percent = percent, Fresh = true, Charging = charging, WarningThreshold = 20, CriticalThreshold = 15 },
            new TaskbarOverlayRenderer.Item { Id = "device-000000000000000000004107", Name = "Headset", Kind = "headset", Percent = 63, Fresh = true, WarningThreshold = 20, CriticalThreshold = 15 }
        };
    }

    static void VerticalGeometricStyles4106() {
        string[] styles = { "native", "matrix", "ring" };
        foreach (bool dark in new[] { true, false })
        foreach (bool icons in new[] { true, false })
        foreach (bool charging in new[] { false, true })
        foreach (int percent in new[] { 14, 78, 100 }) {
            var items = VerticalStyleItems(percent, charging);
            string scene = (dark ? "dark" : "light") + (icons ? "/icons" : "/numbers") + (charging ? "/charging " : "/idle ") + percent + "%";
            foreach (int thickness in new[] { 30, 48, 62 })
            foreach (float scale in new[] { 1f, 1.5f }) {
                var renders = new List<Bitmap>();
                try {
                    foreach (string style in styles) {
                        var bmp = RenderVerticalStyle(items, style, icons, dark, thickness, scale);
                        renders.Add(bmp);
                        Check(MarginIsEmpty(bmp, scale), "#4106 " + style + " stays inside the vertical pill (" + scene + " w=" + thickness + " x" + scale + ")");
                    }
                    for (int a = 0; a < styles.Length; a++) for (int b = a + 1; b < styles.Length; b++) {
                        int diff = DifferingPixels(renders[a], renders[b]);
                        Check(diff >= 40, "#4106 vertical " + styles[a] + " and " + styles[b] + " are visibly distinct (" + scene + " w=" + thickness + " x" + scale + " diff=" + diff + ")");
                    }
                } finally {
                    foreach (var bmp in renders) bmp.Dispose();
                }
            }

            // Dual-channel charging colors survive in every style: emerald bolt plus digits in the real level color.
            if (charging && percent != 100) {
                var pal = MicroAnimPalette.For(dark);
                foreach (string style in styles) using (var bmp = RenderVerticalStyle(items, style, icons, dark, 62, 3f)) {
                    Check(ContainsColor(bmp, pal.Charge), "#4106 " + style + " keeps the emerald charging bolt (" + scene + ")");
                    Check(ContainsColor(bmp, percent <= 20 ? pal.Warn : pal.Foreground), "#4106 " + style + " keeps real battery level digits while charging (" + scene + ")");
                }
            }
        }

        // Percentage labels must fit their boxes; GDI+ would otherwise cut digits off on narrow bars.
        var previousObserver = CompactRenderer.LabelObserver;
        try {
            foreach (string style in styles) foreach (bool icons in new[] { true, false }) foreach (bool charging in new[] { false, true }) {
                var labels = new List<DrawnLabel>();
                CompactRenderer.LabelObserver = labels.Add;
                using (var bmp = RenderVerticalStyle(VerticalStyleItems(100, charging), style, icons, true, 48, 1f)) { }
                CompactRenderer.LabelObserver = null;
                Check(labels.Count == 2, "#4106 " + style + " draws one battery label per device");
                using (var probe = new Bitmap(8, 8)) using (var g = Graphics.FromImage(probe)) foreach (var label in labels) {
                    using (var font = new Font(label.Family, label.FontSize, label.Bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel)) {
                        float width = g.MeasureString(label.Text, font, PointF.Empty, StringFormat.GenericTypographic).Width;
                        Check(width <= label.LogicalRect.Width + 0.5f, "#4106 " + style + " label " + label.Text + " fits its box (" + width + " / " + label.LogicalRect.Width + ")");
                    }
                }
            }
        } finally {
            CompactRenderer.LabelObserver = previousObserver;
        }

        // Existing overloads keep rendering the native style.
        var baseItems = VerticalStyleItems(78, false);
        using (var legacy = LayeredSurface.RenderToBitmap(new Size(56, 100), 1f, delegate(Graphics g, SizeF s) { TaskbarOverlayRenderer.Paint(g, s, baseItems, true, ThemePalette.For("graphite", true), true, true); }))
        using (var native = LayeredSurface.RenderToBitmap(new Size(56, 100), 1f, delegate(Graphics g, SizeF s) { TaskbarOverlayRenderer.Paint(g, s, baseItems, true, ThemePalette.For("graphite", true), true, true, null, "card", 100, "tricolor", null, null, "sleep_label", "native"); })) {
            Check(!BitmapsDiffer(legacy, native), "#4106 overloads without a style still render native");
        }

        // Contact sheet for visual review: rows = theme x icons, columns = style x (idle, charging).
        using (var sheet = new Bitmap(1264, 1190, PixelFormat.Format32bppArgb)) using (var sg = Graphics.FromImage(sheet)) {
            sg.Clear(Color.FromArgb(120, 124, 132));
            int y = 8;
            foreach (bool dark in new[] { true, false }) foreach (bool icons in new[] { true, false }) {
                int x = 8, rowHeight = 0;
                foreach (bool charging in new[] { false, true }) foreach (string style in styles) {
                    using (var bmp = RenderVerticalStyle(VerticalStyleItems(charging ? 14 : 78, charging), style, icons, dark, 62, 3f)) {
                        sg.DrawImageUnscaled(bmp, x, y);
                        x += bmp.Width + 4;
                        rowHeight = Math.Max(rowHeight, bmp.Height);
                    }
                }
                y += rowHeight + 8;
            }
            sheet.Save(Path.Combine(output, "taskbar-vertical-styles-4106.png"), ImageFormat.Png);
        }
    }

    static void VerticalStyleReachesOverlayForm4106() {
        var prev = DeviceSettings.Current;
        var frames = new Dictionary<string, Bitmap>();
        try {
            foreach (string style in new[] { "native", "matrix", "ring" }) {
                var pref = new AudioBindings { ThemeStyle = "graphite", Theme = "dark", RememberReadings = false, TaskbarOverlayStyle = style };
                pref.TaskbarOverlay.Enabled = true;
                DeviceSettings.UseTransientConfiguration(pref);
                Bitmap frame = null;
                TaskbarOverlayCommitFunc commit = delegate(IntPtr hwnd, Point loc, Size logical, float scale, byte opacity, Action<Graphics, SizeF> paint, out int err) {
                    if (frame != null) frame.Dispose();
                    frame = LayeredSurface.RenderToBitmap(logical, 1f, paint);
                    err = 0;
                    return true;
                };
                using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 82, TimestampUtc = DateTime.UtcNow } }; }, delegate(int st) { return null; })) {
                    owner.Current = new BatteryReading { Percent = 82, TimestampUtc = DateTime.UtcNow };
                    owner.NativeMousePresent = true;
                    using (var form = new TaskbarBatteryOverlayForm(owner, delegate { return MakeValidLeftBar(); }, commit, new TaskbarOverlayRecoveryPolicy(), delegate(string reason) { })) {
                        form.StartWatching();
                        Application.DoEvents();
                    }
                    owner.ExitThread();
                }
                Check(frame != null, "#4106 overlay commits a vertical frame for " + style);
                frames[style] = frame;
            }
            Check(BitmapsDiffer(frames["native"], frames["matrix"]) && BitmapsDiffer(frames["native"], frames["ring"]) && BitmapsDiffer(frames["matrix"], frames["ring"]),
                "#4106 switching TaskbarOverlayStyle changes the committed vertical taskbar pixels");
        } finally {
            foreach (var frame in frames.Values) if (frame != null) frame.Dispose();
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }

    static void Wp07TaskbarDualColorAndDpiAlignment() {
        // 1. Dual-channel charging semantics: ⚡ 14% -> emerald bolt + warm amber digits; ⚡ 75% -> emerald bolt + neutral white/charcoal
        foreach (bool dark in new[] { true, false }) {
            var pal = MicroAnimPalette.For(dark);
            Color boltLow, textLow, barLow;
            TaskbarOverlayRenderer.ResolveChargingDisplayColors(14, true, true, "tricolor", pal, dark, 20, 15, out boltLow, out textLow, out barLow);
            Check(boltLow.ToArgb() == pal.Charge.ToArgb(), "low-battery charging keeps emerald lightning bolt (" + dark + ")");
            Check(textLow.ToArgb() == pal.Warn.ToArgb() && textLow.ToArgb() != pal.Charge.ToArgb(),
                "low-battery charging (14%) paints warm amber digits instead of full-charge emerald (" + dark + ")");

            Color boltNormal, textNormal, barNormal;
            TaskbarOverlayRenderer.ResolveChargingDisplayColors(78, true, true, "tricolor", pal, dark, 20, 15, out boltNormal, out textNormal, out barNormal);
            Check(boltNormal.ToArgb() == pal.Charge.ToArgb(), "normal charging keeps emerald lightning bolt (" + dark + ")");
            Check(textNormal.ToArgb() == pal.Foreground.ToArgb() && textNormal.ToArgb() != pal.Charge.ToArgb(),
                "normal charging (78%) uses crisp bright-white/charcoal foreground digits (" + dark + ")");
        }

        // 2. Fractional DPI (125% / 150% / 175%) 0.5f physical half-pixel hairline alignment
        var logical = new SizeF(76f, 28f);
        foreach (float scale in new[] { 1.25f, 1.5f, 1.75f }) {
            var aligned = TaskbarOverlayRenderer.AlignHairlineRectForDpi(logical, scale);
            float physX = aligned.X * scale;
            float physY = aligned.Y * scale;
            float physRight = aligned.Right * scale;
            float physBottom = aligned.Bottom * scale;
            Check(Math.Abs(physX - 0.5f) < 0.01f && Math.Abs(physY - 0.5f) < 0.01f,
                "fractional DPI " + scale + " aligns top-left hairline to 0.5px physical pixel center");
            Check(Math.Abs(physRight - (Math.Round(logical.Width * scale) - 0.5f)) < 0.02f
                && Math.Abs(physBottom - (Math.Round(logical.Height * scale) - 0.5f)) < 0.02f,
                "fractional DPI " + scale + " aligns bottom-right hairline to N-0.5px physical pixel center");

            var lowChargeItems = new List<TaskbarOverlayRenderer.Item> {
                new TaskbarOverlayRenderer.Item { Id = "m1", Name = "ATK", Kind = "mouse", Percent = 14, Fresh = true, Charging = true, WarningThreshold = 20, CriticalThreshold = 15 }
            };
            using (var bmp = LayeredSurface.RenderToBitmap(new Size(76, 28), scale, delegate(Graphics g, SizeF sz) {
                TaskbarOverlayRenderer.Paint(g, sz, lowChargeItems, true, ThemePalette.For("ocean", true), true, false, null, "card", 100, "tricolor");
            })) {
                Check(bmp != null && bmp.Width > 76 && bmp.Height > 28, "fractional DPI " + scale + " renders dual-channel low-charging pill cleanly");
            }
        }
    }

    static string SignTestSupporterToken(System.Security.Cryptography.RSACryptoServiceProvider rsa, string tier) {
        string json = "{\"v\":1,\"app\":\"myfinder-device-battery\",\"nick\":\"RC8CTest\",\"badge\":\"star\",\"tier\":\"" + tier + "\",\"issued\":\"2026-12-28\",\"key_id\":\"primary\"}";
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(json);
        byte[] sig = rsa.SignData(payload, System.Security.Cryptography.CryptoConfig.MapNameToOID("SHA256"));
        string p = Convert.ToBase64String(payload).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string s = Convert.ToBase64String(sig).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return SupporterBadgeVerifier.TokenPrefix + p + "." + s;
    }

    static void StudioShellToggleAndTwsVectorBoltRendering() {
        var prevPref = DeviceSettings.Current;
        var prevPub = SupporterBadgeVerifier.PublicKeyOverride;
        var prevHc = VisualDesign.HighContrastOverride;
        var prevLabelObserver = CompactRenderer.LabelObserver;
        try {
            VisualDesign.HighContrastOverride = false;
            // 1. Settings persistence and legacy default
            string path = Path.Combine(output, "taskbar-studio-shell.json");
            File.WriteAllText(path, "{\"SchemaVersion\":1,\"TaskbarOverlay\":{\"Enabled\":true,\"MaxDevices\":3}}");
            var legacy = DeviceSettings.LoadBindings(path);
            Check(legacy.TaskbarOverlay.UseStudioShell && !legacy.TaskbarOverlay.DisableStudioShell,
                "legacy taskbar settings default UseStudioShell=true");
            legacy.TaskbarOverlay.UseStudioShell = false;
            DeviceSettings.SaveBindings(path, legacy);
            var reloaded = DeviceSettings.LoadBindings(path);
            Check(!reloaded.TaskbarOverlay.UseStudioShell && reloaded.TaskbarOverlay.DisableStudioShell,
                "TaskbarOverlay DisableStudioShell survives save/load");

            using (var rsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048)) {
                rsa.PersistKeyInCsp = false;
                SupporterBadgeVerifier.PublicKeyOverride = rsa.ToXmlString(false);
                string token = SignTestSupporterToken(rsa, "coffee");

                var pref = new AudioBindings { Theme = "dark", ThemeStyle = "nordic", RememberReadings = false, SupporterToken = token };
                pref.TaskbarOverlay.Enabled = true;
                pref.TaskbarOverlay.SurfaceMode = "auto_blend";
                pref.TaskbarOverlay.OpacityPercent = 86;
                pref.TaskbarOverlay.UseStudioShell = true;
                DeviceSettings.UseTransientConfiguration(pref);

                var sampleItems = new List<TaskbarOverlayRenderer.Item> {
                    new TaskbarOverlayRenderer.Item { Id = "m1", Name = "ATK", Kind = "mouse", Percent = 80, Fresh = true, Charging = false }
                };
                var backdrop = BackdropColorSampler.FromSolidColor(Color.FromArgb(24, 28, 36));
                var pal = ThemePalette.For("nordic", true);
                using (var shellOn = LayeredSurface.RenderToBitmap(new Size(86, 28), 1f, delegate(Graphics g, SizeF sz) {
                    TaskbarOverlayRenderer.Paint(g, sz, sampleItems, true, pal, true, false, backdrop, "card", 86, "neutral", null, null, "sleep_label", "native", true);
                }))
                using (var shellOff = LayeredSurface.RenderToBitmap(new Size(86, 28), 1f, delegate(Graphics g, SizeF sz) {
                    TaskbarOverlayRenderer.Paint(g, sz, sampleItems, true, pal, true, false, backdrop, "card", 86, "neutral", null, null, "sleep_label", "native", false);
                })) {
                    Check(BitmapsDiffer(shellOn, shellOff), "TaskbarOverlayRenderer.Paint differentiates UseStudioShell true vs false on the card surface");
                }
                using (var autoOn = LayeredSurface.RenderToBitmap(new Size(86, 28), 1f, delegate(Graphics g, SizeF sz) {
                    TaskbarOverlayRenderer.Paint(g, sz, sampleItems, true, pal, true, false, backdrop, "auto_blend", 86, "neutral", null, null, "sleep_label", "native", true);
                }))
                using (var autoOff = LayeredSurface.RenderToBitmap(new Size(86, 28), 1f, delegate(Graphics g, SizeF sz) {
                    TaskbarOverlayRenderer.Paint(g, sz, sampleItems, true, pal, true, false, backdrop, "auto_blend", 86, "neutral", null, null, "sleep_label", "native", false);
                })) {
                    Check(!BitmapsDiffer(autoOn, autoOff), "#4531 TaskbarOverlayRenderer keeps auto_blend translucent regardless of the studio shell toggle");
                }

                var ctrl = new MicroAnimationController();
                ctrl.ResetImmediate(sampleItems, "native", true, "standard", "inline");
                using (var pillOn = LayeredSurface.RenderToBitmap(new Size(90, 28), 1f, delegate(Graphics g, SizeF sz) {
                    ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(0, 0, sz.Width, sz.Height), "native", "neutral", true, backdrop, "card", 86, 0.0, 0f, 0f, null, null, "standard", "inline", "sleep_label", true);
                }))
                using (var pillOff = LayeredSurface.RenderToBitmap(new Size(90, 28), 1f, delegate(Graphics g, SizeF sz) {
                    ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(0, 0, sz.Width, sz.Height), "native", "neutral", true, backdrop, "card", 86, 0.0, 0f, 0f, null, null, "standard", "inline", "sleep_label", false);
                })) {
                    Check(BitmapsDiffer(pillOn, pillOff), "PaintHorizontalTaskbarPill differentiates UseStudioShell true vs false on the card surface");
                }

                // 2. Control Center TaskbarStudioShellToggle persists setting
                using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot(); }, delegate(int s) { return null; },
                    null, null, false, null, null, null, delegate { return false; },
                    null, null, null, null, delegate(AudioBindings s) { DeviceSettings.UseTransientConfiguration(s); }))
                using (var form = new ControlCenterForm(owner, ControlCenterPage.Taskbar, delegate { }, delegate { })) {
                    form.Opacity = 0;
                    form.Show();
                    Application.DoEvents();
                    var found = form.Controls.Find("TaskbarStudioShellToggle", true);
                    Check(found.Length == 1, "Taskbar page exposes TaskbarStudioShellToggle");
                    var toggle = (ControlCenterToggle)found[0];
                    Check(toggle.Checked, "TaskbarStudioShellToggle defaults checked");
                    typeof(ControlCenterToggle).GetMethod("Flip", Private).Invoke(toggle, null);
                    Application.DoEvents();
                    Check(!DeviceSettings.Current.TaskbarOverlay.UseStudioShell && DeviceSettings.Current.TaskbarOverlay.DisableStudioShell,
                        "flipping TaskbarStudioShellToggle persists DisableStudioShell=true");
                    form.Close();
                    owner.ExitThread();
                }
            }

            // 3. TWS stacked charging renders vector bolt instead of Unicode lightning emoji
            var budsCharging = new List<TaskbarOverlayRenderer.Item> {
                new TaskbarOverlayRenderer.Item {
                    Id = "tws1", Name = "Buds", Kind = "earbuds", Percent = 80, Fresh = true, Charging = true,
                    Buds = new WirelessBudsInfo { Left = 80, Right = 75, LeftCharging = true, RightCharging = true }
                }
            };
            var budsIdle = new List<TaskbarOverlayRenderer.Item> {
                new TaskbarOverlayRenderer.Item {
                    Id = "tws1", Name = "Buds", Kind = "earbuds", Percent = 80, Fresh = true, Charging = false,
                    Buds = new WirelessBudsInfo { Left = 80, Right = 75, LeftCharging = false, RightCharging = false }
                }
            };
            var observedLabels = new List<string>();
            CompactRenderer.LabelObserver = delegate(DrawnLabel label) {
                if (label != null && label.Text != null) observedLabels.Add(label.Text);
            };
            var twsBackdrop = BackdropColorSampler.FromSolidColor(Color.FromArgb(24, 28, 36));
            var twsCtrlCharging = new MicroAnimationController();
            twsCtrlCharging.ResetImmediate(budsCharging, "native", true, "standard", "stacked");
            var twsCtrlIdle = new MicroAnimationController();
            twsCtrlIdle.ResetImmediate(budsIdle, "native", true, "standard", "stacked");
            using (var chgBmp = LayeredSurface.RenderToBitmap(new Size(96, 28), 1f, delegate(Graphics g, SizeF sz) {
                twsCtrlCharging.PaintHorizontalTaskbarPill(g, new RectangleF(0, 0, sz.Width, sz.Height), "native", "neutral", true, twsBackdrop, "card", 100, 0.0, 0f, 0f, null, null, "standard", "stacked", "sleep_label", false);
            }))
            using (var idleBmp = LayeredSurface.RenderToBitmap(new Size(96, 28), 1f, delegate(Graphics g, SizeF sz) {
                twsCtrlIdle.PaintHorizontalTaskbarPill(g, new RectangleF(0, 0, sz.Width, sz.Height), "native", "neutral", true, twsBackdrop, "card", 100, 0.0, 0f, 0f, null, null, "standard", "stacked", "sleep_label", false);
            })) {
                bool foundEmoji = false;
                bool sawL80 = false, sawR75 = false;
                for (int i = 0; i < observedLabels.Count; i++) {
                    if (observedLabels[i].IndexOf('\u26A1') >= 0) foundEmoji = true;
                    if (observedLabels[i] == "L80") sawL80 = true;
                    if (observedLabels[i] == "R75") sawR75 = true;
                }
                Check(!foundEmoji, "TWS stacked charging labels contain no Unicode lightning emoji");
                Check(sawL80 && sawR75, "TWS stacked charging labels preserve L80 and R75");
                Check(BitmapsDiffer(chgBmp, idleBmp), "TWS stacked charging renders vector bolt distinct from idle state");
            }
        } finally {
            CompactRenderer.LabelObserver = prevLabelObserver;
            VisualDesign.HighContrastOverride = prevHc;
            SupporterBadgeVerifier.PublicKeyOverride = prevPub;
            DeviceSettings.UseTransientConfiguration(prevPref);
        }
    }

    static void IssueTriageV231Hardening() {
        // 1. Display-off console state parser (#4429)
        bool off;
        Check(DeviceEventsWindow.TryParseConsoleDisplayState(DeviceEventsWindow.GuidConsoleDisplayState, 4, 0, out off) && off,
            "GUID_CONSOLE_DISPLAY_STATE=0 reports display off");
        Check(DeviceEventsWindow.TryParseConsoleDisplayState(DeviceEventsWindow.GuidConsoleDisplayState, 4, 1, out off) && !off,
            "GUID_CONSOLE_DISPLAY_STATE=1 reports display on");
        Check(DeviceEventsWindow.TryParseConsoleDisplayState(DeviceEventsWindow.GuidConsoleDisplayState, 4, 2, out off) && !off,
            "GUID_CONSOLE_DISPLAY_STATE=2 (dimmed) reports display on");
        Check(!DeviceEventsWindow.TryParseConsoleDisplayState(Guid.NewGuid(), 4, 0, out off),
            "unrelated power setting GUID is ignored");
        Check(!DeviceEventsWindow.TryParseConsoleDisplayState(DeviceEventsWindow.GuidConsoleDisplayState, 0, 0, out off),
            "zero-length console display state payload is ignored");

        // 2. TrayContext display-off gate + HideOverlayWindow keeps startupVerifyTimer alive (#4450)
        var prevPref = DeviceSettings.Current.Clone();
        try {
            var pref = new AudioBindings { RememberReadings = false };
            pref.TaskbarOverlay.Enabled = true;
            DeviceSettings.UseTransientConfiguration(pref);

            var hiddenSnap = MakeValidBottomBar();
            hiddenSnap.TaskbarVisible = false;
            var commitFunc = new TaskbarOverlayCommitFunc(delegate(IntPtr hwnd, Point loc, Size logical, float scale, byte opacity, Action<Graphics, SizeF> paint, out int err) {
                err = 0;
                return true;
            });

            using (var owner = new TrayContext(false, delegate(bool b) { return new MouseSnapshot(); }, delegate(int s) { return null; })) {
                owner.HandleDisplayOffChanged(true);
                Check(owner.DisplayOffForTest, "HandleDisplayOffChanged(true) engages display-off gate");
                var canStart = (bool)typeof(TrayContext).GetMethod("ActivityCanStart", Private).Invoke(owner, new object[] { true });
                Check(!canStart, "ActivityCanStart returns false while display is off");
                owner.HandleDisplayOffChanged(false);
                Check(!owner.DisplayOffForTest, "HandleDisplayOffChanged(false) clears display-off gate");

                using (var form = new TaskbarBatteryOverlayForm(owner, delegate { return hiddenSnap; }, commitFunc, new TaskbarOverlayRecoveryPolicy(), null)) {
                    var startupTimer = (System.Windows.Forms.Timer)form.GetType().GetField("startupVerifyTimer", Private).GetValue(form);
                    startupTimer.Interval = 5000;
                    startupTimer.Start();
                    form.StartWatching();
                    Check(!form.OverlayVisible && startupTimer.Enabled,
                        "#4450: transient !CanDisplay hide does not cancel startupVerifyTimer");
                    startupTimer.Stop();
                }

                // 3. FeedbackReport carries sanitized taskbar overlay diagnostic when supplied
                var report = new FeedbackReport("2.3.1", "10.0.26300", new WirelessDevice[0], new SuppressedDevice[0], new UnadaptedDevice[0], new ReaderHealth[0], new[] { "SECRET_TOKEN" }, DevicePackManager.NotUsedDiagnostic, null, "已启用 | 状态=zorder_occluded | 可见=否 | SECRET_TOKEN | C:\\Users\\alice\\app");
                string text = report.FullText;
                Check(text.Contains("任务栏浮层：") && text.Contains("zorder_occluded") && !text.Contains("SECRET_TOKEN") && !text.Contains(@"C:\Users\alice"),
                    "#4450: FeedbackReport includes sanitized taskbar overlay diagnostic");
                owner.ExitThread();
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prevPref);
        }
    }

    static bool HasCjk(string text) {
        if (String.IsNullOrEmpty(text)) return false;
        foreach (char c in text) if ((c >= '\u3400' && c <= '\u4dbf') || (c >= '\u4e00' && c <= '\u9fff')) return true;
        return false;
    }

    static void EnglishLocalizationNoCjkLeak() {
        try {
            Localization.SetLanguage("en-US");
            Size sz = new Size(180, 28);
            var bottom = MakeValidBottomBar();
            Check(!HasCjk(TaskbarOverlayEvaluator.Evaluate(bottom, sz, 0).StatusMessage), "en-US ready bottom status has no CJK");
            Check(!HasCjk(TaskbarOverlayEvaluator.Evaluate(MakeValidTopBar(), sz, 0).StatusMessage), "en-US ready top status has no CJK");
            Check(!HasCjk(TaskbarOverlayEvaluator.Evaluate(MakeValidLeftBar(), new Size(56, 100), 0).StatusMessage), "en-US ready left status has no CJK");
            Check(!HasCjk(TaskbarOverlayEvaluator.Evaluate(MakeValidRightBar(), new Size(56, 100), 0).StatusMessage), "en-US ready right status has no CJK");

            var missing = MakeValidBottomBar(); missing.HasTaskbarWindow = false;
            Check(!HasCjk(TaskbarOverlayEvaluator.Evaluate(missing, sz, 0).StatusMessage), "en-US missing taskbar status has no CJK");
            var autoHide = MakeValidBottomBar(); autoHide.AutoHideEnabled = true;
            Check(!HasCjk(TaskbarOverlayEvaluator.Evaluate(autoHide, sz, 0).StatusMessage), "en-US auto-hide status has no CJK");
            var full = MakeValidBottomBar(); full.TaskbarCoveredByFullscreen = true;
            Check(!HasCjk(TaskbarOverlayEvaluator.Evaluate(full, sz, 0).StatusMessage), "en-US fullscreen status has no CJK");
            var crowded = MakeValidBottomBar(); crowded.TrayNotifyRect = new Rectangle(720, 1032, 1200, 48);
            var items = new List<TaskbarOverlayRenderer.Item> { new TaskbarOverlayRenderer.Item { Id = "m1", Kind = "mouse", Percent = 80, Fresh = true } };
            List<TaskbarOverlayRenderer.Item> fitted; Size ls, ps; string elm, es; TaskbarCrowdTier tier;
            var crowdRes = TaskbarOverlayEvaluator.EvaluateWithCrowdFallback(crowded, items, true, false, 48f, 1f, 0, "standard", "native", true, TaskbarCrowdTier.Normal, out fitted, out ls, out ps, out elm, out es, out tier);
            Check(!HasCjk(crowdRes.StatusMessage), "en-US crowded fallback status has no CJK");

            using (var ctrl = new TaskbarBatteryOverlayController(null, delegate { return MakeValidBottomBar(); })) {
                Check(!HasCjk(ctrl.StatusMessage) && !HasCjk(ctrl.ShortStatusLabel) && !HasCjk(ctrl.DiagnosticText),
                    "en-US disabled controller StatusMessage, ShortStatusLabel, and DiagnosticText have no CJK");
            }

            var wd = new SkinPluginWatchdog();
            DateTime t0 = new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc);
            wd.ManualReset(); Check(!HasCjk(wd.Status), "en-US watchdog reset status has no CJK");
            wd.NoteLaunch(t0, 10.0); Check(!HasCjk(wd.Status), "en-US watchdog starting status has no CJK");
            wd.Observe(t0.AddSeconds(1), true, null); Check(!HasCjk(wd.Status), "en-US watchdog running status has no CJK");
            wd.Observe(t0.AddSeconds(2), false, null); Check(!HasCjk(wd.Status), "en-US watchdog backoff status has no CJK");
            wd.Observe(t0.AddSeconds(6), false, null); Check(!HasCjk(wd.Status), "en-US watchdog restarting status has no CJK");
            wd.Stop("user_exit"); Check(!HasCjk(wd.Status), "en-US watchdog user_exit status has no CJK");
            wd.Stop("host_exit"); Check(!HasCjk(wd.Status), "en-US watchdog host_exit status has no CJK");
        } finally {
            Localization.SetLanguage("zh-CN");
        }
    }

    static void TransparentHitBacking4685() {
        var items = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Name = "Mouse", Kind = "mouse", Percent = 90, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "k1", Name = "Keyboard", Kind = "keyboard", Percent = 80, Fresh = true }
        };
        var sample = BackdropColorSampler.FromSolidColor(Color.FromArgb(24, 26, 30), false, true, true);
        var pal = ThemePalette.For("nordic", true);

        // MicroAnimationController horizontal pill in transparent mode (with outer margin to check no bleed)
        var ctrl = new MicroAnimationController();
        ctrl.ResetImmediate(items, "ring", true, "standard");
        Size hSz = new Size(180, 32);
        using (var bmp = LayeredSurface.RenderToBitmap(new Size(hSz.Width + 8, hSz.Height + 8), 1f, delegate(Graphics g, SizeF sz) {
            ctrl.PaintHorizontalTaskbarPill(g, new RectangleF(4f, 4f, hSz.Width, hSz.Height), "ring", "tricolor", true, sample, "transparent", 0, 0.0, 0f, 0f);
        })) {
            Color hitCorner = bmp.GetPixel(14, 14);
            Color hitCenter = bmp.GetPixel(4 + hSz.Width / 2, 4 + hSz.Height / 2);
            Check(hitCorner.A >= 1, "#4685 horizontal transparent pill empty interior has alpha >= 1 (got " + hitCorner.A + ")");
            Check(hitCenter.A >= 1, "#4685 horizontal transparent pill center gap has alpha >= 1 (got " + hitCenter.A + ")");
            Check(bmp.GetPixel(0, 0).A == 0 && bmp.GetPixel(bmp.Width - 1, bmp.Height - 1).A == 0,
                "#4685 transparent hit backing never bleeds outside pill bounds");
        }

        // TaskbarOverlayRenderer.Paint horizontal & vertical transparent modes
        foreach (bool vertical in new[] { false, true }) {
            Size sz = vertical ? new Size(48, 100) : new Size(160, 32);
            using (var bmp = LayeredSurface.RenderToBitmap(sz, 1f, delegate(Graphics g, SizeF s) {
                TaskbarOverlayRenderer.Paint(g, s, items, true, pal, true, vertical, sample, "transparent", 0, "tricolor", null, null, "sleep_label", "native", false);
            })) {
                Color interior = vertical ? bmp.GetPixel(6, 50) : bmp.GetPixel(sz.Width / 2, 6);
                Check(interior.A >= 1, "#4685 TaskbarOverlayRenderer.Paint transparent (vertical=" + vertical + ") interior alpha >= 1 (got " + interior.A + ")");
                Color edgeBg = bmp.GetPixel(0, 0);
                Check(edgeBg.A == 0, "#4685 TaskbarOverlayRenderer.Paint leaves outer corner transparent");
            }
        }
    }

    static void PumpUntil(Func<bool> condition, int timeoutMs) {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs) {
            Application.DoEvents();
            if (condition()) return;
            System.Threading.Thread.Sleep(15);
        }
        Application.DoEvents();
    }

    static void InPlaceFullscreenLocationChangeRegression4930() {
        Rectangle primary = new Rectangle(0, 0, 1920, 1080);
        Check(DesktopDisplayWatch.RectCoversMonitor(primary, primary), "#4930 exact monitor bounds cover monitor");
        Check(DesktopDisplayWatch.RectCoversMonitor(new Rectangle(4, 4, 1912, 1072), primary), "#4930 +4px tolerance covers monitor");
        Check(!DesktopDisplayWatch.RectCoversMonitor(new Rectangle(0, 0, 1920, 1032), primary), "#4930 maximized window leaving taskbar does not cover monitor");
        Check(!DesktopDisplayWatch.RectCoversMonitor(new Rectangle(1920, 0, 1920, 1080), primary), "#4930 secondary monitor window does not cover primary monitor");

        IntPtr taskbarHwnd = new IntPtr(0x1001);
        IntPtr playerHwnd = new IntPtr(0x2002);
        IntPtr popupHwnd = new IntPtr(0x2003);
        IntPtr otherHwnd = new IntPtr(0x3003);
        bool invButtons;

        Check(DesktopDisplayWatch.ShouldLocationChangeRefreshOverlay(taskbarHwnd, taskbarHwnd, playerHwnd, playerHwnd, out invButtons) && invButtons,
            "#4930 taskbar location change refreshes and invalidates button cache");
        Check(DesktopDisplayWatch.ShouldLocationChangeRefreshOverlay(playerHwnd, taskbarHwnd, playerHwnd, playerHwnd, out invButtons) && !invButtons,
            "#4930 foreground window location change refreshes without invalidating taskbar buttons");
        Check(DesktopDisplayWatch.ShouldLocationChangeRefreshOverlay(playerHwnd, taskbarHwnd, popupHwnd, playerHwnd, out invButtons) && !invButtons,
            "#4930 root owner location change refreshes when owned popup holds focus");
        Check(!DesktopDisplayWatch.ShouldLocationChangeRefreshOverlay(otherHwnd, taskbarHwnd, playerHwnd, playerHwnd, out invButtons) && !invButtons,
            "#4930 unrelated background window location change is ignored");
        Check(!DesktopDisplayWatch.ShouldLocationChangeRefreshOverlay(IntPtr.Zero, taskbarHwnd, playerHwnd, playerHwnd, out invButtons) && !invButtons,
            "#4930 zero HWND is ignored");

        var origPref = DeviceSettings.Current.Clone();
        string settingsPath = Path.Combine(output, "taskbar-4930-settings.json");
        try {
            var pref = DeviceSettings.Current.Clone();
            pref.TaskbarOverlay.Enabled = true;
            pref.TaskbarOverlay.ShowIcons = true;
            DeviceSettings.UseTransientConfiguration(pref);

            DisplayObstruction currentObs = DisplayObstruction.None;
            var snapFactory = new Func<TaskbarEnvironmentSnapshot>(delegate {
                var snap = MakeValidBottomBar();
                snap.TaskbarHwnd = taskbarHwnd;
                snap.Obstruction = currentObs;
                return snap;
            });
            var commitFunc = new TaskbarOverlayCommitFunc(delegate(IntPtr hwnd, Point loc, Size logical, float scale, byte opacity, Action<Graphics, SizeF> paint, out int err) {
                err = 0;
                return true;
            });

            using (var owner = new TrayContext(
                false,
                delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 77, TimestampUtc = DateTime.UtcNow } }; },
                delegate(int s) { return null; },
                null, null, false, null, null, null, delegate { return false; },
                null, null, null, null,
                delegate(AudioBindings s) { DeviceSettings.SaveBindings(settingsPath, s); DeviceSettings.UseTransientConfiguration(s); })) {
                ((System.Windows.Forms.Timer)Field(owner, "refresh")).Stop();
                owner.Current = new BatteryReading { Percent = 77, TimestampUtc = DateTime.UtcNow };
                owner.NativeMousePresent = true;

                using (var form = new TaskbarBatteryOverlayForm(owner, snapFactory, commitFunc, new TaskbarOverlayRecoveryPolicy(), null)) {
                    form.StartWatching();
                    Application.DoEvents();
                    Check(form.OverlayVisible && !form.IsWatchTimerRunningForTest && !form.IsEventRefreshTimerRunningForTest,
                        "#4930 idle overlay stays timer-stopped (0% idle CPU)");

                    form.HandleLocationChangeForTest(otherHwnd, playerHwnd, playerHwnd);
                    Check(!form.IsEventRefreshTimerRunningForTest && !form.IsWatchTimerRunningForTest,
                        "#4930 unrelated window location change does not wake refresh timer");

                    currentObs = DisplayObstruction.Fullscreen;
                    form.HandleLocationChangeForTest(playerHwnd, playerHwnd, playerHwnd);
                    Check(form.IsEventRefreshTimerRunningForTest,
                        "#4930 foreground in-place fullscreen resize wakes coalesced eventRefreshTimer");
                    PumpUntil(delegate { return !form.OverlayVisible && form.LastPlacement != null && form.LastPlacement.StatusCode == "fullscreen_hidden"; }, 800);
                    Check(!form.OverlayVisible && form.LastPlacement.StatusCode == "fullscreen_hidden",
                        "#4930 overlay hides automatically on in-place fullscreen");

                    currentObs = DisplayObstruction.None;
                    form.HandleLocationChangeForTest(playerHwnd, popupHwnd, playerHwnd);
                    Check(form.IsFullscreenSettleTimerRunningForTest,
                        "#4930 root-owner resize while fullscreen_hidden schedules fullscreen settle check");
                    PumpUntil(delegate { return form.OverlayVisible && form.LastPlacement != null && form.LastPlacement.StatusCode == "ready"; }, 1000);
                    Check(form.OverlayVisible && form.LastPlacement.StatusCode == "ready",
                        "#4930 overlay restores automatically after exiting in-place fullscreen via root owner");

                    currentObs = DisplayObstruction.Fullscreen;
                    form.HandleLocationChangeForTest(playerHwnd, popupHwnd, playerHwnd);
                    Check(form.IsEventRefreshTimerRunningForTest,
                        "#4930 root-owner fullscreen resize while owned popup is focused wakes eventRefreshTimer");
                    PumpUntil(delegate { return !form.OverlayVisible && form.LastPlacement != null && form.LastPlacement.StatusCode == "fullscreen_hidden"; }, 800);
                    Check(!form.OverlayVisible && form.LastPlacement.StatusCode == "fullscreen_hidden",
                        "#4930 overlay hides via owned popup root-owner resize");

                    currentObs = DisplayObstruction.None;
                    form.HandleLocationChangeForTest(playerHwnd, playerHwnd, playerHwnd);
                    Check(form.IsFullscreenSettleTimerRunningForTest,
                        "#4930 foreground resize exit schedules fullscreen settle check");
                    PumpUntil(delegate { return form.OverlayVisible && form.LastPlacement != null && form.LastPlacement.StatusCode == "ready"; }, 1000);
                    Check(form.OverlayVisible && form.LastPlacement.StatusCode == "ready",
                        "#4930 overlay restores cleanly after direct foreground exit");
                }
                owner.ExitThread();
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
        }
    }
}
