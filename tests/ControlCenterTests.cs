using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class ControlCenterTests {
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

    static void SetField(object target, string name, object value) {
        target.GetType().GetField(name, Private).SetValue(target, value);
    }

    static AudioReading SampleAudio() {
        return new AudioReading {
            TimestampUtc = DateTime.UtcNow,
            SpeakerAvailable = true,
            SpeakerId = "speaker",
            SpeakerName = "桌面扬声器",
            HeadsetAvailable = true,
            HeadsetId = "headset",
            HeadsetName = "有线耳机",
            MicrophoneAvailable = true,
            MicrophoneId = "mic",
            MicrophoneMuted = false,
            ActiveOutput = "speaker",
            VolumeEndpointId = "speaker",
            OutputVolumePercent = 62,
            Devices = new[] { new AudioDeviceChoice { Id = "headset", Name = "有线耳机", Flow = 0, FormFactor = 3 } }
        };
    }

    static DpiConfig SampleDpi() {
        var dpi = new DpiConfig { DeviceKey = MouseBattery.DeviceKey("cc-fixture"), TimestampUtc = DateTime.UtcNow, ActiveStage = 2 };
        foreach (int v in new[] { 400, 800, 1600, 3200 }) dpi.Stages.Add(new DpiStage { XDpi = v, YDpi = v });
        return dpi;
    }

    sealed class Fixture : IDisposable {
        internal readonly TrayContext Owner;
        internal int Saves;
        internal string SettingsFile;

        internal Fixture(string style = "graphite", string theme = "dark") {
            SettingsFile = Path.Combine(output, "cc-settings-" + Guid.NewGuid().ToString("N") + ".json");
            var pref = new AudioBindings { ThemeStyle = style, Theme = theme, PanelLayout = "ring", ReducedMotion = true, RememberReadings = false };
            DeviceSettings.UseTransientConfiguration(pref);
            Owner = new TrayContext(false,
                delegate(bool battery) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 100, TimestampUtc = DateTime.UtcNow }, Dpi = SampleDpi() }; },
                delegate(int stage) { return SampleDpi(); },
                null, SampleAudio, false, null, null, null,
                delegate { return false; },
                null, null, null, null,
                delegate(AudioBindings settings) {
                    Saves++;
                    DeviceSettings.SaveBindings(SettingsFile, settings);
                    DeviceSettings.UseTransientConfiguration(settings);
                });
            DateTime until = DateTime.UtcNow.AddSeconds(5);
            while ((Owner.IsRefreshing || Owner.IsAudioBusy || Owner.Audio == null) && DateTime.UtcNow < until) {
                Application.DoEvents();
                Thread.Sleep(2);
            }
            ((System.Windows.Forms.Timer)Field(Owner, "refresh")).Stop();
            Owner.Current = new BatteryReading { Percent = 100, TimestampUtc = DateTime.UtcNow };
            Owner.Dpi = SampleDpi();
            Owner.Audio = SampleAudio();
            Owner.NativeMousePresent = true;
            Owner.GenericReady = true;
            Owner.WirelessDevices = new[] {
                new WirelessDevice {
                    Id = "dev-headset", Name = "ROG Delta II", Kind = "headset", Transport = "2.4 GHz 接收器",
                    Percent = 39, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current",
                    ConfirmedAtUtc = DateTime.UtcNow.ToString("o"), VerificationLevel = "C"
                },
                new WirelessDevice {
                    Id = "dev-kb", Name = "VGN Neon75 Air", Kind = "keyboard", Transport = "2.4 GHz 接收器",
                    Percent = 12, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current",
                    ConfirmedAtUtc = DateTime.UtcNow.ToString("o"), VerificationLevel = "C", FamilyProbe = true, CanDisable = true
                },
                new WirelessDevice {
                    Id = "dev-sleep", Name = "Sleeping Mouse", Kind = "mouse", Transport = "2.4 GHz",
                    Percent = null, Fresh = false, Online = true, ConnectionState = "connected", MeasurementState = "unavailable"
                }
            };
            SetField(Owner, "unadaptedDevices", new[] {
                new UnadaptedDevice { VendorId = 0x0B05, ProductId = 0x1B7E, Product = "ROG FALCHION ACE 75 HE" }
            });
        }

        public void Dispose() {
            Owner.ExitThread();
            Owner.Dispose();
        }
    }

    static void SingleInstanceAndLifecycle() {
        using (var f = new Fixture()) {
            Check(!f.Owner.ControlCenterOpen, "control center starts closed");
            f.Owner.ShowControlCenter(ControlCenterPage.Devices);
            Application.DoEvents();
            Check(f.Owner.ControlCenterOpen, "control center opens");
            var first = f.Owner.ActiveControlCenter;
            Check(first != null && !first.IsDisposed, "active form reference valid");
            Check(first.Icon != null && first.ShowIcon, "control center assigns a crisp top-left window icon");
            f.Owner.ShowControlCenter(ControlCenterPage.Appearance);
            Application.DoEvents();
            Check(ReferenceEquals(first, f.Owner.ActiveControlCenter), "repeated Show reuses single instance");
            Check(first.CurrentPage == ControlCenterPage.Appearance, "repeated Show switches target page");

            first.Close();
            Application.DoEvents();
            Check(!f.Owner.ControlCenterOpen && f.Owner.ActiveControlCenter == null, "closing releases singleton reference");
            Check(first.IsDisposed, "closing disposes form completely");

            // Updating data/theme while closed must never throw or resurrect the form.
            f.Owner.ConfigurationChanged(false);
            Check(!f.Owner.ControlCenterOpen, "updates while closed keep control center closed");

            // Reopening creates a fresh healthy instance.
            f.Owner.ShowControlCenter(ControlCenterPage.Settings);
            Application.DoEvents();
            Check(f.Owner.ControlCenterOpen && f.Owner.ActiveControlCenter != null && !ReferenceEquals(first, f.Owner.ActiveControlCenter), "reopening creates fresh form");
            Check(f.Owner.ActiveControlCenter.CurrentPage == ControlCenterPage.Settings, "reopened form lands on requested page");
            f.Owner.ActiveControlCenter.Close();
            Application.DoEvents();
        }
    }

    static void DeviceCapabilityGrouping() {
        using (var f = new Fixture()) {
            f.Owner.ShowControlCenter(ControlCenterPage.Devices);
            Application.DoEvents();
            var form = f.Owner.ActiveControlCenter;
            var items = form.BuildDeviceItems();
            var sleep = items.Find(delegate(ControlCenterDeviceItem it) { return it.Key == "dev-sleep"; });
            Check(sleep != null && sleep.Capability == DeviceBatteryCapability.Supported, "sleeping/unavailable battery device stays Supported, never misclassified as no-battery placeholder");
            var unadapted = items.Find(delegate(ControlCenterDeviceItem it) { return it.Unadapted != null; });
            Check(unadapted != null && unadapted.Capability == DeviceBatteryCapability.NoBatteryPlaceholder, "unadapted USB device is placed in NoBatteryPlaceholder group");
            var familyKb = items.Find(delegate(ControlCenterDeviceItem it) { return it.Key == "dev-kb"; });
            Check(familyKb != null && familyKb.CanStopFamily && familyKb.VerificationText.Contains("自动识别"), "family probe device exposes stop-reading and experimental badge");

            // #1141: Audio-only wired headset card (native:audio) is hideable in Control Center without affecting wireless devices
            var audioItem = items.Find(delegate(ControlCenterDeviceItem it) { return it.Key == "native:audio"; });
            Check(audioItem != null && audioItem.IsAudioOnly && audioItem.CanHide && !audioItem.CanPinTray && !audioItem.Hidden, "wired audio-only card exposes CanHide=true in Control Center");
            Check(!unadapted.CanHide, "unadapted USB placeholder never exposes CanHide");
            var hidePref = DeviceSettings.Current;
            DeviceSettings.SetDeviceHidden(hidePref, "native:audio", true);
            f.Owner.SavePreferences(hidePref);
            f.Owner.ConfigurationChanged(false);
            var mainVisible = WirelessLayout.Build(f.Owner, 0, 1000, false).All;
            Check(!mainVisible.Exists(delegate(WirelessCard c) { return c.Id == "native:audio"; }), "hiding native:audio removes wired headset card from main popup panel");
            Check(mainVisible.Exists(delegate(WirelessCard c) { return c.Id == "native:mouse"; }) && mainVisible.Exists(delegate(WirelessCard c) { return c.Id == "dev-headset"; }), "hiding native:audio never removes wireless battery devices");
            var tbItems = TaskbarOverlayRenderer.CollectItems(f.Owner, 3);
            Check(tbItems.Count == 3 && !tbItems.Exists(delegate(TaskbarOverlayRenderer.Item t) { return t.Id == "native:audio"; }), "taskbar overlay keeps wireless battery devices unaffected when native:audio is hidden");
            var itemsAfterHide = form.BuildDeviceItems();
            var hiddenAudio = itemsAfterHide.Find(delegate(ControlCenterDeviceItem it) { return it.Key == "native:audio"; });
            Check(hiddenAudio != null && hiddenAudio.Hidden && hiddenAudio.CanHide && hiddenAudio.NoBatteryReason == "已隐藏", "hidden native:audio remains reachable in Control Center to restore");
            hidePref = DeviceSettings.Current;
            DeviceSettings.SetDeviceHidden(hidePref, "native:audio", false);
            f.Owner.SavePreferences(hidePref);
            f.Owner.ConfigurationChanged(false);

            // Switching active output between speaker and headset updates Control Center native:audio card and symbol
            Check(ControlCenterTokens.SymbolForKind("speaker") == "speaker", "Control Center maps speaker kind to speaker symbol");
            f.Owner.Audio.ActiveOutput = "speaker";
            f.Owner.Audio.ConsoleOutputId = f.Owner.Audio.SpeakerId;
            form.RefreshData();
            Application.DoEvents();
            var speakerAudioItem = form.BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it) { return it.Key == "native:audio"; });
            Check(speakerAudioItem != null && speakerAudioItem.Name == "扬声器" && speakerAudioItem.Kind == "speaker" && speakerAudioItem.StateText == (f.Owner.Audio.SpeakerName ?? "扬声器端点"), "switching output to speaker updates Control Center audio card title, icon kind and endpoint text");
            f.Owner.Audio.ActiveOutput = "headset";
            f.Owner.Audio.ConsoleOutputId = f.Owner.Audio.HeadsetId;
            form.RefreshData();
            Application.DoEvents();
            var headsetAudioItem = form.BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it) { return it.Key == "native:audio"; });
            Check(headsetAudioItem != null && headsetAudioItem.Name == "耳机" && headsetAudioItem.Kind == "headset", "switching output back to headset restores Control Center audio card title and icon kind");

            // Switching native mouse DPI stage updates Control Center signature and displayed active stage
            f.Owner.Dpi.ActiveStage = 1;
            form.RefreshData();
            Application.DoEvents();
            var updatedItems = form.BuildDeviceItems();
            var mouseAfter = updatedItems.Find(delegate(ControlCenterDeviceItem it) { return it.IsNativeMouse; });
            Check(mouseAfter != null && mouseAfter.ActiveDpiIndex == 1 && mouseAfter.CurrentDpi == 800, "DPI stage change triggers live Control Center refresh");

            // Disabling DPI control toggle hides Control Center DPI stages and blocks native DPI writes
            var dpiOffPref = DeviceSettings.Current;
            dpiOffPref.DpiControlEnabled = false;
            f.Owner.SavePreferences(dpiOffPref);
            f.Owner.ConfigurationChanged(false);
            form.RefreshData();
            Application.DoEvents();
            var mouseNoDpi = form.BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it) { return it.IsNativeMouse; });
            Check(mouseNoDpi != null && mouseNoDpi.DpiStages == null && !mouseNoDpi.HasWritableDpi && !f.Owner.CanSetNativeDpi, "disabling DpiControlEnabled hides Control Center DPI stages and blocks native DPI writes");
            dpiOffPref = DeviceSettings.Current;
            dpiOffPref.DpiControlEnabled = true;
            f.Owner.SavePreferences(dpiOffPref);
            f.Owner.ConfigurationChanged(false);
            form.RefreshData();
            Application.DoEvents();
            var mouseRestored = form.BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it) { return it.IsNativeMouse; });
            Check(mouseRestored != null && mouseRestored.DpiStages != null && mouseRestored.DpiStages.Length > 0, "re-enabling DpiControlEnabled restores Control Center DPI stages");

            form.Close();
            Application.DoEvents();
        }
    }

    static void AllPagesAndBoundsClamp() {
        var area = new Rectangle(0, 0, 1280, 720);
        var clamped = ControlCenterForm.ClampToWorkArea(new Rectangle(2000, 1500, 1000, 660), area, new Size(820, 560));
        Check(area.Contains(clamped) && clamped.Width == 1000 && clamped.Height == 660, "off-screen bounds clamp inside work area");
        var smallArea = new Rectangle(0, 0, 800, 500);
        var smallClamped = ControlCenterForm.ClampToWorkArea(new Rectangle(-50, -50, 1000, 660), smallArea, new Size(820, 560));
        Check(smallArea.Contains(smallClamped) && smallClamped.Width == 800 && smallClamped.Height == 500, "small screen bounds never overflow work area");
        var lowResMin = ControlCenterForm.ResolveMinimumSize(new Rectangle(0, 0, 1092, 560));
        Check(lowResMin.Width <= 860 && lowResMin.Height <= 536 && lowResMin.Width <= 1092 - 24 && lowResMin.Height <= 560 - 24,
            "ResolveMinimumSize adapts below 580px on low-resolution 1366x768@125% work areas");
        var normalMin = ControlCenterForm.ResolveMinimumSize(new Rectangle(0, 0, 1920, 1040));
        Check(normalMin.Width == 860 && normalMin.Height == 580, "ResolveMinimumSize keeps 860x580 default on standard displays");

        // Bounds persistence round-trip
        string boundsPath = Path.Combine(output, "cc-bounds.json");
        var pref = new AudioBindings { ControlCenterBounds = new WindowBoundsState { X = 120, Y = 80, Width = 1040, Height = 680, HasPosition = true } };
        DeviceSettings.SaveBindings(boundsPath, pref);
        var loaded = DeviceSettings.LoadBindings(boundsPath);
        Check(loaded.ControlCenterBounds != null && loaded.ControlCenterBounds.HasPosition && loaded.ControlCenterBounds.Width == 1040 && loaded.ControlCenterBounds.Height == 680 && loaded.ControlCenterBounds.X == 120, "ControlCenterBounds round-trips cleanly");

        using (var f = new Fixture("graphite", "dark")) {
            f.Owner.ShowControlCenter(ControlCenterPage.Devices);
            Application.DoEvents();
            var form = f.Owner.ActiveControlCenter;
            foreach (ControlCenterPage page in Enum.GetValues(typeof(ControlCenterPage))) {
                form.SelectPage(page);
                Application.DoEvents();
                Check(form.CurrentPage == page, "page switches cleanly to " + page);
            }
            form.SelectPage(ControlCenterPage.Settings);
            Application.DoEvents();
            var installRow = form.Controls.Find("InstallLocationSettingRow", true);
            var openDirBtn = form.Controls.Find("OpenInstallDirectoryButton", true);
            Check(installRow.Length == 1 && openDirBtn.Length == 1, "settings page displays install location row and open directory button");

            foreach (string iconStyle in new[] { "badge", "minimal", "device_number", "device", "number" }) {
                var pStyle = DeviceSettings.Current;
                pStyle.TrayIconStyle = iconStyle;
                f.Owner.SavePreferences(pStyle);
                form.SelectPage(ControlCenterPage.Placement);
                Application.DoEvents();
                Check(DeviceSettings.Current.TrayIconStyle == iconStyle, "placement page renders cleanly with tray icon style " + iconStyle);
            }

            // #1112: per-group icon style rows render cleanly on Placement page when extra tray groups exist.
            var pGroups = DeviceSettings.Current;
            var extraGroup = TrayConfiguration.Add(pGroups);
            extraGroup.Name = "耳机组";
            extraGroup.IconStyle = "device_number";
            f.Owner.SavePreferences(pGroups);
            form.SelectPage(ControlCenterPage.Placement);
            Application.DoEvents();
            Check(DeviceSettings.Current.TrayGroups.Count == 1 && DeviceSettings.Current.TrayGroups[0].IconStyle == "device_number", "placement page renders per-group style rows cleanly");
            using (var bmp = new Bitmap(form.Width, form.Height)) {
                form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                Check(bmp.Width >= 820 && bmp.Height >= 560, "placement page with per-group style rows draws cleanly");
            }
            form.Close();
            Application.DoEvents();
        }
    }

    static void HighContrastRendering() {
        VisualDesign.HighContrastOverride = true;
        try {
            using (var f = new Fixture("graphite", "dark")) {
                f.Owner.ShowControlCenter(ControlCenterPage.Appearance);
                var form = f.Owner.ActiveControlCenter;
                Application.DoEvents();
                Check(form.BackColor == SystemColors.Window, "high contrast uses system window background");
                using (var bmp = new Bitmap(form.Width, form.Height)) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    Check(bmp.Width >= 820 && bmp.Height >= 560, "high contrast form renders cleanly");
                }
                form.Close();
                Application.DoEvents();
            }
        } finally {
            VisualDesign.HighContrastOverride = false;
        }
    }

    static void MenuParityControlsAndActions() {
        using (var f = new Fixture("graphite", "dark")) {
            f.Owner.ShowControlCenter(ControlCenterPage.Diagnostics);
            Application.DoEvents();
            var form = f.Owner.ActiveControlCenter;
            var noticeLbl = (Label)Field(form, "noticeLabel");

            // 1. Diagnostics page: Export Adaptation Evidence + Runtime Environment & License rows
            var exportRow = form.Controls.Find("ExportAdaptationEvidenceRow", true);
            var exportBtnArr = form.Controls.Find("ExportAdaptationEvidenceButton", true);
            var envRow = form.Controls.Find("DiagnosticsEnvRow", true);
            var licRow = form.Controls.Find("DiagnosticsLicenseRow", true);
            var srcBtn = form.Controls.Find("DiagnosticsSourceButton", true);
            Check(exportRow.Length == 1 && exportBtnArr.Length == 1, "Diagnostics page exposes Export Adaptation Evidence row and button");
            Check(envRow.Length == 1 && licRow.Length == 1 && srcBtn.Length == 1, "Diagnostics page exposes runtime environment and AGPL license/source rows");

            // Reject invalid target inside DataDirectory safely without leaving busy flag stuck
            form.ChooseAdaptationExportPath = delegate { return Path.Combine(DeviceSettings.DataDirectory, "blocked.txt"); };
            var exportBtn = (ControlCenterButton)exportBtnArr[0];
            exportBtn.GetType().GetMethod("OnClick", Private).Invoke(exportBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            Check(!f.Owner.IsAdaptationExportBusy, "rejected adaptation export path never leaves busy lock stuck");
            Check(noticeLbl.Text.Contains("目录之外") || noticeLbl.Text.Contains("导出工具不可用"), "adaptation export surfaces clear validation or missing-tool notice: " + noticeLbl.Text);

            // 2. Settings page: Software update status + manual check button + Audio button bindings card
            form.SelectPage(ControlCenterPage.Settings);
            Application.DoEvents();
            var updRow = form.Controls.Find("SoftwareUpdateStatusRow", true);
            var updBtnArr = form.Controls.Find("CheckUpdatesButton", true);
            var audioCard = form.Controls.Find("AudioBindingsCard", true);
            var spkRow = form.Controls.Find("AudioBindSpeakerRow", true);
            var hsRow = form.Controls.Find("AudioBindHeadsetRow", true);
            var micRow = form.Controls.Find("AudioBindMicrophoneRow", true);
            var resetAudioArr = form.Controls.Find("AudioResetBindingsButton", true);
            Check(updRow.Length == 1 && updBtnArr.Length == 1, "Settings page exposes software version/update status row and manual check button");
            Check(audioCard.Length == 1 && spkRow.Length == 1 && hsRow.Length == 1 && micRow.Length == 1 && resetAudioArr.Length == 1, "Settings page exposes speaker/headset/microphone audio bindings card");

            var updBtn = (ControlCenterButton)updBtnArr[0];
            updBtn.GetType().GetMethod("OnClick", Private).Invoke(updBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            Check(noticeLbl.Text.Contains("检查软件更新"), "manual update button triggers update check notice");

            // Bind speaker endpoint -> verify reflected -> reset via button
            var pAud = DeviceSettings.Current;
            pAud.SetEndpoint("speaker", "headset");
            f.Owner.SavePreferences(pAud);
            form.RefreshData();
            Application.DoEvents();
            bool sawBoundLabel = false;
            foreach (Control c in form.Controls.Find("AudioBindSpeakerRow", true)[0].Controls) {
                if (c.Text != null && c.Text.Contains("有线耳机")) sawBoundLabel = true;
            }
            Check(sawBoundLabel, "audio binding row displays currently bound endpoint name");
            var resetBtn = (ControlCenterButton)form.Controls.Find("AudioResetBindingsButton", true)[0];
            resetBtn.GetType().GetMethod("OnClick", Private).Invoke(resetBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            Check(String.IsNullOrEmpty(DeviceSettings.Current.SpeakerEndpointId) && String.IsNullOrEmpty(DeviceSettings.Current.HeadsetEndpointId) && String.IsNullOrEmpty(DeviceSettings.Current.MicrophoneEndpointId), "reset audio bindings button clears all manual endpoint bindings");

            // 3. Devices page: Top / Up / Down device ordering
            form.SelectPage(ControlCenterPage.Devices);
            SetField(form, "selectedDeviceKey", "dev-kb");
            form.GetType().GetMethod("RebuildCurrentPage", Private).Invoke(form, new object[] { false });
            Application.DoEvents();
            var ordRow = form.Controls.Find("DeviceOrderRow", true);
            var topBtnArr = form.Controls.Find("DeviceMoveTopButton", true);
            var upBtnArr = form.Controls.Find("DeviceMoveUpButton", true);
            var downBtnArr = form.Controls.Find("DeviceMoveDownButton", true);
            Check(ordRow.Length == 1 && topBtnArr.Length == 1 && upBtnArr.Length == 1 && downBtnArr.Length == 1, "Devices page exposes device ordering row and Top/Up/Down buttons");

            var topBtn = (ControlCenterButton)topBtnArr[0];
            topBtn.GetType().GetMethod("OnClick", Private).Invoke(topBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            var afterTop = WirelessLayout.Build(f.Owner, 0, 100000, true).All;
            Check(afterTop.Count > 0 && afterTop[0].Id == "dev-kb", "clicking Top moves selected device to index 0 in main layout");

            var downBtn = (ControlCenterButton)form.Controls.Find("DeviceMoveDownButton", true)[0];
            downBtn.GetType().GetMethod("OnClick", Private).Invoke(downBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            var afterDown = WirelessLayout.Build(f.Owner, 0, 100000, true).All;
            Check(afterDown.Count > 1 && afterDown[1].Id == "dev-kb", "clicking Down moves selected device to index 1 in main layout");

            // 4. Placement page: Multi-tray icon groups management (Add / Member count / Delete)
            form.SelectPlacementCard(0);
            Application.DoEvents();
            var tgCard = form.Controls.Find("TrayGroupsCard", true);
            var addGrpArr = form.Controls.Find("AddTrayGroupButton", true);
            Check(tgCard.Length == 1 && addGrpArr.Length == 1, "Placement Tray tab exposes multi-tray groups card and Add button");

            var addGrpBtn = (ControlCenterButton)addGrpArr[0];
            addGrpBtn.GetType().GetMethod("OnClick", Private).Invoke(addGrpBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            Check(DeviceSettings.Current.TrayGroups.Count == 1, "clicking Add Tray Group creates a new tray group");
            string gid = DeviceSettings.Current.TrayGroups[0].Id;
            Check(form.Controls.Find("TrayGroupRow_" + gid, true).Length == 1, "new tray group renders rename/delete row");

            var pGrp = DeviceSettings.Current;
            TrayConfiguration.Move(pGrp, "dev-headset", gid);
            f.Owner.SavePreferences(pGrp);
            form.RefreshData();
            Application.DoEvents();
            var memBtnArr = form.Controls.Find("PickTrayGroupMembersButton_" + gid, true);
            Check(memBtnArr.Length == 1 && memBtnArr[0].Text.Contains("1 台"), "member picker button reflects assigned device count");

            var delBtn = (ControlCenterButton)form.Controls.Find("DeleteTrayGroupButton_" + gid, true)[0];
            delBtn.GetType().GetMethod("OnClick", Private).Invoke(delBtn, new object[] { EventArgs.Empty });
            Application.DoEvents();
            Check(DeviceSettings.Current.TrayGroups.Count == 0 && TrayConfiguration.Owner(DeviceSettings.Current, "dev-headset") == TrayConfiguration.FirstId, "deleting tray group removes it and returns members to primary tray icon");

            form.Close();
            Application.DoEvents();
        }
    }

    static void RenderVerificationScreenshots() {
        string shotDir = Path.Combine(output, "ui02-screenshots");
        Directory.CreateDirectory(shotDir);
        string[] themes = { "dark", "light" };
        ControlCenterPage[] pages = { ControlCenterPage.Devices, ControlCenterPage.Appearance, ControlCenterPage.Placement, ControlCenterPage.DesktopPlugins, ControlCenterPage.Diagnostics, ControlCenterPage.Settings };
        foreach (string theme in themes) {
            using (var f = new Fixture("graphite", theme)) {
                f.Owner.ShowControlCenter(ControlCenterPage.Devices);
                var form = f.Owner.ActiveControlCenter;
                form.Size = new Size(1040, 680);
                Application.DoEvents();
                foreach (var page in pages) {
                    form.SelectPage(page);
                    Application.DoEvents();
                    using (var bmp = new Bitmap(form.Width, form.Height)) {
                        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                        string file = Path.Combine(shotDir, "cc-graphite-" + theme + "-" + page.ToString().ToLowerInvariant() + ".png");
                        bmp.Save(file, ImageFormat.Png);
                        Check(File.Exists(file) && new FileInfo(file).Length > 1000, "rendered screenshot saved: " + Path.GetFileName(file));
                    }
                    if (page == ControlCenterPage.Placement && theme == "light") {
                        form.SelectPlacementCard(1);
                        Application.DoEvents();
                        using (var bmp = new Bitmap(form.Width, form.Height)) {
                            form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                            string file = Path.Combine(shotDir, "cc-graphite-light-placement-widget.png");
                            bmp.Save(file, ImageFormat.Png);
                            Check(File.Exists(file) && new FileInfo(file).Length > 1000, "rendered screenshot saved: " + Path.GetFileName(file));
                        }
                        form.SelectPlacementCard(2);
                        Application.DoEvents();
                        using (var bmp = new Bitmap(form.Width, form.Height)) {
                            form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                            string file = Path.Combine(shotDir, "cc-graphite-light-placement-taskbar.png");
                            bmp.Save(file, ImageFormat.Png);
                            Check(File.Exists(file) && new FileInfo(file).Length > 1000, "rendered screenshot saved: " + Path.GetFileName(file));
                        }
                    }
                }
                form.Close();
                Application.DoEvents();
            }
        }
        // Also verify single-device wide grid card preview in light ocean theme
        using (var f = new Fixture("ocean", "light")) {
            f.Owner.WirelessDevices = new WirelessDevice[0];
            f.Owner.Audio = null;
            var p = DeviceSettings.Current;
            p.PanelLayout = "grid";
            f.Owner.SavePreferences(p);
            f.Owner.ShowControlCenter(ControlCenterPage.Appearance);
            var form = f.Owner.ActiveControlCenter;
            form.Size = new Size(1040, 680);
            Application.DoEvents();
            using (var bmp = new Bitmap(form.Width, form.Height)) {
                form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                string file = Path.Combine(shotDir, "cc-ocean-light-appearance-grid.png");
                bmp.Save(file, ImageFormat.Png);
                Check(File.Exists(file) && new FileInfo(file).Length > 1000, "rendered ocean light wide-grid appearance screenshot");
            }
            form.Close();
            Application.DoEvents();
        }
        // Render light/dark themed context menu with hovered item to verify vertical centering and Fluent pill inset
        foreach (string theme in new[] { "light", "dark" }) {
            using (var f = new Fixture("graphite", theme)) {
                var menu = new ContextMenuStrip();
                menu.Items.Add("设备电量与音频");
                menu.Items.Add("控制中心");
                var refreshItem = new ToolStripMenuItem("刷新");
                menu.Items.Add(refreshItem);
                var audioSub = new ToolStripMenuItem("音源设置");
                audioSub.DropDownItems.Add(new ToolStripMenuItem("主音箱") { Checked = true });
                menu.Items.Add(audioSub);
                menu.Items.Add("设置");
                menu.Items.Add("检查更新");
                menu.Items.Add("我的反馈");
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("退出");
                ThemedContextMenu.Apply(menu);
                menu.Show(new Point(80, 80));
                refreshItem.Select();
                Application.DoEvents();
                using (var bmp = new Bitmap(menu.Width, menu.Height)) {
                    menu.DrawToBitmap(bmp, new Rectangle(0, 0, menu.Width, menu.Height));
                    string file = Path.Combine(shotDir, "themed-context-menu-" + theme + ".png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 500, "rendered themed context menu screenshot: " + theme);
                }
                menu.Close();
                menu.Dispose();
                Application.DoEvents();
            }
        }
    }

    static void SkinPluginManagementCard() {
        Check(!SkinPluginLauncher.IsSafeSkinFileName("../evil.json"), "rejects traversal skin filename");
        Check(!SkinPluginLauncher.IsSafeSkinFileName("skin.schema.json"), "rejects schema file as skin");
        Check(!SkinPluginLauncher.IsSafeSkinFileName("a.exe"), "rejects non-json skin filename");
        Check(!SkinPluginLauncher.IsSafeSkinFileName("a:ads.json"), "rejects ADS skin filename");
        Check(!SkinPluginLauncher.IsSafeSkinFileName("x\" --exit \"y.json"), "rejects quote argument injection in skin filename");
        Check(!SkinPluginLauncher.IsSafeSkinFileName("CON.json"), "rejects Windows reserved device name in skin filename");
        Check(SkinPluginLauncher.IsSafeSkinFileName("bento-glass.json"), "accepts clean json skin filename");

        string mockRoot = Path.Combine(output, "mock-skin-plugin");
        string mockSkins = Path.Combine(mockRoot, "skins");
        string mockUserSkins = Path.Combine(output, "mock-user-skins");
        string mockExe = Path.Combine(mockRoot, "MyFinderSkinWidget.exe");
        string mockSettings = Path.Combine(output, "mock-skin-settings.json");
        Directory.CreateDirectory(mockSkins);
        if (Directory.Exists(mockUserSkins)) Directory.Delete(mockUserSkins, true);
        if (File.Exists(mockSettings)) File.Delete(mockSettings);
        File.WriteAllText(mockExe, "stub");
        File.WriteAllText(Path.Combine(mockSkins, "skin.schema.json"), "{\"$schema\":\"http://json-schema.org/draft-07/schema#\"}");
        File.WriteAllText(Path.Combine(mockSkins, "bento-glass.json"), "{\"schema\":1,\"id\":\"bento-glass\",\"name\":\"液态玻璃便当盒\",\"category\":\"card\",\"tag\":\"macOS / Bento\",\"description\":\"2x2 玻璃便当盒圆环卡片\"}");
        File.WriteAllText(Path.Combine(mockSkins, "daylight-glass.json"), "{\"schema\":1,\"id\":\"daylight-glass\",\"name\":\"晨雾浅色玻璃卡\",\"category\":\"card\",\"tag\":\"Fluent 浅色\",\"description\":\"浅色壁纸专属白玻璃进度条卡片\"}");
        File.WriteAllText(Path.Combine(mockSkins, "nothing-matrix.json"), "{\"schema\":1,\"id\":\"nothing-matrix\",\"name\":\"点阵工业仪表卡\",\"category\":\"card\",\"tag\":\"Nothing OS\",\"description\":\"炭黑网格 12 段式工业电量条\"}");
        File.WriteAllText(Path.Combine(mockSkins, "analog-rack.json"), "{\"schema\":1,\"id\":\"analog-rack\",\"name\":\"博朗 / TE 机架仪\",\"category\":\"card\",\"tag\":\"Braun 工业风\",\"description\":\"米白铝合金面板机械刻度表盘\"}");
        File.WriteAllText(Path.Combine(mockSkins, "cyber-telemetry.json"), "{\"schema\":1,\"id\":\"cyber-telemetry\",\"name\":\"战术遥测 HUD\",\"category\":\"card\",\"tag\":\"Sci-Fi HUD\",\"description\":\"青色四角取景框与高反差遥测条\"}");
        File.WriteAllText(Path.Combine(mockSkins, "mond-minimal.json"), "{\"schema\":1,\"id\":\"mond-minimal\",\"name\":\"杂志排版海报\",\"category\":\"card\",\"tag\":\"0% 纯透明海报\",\"description\":\"0% 无底板大字号海报排版\"}");
        File.WriteAllText(Path.Combine(mockSkins, "glass-minimal.json"), "{\"schema\":1,\"id\":\"glass-minimal\",\"name\":\"极简全透明\",\"category\":\"compact\",\"tag\":\"经典胶囊\",\"description\":\"紧凑单行胶囊\"}");
        File.WriteAllText(Path.Combine(mockSkins, "neon-hud-rings.json"), "{\"schema\":1,\"id\":\"neon-hud-rings\",\"name\":\"霓虹圆环\",\"category\":\"compact\",\"tag\":\"经典圆环\",\"description\":\"紧凑霓虹圆环\"}");
        File.WriteAllText(Path.Combine(mockSkins, "vertical-bars-card.json"), "{\"schema\":1,\"id\":\"vertical-bars-card\",\"name\":\"竖向电量条\",\"category\":\"compact\",\"tag\":\"经典竖条\",\"description\":\"紧凑竖条\"}");
        File.WriteAllText(Path.Combine(mockSkins, "desktop-corner-grid.json"), "{\"schema\":1,\"id\":\"desktop-corner-grid\",\"name\":\"双列网格\",\"category\":\"compact\",\"tag\":\"经典网格\",\"description\":\"高密度网格\"}");

        bool fakeRunning = false;
        string launchedExe = null;
        string launchedSkin = null;
        int reloadCount = 0;
        int rescueCount = 0;
        int exitCount = 0;
        string openedDir = null;

        SkinPluginLauncher.ExecutableOverride = delegate { return mockExe; };
        SkinPluginLauncher.RunningStateOverride = delegate { return fakeRunning; };
        SkinPluginLauncher.UserSkinsDirectoryOverride = delegate { return mockUserSkins; };
        SkinPluginLauncher.SettingsPathOverride = delegate { return mockSettings; };
        SkinPluginLauncher.LaunchActionOverride = delegate(string exe, string sk) { launchedExe = exe; launchedSkin = sk; fakeRunning = true; };
        SkinPluginLauncher.ReloadActionOverride = delegate { reloadCount++; };
        SkinPluginLauncher.RescueActionOverride = delegate { rescueCount++; };
        SkinPluginLauncher.ExitActionOverride = delegate { exitCount++; fakeRunning = false; };
        SkinPluginLauncher.OpenFolderActionOverride = delegate(string dir) { openedDir = dir; };

        try {
            var discovered = SkinPluginLauncher.DiscoverSkins(mockExe);
            Check(discovered.Count == 10 && discovered[0].FileName == "bento-glass.json" && discovered[0].Category == "card" && discovered[6].FileName == "glass-minimal.json" && discovered[6].Category == "compact", "discovers all 10 built-in skins with categories and metadata in order");

            string shotDir = Path.Combine(output, "ui02-screenshots");
            Directory.CreateDirectory(shotDir);

            using (var f = new Fixture("graphite", "dark")) {
                var initPref = DeviceSettings.Current;
                initPref.LocalApi.Enabled = false;
                f.Owner.SavePreferences(initPref);

                // Verify Settings page links cleanly to DesktopPlugins page without duplicating SkinPluginCard
                f.Owner.ShowControlCenter(ControlCenterPage.Settings);
                var form = f.Owner.ActiveControlCenter;
                form.Size = new Size(1060, 780);
                Application.DoEvents();
                Check(form.Controls.Find("SkinPluginCard", true).Length == 0, "Settings page no longer embeds legacy SkinPluginCard");
                var jumpBtns = form.Controls.Find("SettingsOpenDesktopPluginsButton", true);
                Check(jumpBtns.Length == 1, "Settings page exposes SettingsOpenDesktopPluginsButton link");
                jumpBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(jumpBtns[0], new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(form.CurrentPage == ControlCenterPage.DesktopPlugins, "clicking SettingsOpenDesktopPluginsButton navigates to DesktopPlugins page");

                Check(form.Controls.Find("SkinPluginCard", true).Length == 1, "DesktopPlugins page renders SkinPluginCard");
                Check(form.Controls.Find("SkinPluginStatusRow", true).Length == 1, "DesktopPlugins page renders SkinPluginStatusRow");
                Check(form.Controls.Find("SkinPluginAutoStartRow", true).Length == 1, "DesktopPlugins page renders SkinPluginAutoStartRow");
                Check(form.Controls.Find("SkinGalleryCardGrid", true).Length == 1, "DesktopPlugins page renders 6-card gallery grid");
                Check(form.Controls.Find("SkinGalleryCompactGrid", true).Length == 1, "DesktopPlugins page renders 4-compact gallery grid");
                Check(form.Controls.Find("SkinPluginBehaviorCard", true).Length == 1, "DesktopPlugins page renders SkinPluginBehaviorCard");
                Check(form.Controls.Find("SkinPluginFolderRow", true).Length == 1, "DesktopPlugins page renders SkinPluginFolderRow");

                var launchBtns = form.Controls.Find("SkinPluginLaunchButton", true);
                Check(launchBtns.Length == 1 && launchBtns[0].Enabled, "one-click launch button visible and enabled when stopped");

                // Clicking one-click launch -> auto-enables LocalApi and launches plugin with default bento-glass.json!
                launchBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(launchBtns[0], new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(DeviceSettings.Current.LocalApi.Enabled, "clicking one-click launch automatically enables LocalApi");
                Check(launchedExe == mockExe && launchedSkin == "bento-glass.json", "one-click launch invokes plugin with default bento-glass.json");

                // Running state now exposes Rescue and Stop buttons
                var rescueBtns = form.Controls.Find("SkinPluginRescueButton", true);
                var stopBtns = form.Controls.Find("SkinPluginStopButton", true);
                Check(rescueBtns.Length == 1 && stopBtns.Length == 1, "running state displays rescue and stop buttons");

                // Click a visual gallery card to switch skin -> updates settings.json and calls launcher
                var nothingCards = form.Controls.Find("SkinGalleryCard_nothing-matrix", true);
                Check(nothingCards.Length == 1, "gallery renders SkinGalleryCard_nothing-matrix");
                nothingCards[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(nothingCards[0], new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(launchedSkin == "nothing-matrix.json" && SkinPluginLauncher.ReadSelectedSkinName() == "nothing-matrix.json", "clicking gallery card switches skin and persists to settings.json");

                // Bidirectional plugin window options: ClickThrough + TopMost write settings.json & broadcast Reload while preserving Anchor ratios
                var ctToggle = form.Controls.Find("SkinPluginClickThroughToggle", true)[0] as ControlCenterToggle;
                var tmToggle = form.Controls.Find("SkinPluginTopMostToggle", true)[0] as ControlCenterToggle;
                Check(ctToggle != null && tmToggle != null && !ctToggle.Checked && !tmToggle.Checked, "plugin behavior toggles start reflecting settings.json defaults");
                ctToggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(ctToggle, new object[] { EventArgs.Empty });
                tmToggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(tmToggle, new object[] { EventArgs.Empty });
                Application.DoEvents();
                var savedOpts = SkinPluginLauncher.ReadOptions();
                Check(savedOpts.ClickThrough && savedOpts.TopMost && reloadCount >= 2, "toggling ClickThrough and TopMost writes settings.json and broadcasts Reload when running");

                // Capture dark screenshot of DesktopPlugins page (top + 6-card gallery)
                var scrollHost = form.Controls.Find("SkinPluginCard", true)[0].Parent.Parent as ScrollableControl;
                if (scrollHost != null) scrollHost.AutoScrollPosition = Point.Empty;
                Application.DoEvents();
                using (var bmp = new Bitmap(form.Width, form.Height)) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    string file = Path.Combine(shotDir, "cc-desktop-plugins-dark.png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 2000, "rendered dark DesktopPlugins page screenshot");
                }
                // Also capture scrolled bottom showing compact skins + behavior card
                if (scrollHost != null) scrollHost.AutoScrollPosition = new Point(0, 900);
                Application.DoEvents();
                using (var bmp = new Bitmap(form.Width, form.Height)) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    string file = Path.Combine(shotDir, "cc-desktop-plugins-dark-bottom.png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 2000, "rendered dark DesktopPlugins bottom section screenshot");
                }

                // Trigger Rescue, Open Folder, and Stop
                rescueBtns = form.Controls.Find("SkinPluginRescueButton", true);
                stopBtns = form.Controls.Find("SkinPluginStopButton", true);
                rescueBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(rescueBtns[0], new object[] { EventArgs.Empty });
                var openBtns = form.Controls.Find("SkinPluginOpenFolderButton", true);
                openBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(openBtns[0], new object[] { EventArgs.Empty });
                stopBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(stopBtns[0], new object[] { EventArgs.Empty });
                Application.DoEvents();

                Check(rescueCount == 1, "rescue button broadcasts rescue signal");
                Check(exitCount == 1, "stop button broadcasts graceful exit signal");
                Check(openedDir == mockUserSkins && File.Exists(Path.Combine(mockUserSkins, "skin.schema.json")), "open folder creates user skins dir and copies skin.schema.json");

                // Symmetric cross-navigation: Placement page header button jumps straight to DesktopPlugins page.
                form.SelectPage(ControlCenterPage.Placement);
                Application.DoEvents();
                var toPluginsBtns = form.Controls.Find("PlacementOpenDesktopPluginsButton", true);
                Check(toPluginsBtns.Length == 1 && toPluginsBtns[0].Text == "常驻桌面插件", "Placement page exposes symmetric header jump button to DesktopPlugins");
                using (var bmp = new Bitmap(form.Width, form.Height)) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    string file = Path.Combine(shotDir, "cc-placement-with-plugins-jump.png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 2000, "rendered Placement page screenshot with DesktopPlugins jump button");
                }
                toPluginsBtns[0].GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(toPluginsBtns[0], new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(form.CurrentPage == ControlCenterPage.DesktopPlugins, "clicking Placement header jump button opens DesktopPlugins page");

                form.Close();
                Application.DoEvents();
            }

            // Also capture light theme DesktopPlugins page screenshot
            using (var f = new Fixture("graphite", "light")) {
                f.Owner.ShowControlCenter(ControlCenterPage.DesktopPlugins);
                var form = f.Owner.ActiveControlCenter;
                form.Size = new Size(1060, 780);
                Application.DoEvents();
                using (var bmp = new Bitmap(form.Width, form.Height)) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    string file = Path.Combine(shotDir, "cc-desktop-plugins-light.png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 2000, "rendered light DesktopPlugins page screenshot");
                }
                form.Close();
                Application.DoEvents();
            }
        } finally {
            SkinPluginLauncher.ExecutableOverride = null;
            SkinPluginLauncher.RunningStateOverride = null;
            SkinPluginLauncher.UserSkinsDirectoryOverride = null;
            SkinPluginLauncher.SettingsPathOverride = null;
            SkinPluginLauncher.LaunchActionOverride = null;
            SkinPluginLauncher.ReloadActionOverride = null;
            SkinPluginLauncher.RescueActionOverride = null;
            SkinPluginLauncher.ExitActionOverride = null;
            SkinPluginLauncher.OpenFolderActionOverride = null;
        }
    }

    static void AutoStartToggles() {
        string tempRoot = Path.Combine(output, "autostart-" + Guid.NewGuid().ToString("N"));
        string startupDir = Path.Combine(tempRoot, "startup");
        string fakeExe = Path.Combine(tempRoot, "AtkMouseBattery.exe");
        string mockPluginDir = Path.Combine(tempRoot, "plugin");
        string mockSkinExe = Path.Combine(mockPluginDir, "MyFinderSkinWidget.exe");
        string mockSkins = Path.Combine(mockPluginDir, "skins");
        string mockUserSkins = Path.Combine(tempRoot, "user-skins");
        string mockSettings = Path.Combine(tempRoot, "plugin-settings.json");
        Directory.CreateDirectory(startupDir);
        Directory.CreateDirectory(mockSkins);
        File.WriteAllText(fakeExe, "stub-main");
        File.WriteAllText(mockSkinExe, "stub-plugin");
        File.WriteAllText(Path.Combine(mockSkins, "glass-minimal.json"), "{\"schema\":1,\"id\":\"glass-minimal\",\"name\":\"极简全透明\"}");

        byte[] fakeApproval = null;
        int clearApprovalCount = 0;
        bool fakeRunning = false;
        int launchCount = 0;
        string launchedSkin = null;

        StartupDiagnostics.StartupDirectoryOverride = delegate { return startupDir; };
        StartupDiagnostics.ExecutablePathOverride = delegate { return fakeExe; };
        StartupDiagnostics.ApprovalReaderOverride = delegate { return fakeApproval; };
        StartupDiagnostics.ApprovalClearOverride = delegate { clearApprovalCount++; fakeApproval = null; };
        StartupDiagnostics.InvalidateCache();

        SkinPluginLauncher.ExecutableOverride = delegate { return mockSkinExe; };
        SkinPluginLauncher.RunningStateOverride = delegate { return fakeRunning; };
        SkinPluginLauncher.UserSkinsDirectoryOverride = delegate { return mockUserSkins; };
        SkinPluginLauncher.SettingsPathOverride = delegate { return mockSettings; };
        SkinPluginLauncher.LaunchActionOverride = delegate(string exe, string sk) { launchCount++; launchedSkin = sk; fakeRunning = true; };

        try {
            using (var f = new Fixture("graphite", "dark")) {
                var initPref = DeviceSettings.Current;
                initPref.LocalApi.Enabled = false;
                initPref.SkinPluginAutoStart = false;
                f.Owner.SavePreferences(initPref);

                f.Owner.ShowControlCenter(ControlCenterPage.Settings);
                var form = f.Owner.ActiveControlCenter;
                form.Size = new Size(1040, 760);
                Application.DoEvents();

                // 1. Main app AutoStartToggle create -> verify -> delete -> Windows disabled block
                Check(form.Controls.Find("AutoStartSettingRow", true).Length == 1, "settings page renders AutoStartSettingRow");
                var autoToggle = form.Controls.Find("AutoStartToggle", true)[0] as ControlCenterToggle;
                Check(autoToggle != null && !autoToggle.Checked, "AutoStartToggle starts unchecked in empty startup folder");

                autoToggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(autoToggle, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(StartupDiagnostics.IsEnabled() && File.Exists(Path.Combine(startupDir, "MyFinder 设备电量.lnk")), "AutoStartToggle creates startup shortcut");
                var autoToggleAfterOn = form.Controls.Find("AutoStartToggle", true)[0] as ControlCenterToggle;
                Check(autoToggleAfterOn != null && autoToggleAfterOn.Checked, "AutoStartToggle stays checked after enabling");

                autoToggleAfterOn.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(autoToggleAfterOn, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(!StartupDiagnostics.IsEnabled() && !File.Exists(Path.Combine(startupDir, "MyFinder 设备电量.lnk")) && clearApprovalCount == 1, "AutoStartToggle removes startup shortcut and clears approval when turned off");

                // Orphan disabled approval with no shortcut is cleared automatically instead of deadlocking
                fakeApproval = new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                var autoToggleOrphan = form.Controls.Find("AutoStartToggle", true)[0] as ControlCenterToggle;
                autoToggleOrphan.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(autoToggleOrphan, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(StartupDiagnostics.IsEnabled() && clearApprovalCount == 2, "AutoStartToggle clears orphan StartupApproved value and enables cleanly");

                // Existing shortcut disabled in Task Manager refuses bypass and snaps toggle back
                fakeApproval = new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                StartupDiagnostics.InvalidateCache();
                form.RefreshData();
                Application.DoEvents();
                var autoToggleBlocked = form.Controls.Find("AutoStartToggle", true)[0] as ControlCenterToggle;
                Check(autoToggleBlocked != null && !autoToggleBlocked.Checked, "AutoStartToggle shows unchecked when existing shortcut is disabled in Windows");
                autoToggleBlocked.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(autoToggleBlocked, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(!StartupDiagnostics.IsEnabled(), "AutoStartToggle refuses to enable when existing shortcut is disabled by Windows");
                var autoToggleSnapped = form.Controls.Find("AutoStartToggle", true)[0] as ControlCenterToggle;
                Check(autoToggleSnapped != null && !autoToggleSnapped.Checked, "AutoStartToggle snaps back to unchecked when blocked by Windows");

                // 2. SkinPluginAutoStartToggle now lives on DesktopPlugins page: persists setting, auto-enables LocalApi, and TryAutoStartSkinPlugin guards
                form.SelectPage(ControlCenterPage.DesktopPlugins);
                Application.DoEvents();
                var skinAutoToggle = form.Controls.Find("SkinPluginAutoStartToggle", true)[0] as ControlCenterToggle;
                Check(skinAutoToggle != null && !skinAutoToggle.Checked, "SkinPluginAutoStartToggle starts unchecked");
                skinAutoToggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(skinAutoToggle, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(DeviceSettings.Current.SkinPluginAutoStart && DeviceSettings.Current.LocalApi.Enabled, "enabling SkinPluginAutoStart persists flag and enables LocalApi");
                Check(DeviceSettings.LoadBindings(f.SettingsFile).SkinPluginAutoStart, "SkinPluginAutoStart round-trips through settings.json");

                // TryAutoStartSkinPlugin launches when API is running and not yet running, skips if already running
                Check(f.Owner.LocalApiRunning, "LocalApi is running after enabling SkinPluginAutoStart");
                Check(f.Owner.TryAutoStartSkinPlugin() && launchCount == 1 && launchedSkin == "bento-glass.json", "TryAutoStartSkinPlugin launches skin plugin with default bento-glass.json");
                Check(!f.Owner.TryAutoStartSkinPlugin() && launchCount == 1, "TryAutoStartSkinPlugin is idempotent when plugin is already running");

                // Turning off disables auto-start cleanly
                fakeRunning = false;
                var skinAutoToggleOff = form.Controls.Find("SkinPluginAutoStartToggle", true)[0] as ControlCenterToggle;
                skinAutoToggleOff.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(skinAutoToggleOff, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(!DeviceSettings.Current.SkinPluginAutoStart && !f.Owner.TryAutoStartSkinPlugin() && launchCount == 1, "disabling SkinPluginAutoStart stops startup launch");

                form.Close();
                Application.DoEvents();
            }
        } finally {
            StartupDiagnostics.StartupDirectoryOverride = null;
            StartupDiagnostics.ExecutablePathOverride = null;
            StartupDiagnostics.ApprovalReaderOverride = null;
            StartupDiagnostics.ApprovalClearOverride = null;
            StartupDiagnostics.InvalidateCache();
            SkinPluginLauncher.ExecutableOverride = null;
            SkinPluginLauncher.RunningStateOverride = null;
            SkinPluginLauncher.UserSkinsDirectoryOverride = null;
            SkinPluginLauncher.SettingsPathOverride = null;
            SkinPluginLauncher.LaunchActionOverride = null;
        }
    }

    static void AudioOutputGlobalHotkeys() {
        // 1. Parser & safety guardrails
        ParsedHotkey parsed;
        string err;
        Check(GlobalHotkeySpec.TryParse("ctrl+alt+s", out parsed) && parsed.Canonical == "Ctrl+Alt+S" && parsed.Modifiers == (GlobalHotkeySpec.ModControl | GlobalHotkeySpec.ModAlt) && parsed.VirtualKey == (uint)Keys.S,
            "GlobalHotkeySpec normalizes Ctrl+Alt+S");
        Check(GlobalHotkeySpec.TryParse("f9", out parsed) && parsed.Canonical == "F9" && parsed.Modifiers == 0 && parsed.VirtualKey == (uint)Keys.F9,
            "GlobalHotkeySpec allows bare function key F9");
        Check(GlobalHotkeySpec.TryParse("Ctrl+Num+", out parsed) && parsed.Canonical == "Ctrl+Num+",
            "GlobalHotkeySpec supports Ctrl+Num+");
        Check(!GlobalHotkeySpec.TryBuild(0, Keys.A, out parsed, out err), "bare letter A is rejected");
        Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModShift, Keys.A, out parsed, out err), "Shift+A alone is rejected");
        Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModAlt, Keys.F4, out parsed, out err), "reserved Alt+F4 is rejected");
        Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModControl | GlobalHotkeySpec.ModAlt, Keys.Delete, out parsed, out err), "reserved Ctrl+Alt+Delete is rejected");
        Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModWin, Keys.L, out parsed, out err), "reserved Win+L is rejected");
        Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModWin | GlobalHotkeySpec.ModShift, Keys.S, out parsed, out err), "reserved Win+Shift+S is rejected");
        Check(!GlobalHotkeySpec.TryBuild(0, Keys.F12, out parsed, out err), "debugger-reserved F12 is rejected");
        Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModControl, Keys.F12, out parsed, out err), "debugger-reserved Ctrl+F12 is rejected");
        Check(!GlobalHotkeySpec.TryBuild(0, Keys.Escape, out parsed, out err), "Escape is rejected");

        // 2. Settings round-trip, deduplication, and malformed JSON resilience
        string hkDir = Path.Combine(output, "audio-hotkeys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(hkDir);
        string hkFile = Path.Combine(hkDir, "audio-settings.json");
        var cfg = new AudioBindings();
        cfg.AudioHotkeys.ToggleOutput = "ctrl+alt+s";
        cfg.AudioHotkeys.SwitchSpeaker = "Ctrl+Alt+S"; // duplicate of toggle -> cleared by Normalize
        cfg.AudioHotkeys.SwitchHeadset = "f10";
        DeviceSettings.SaveBindings(hkFile, cfg);
        var loaded = DeviceSettings.LoadBindings(hkFile);
        Check(loaded.AudioHotkeys != null && loaded.AudioHotkeys.ToggleOutput == "Ctrl+Alt+S" && loaded.AudioHotkeys.SwitchSpeaker == null && loaded.AudioHotkeys.SwitchHeadset == "F10",
            "AudioHotkeys round-trips normalized values and deduplicates conflicting slots");

        string badFile = Path.Combine(hkDir, "audio-settings-bad.json");
        File.WriteAllText(badFile, "{\"SchemaVersion\":1,\"Theme\":\"dark\",\"AudioHotkeys\":123}", System.Text.Encoding.UTF8);
        var recovered = DeviceSettings.LoadBindings(badFile);
        Check(recovered.Theme == "dark" && recovered.AudioHotkeys != null && recovered.AudioHotkeys.ToggleOutput == null,
            "malformed AudioHotkeys JSON node does not discard other settings");

        // 3. GlobalHotkeyManager registration, MOD_NOREPEAT, conflict reporting, suspend/resume & dispose
        var regCalls = new List<string>();
        var unregCalls = new List<int>();
        var prevReg = GlobalHotkeyManager.RegisterOverride;
        var prevUnreg = GlobalHotkeyManager.UnregisterOverride;
        try {
            GlobalHotkeyManager.RegisterOverride = delegate(IntPtr h, int id, uint mods, uint vk) {
                regCalls.Add(id + ":" + mods + ":" + vk);
                if (id == GlobalHotkeyManager.IdSwitchSpeaker) return false; // simulate occupied by another app
                return true;
            };
            GlobalHotkeyManager.UnregisterOverride = delegate(IntPtr h, int id) {
                unregCalls.Add(id);
                return true;
            };
            using (var mgr = new GlobalHotkeyManager()) {
                var s = new AudioHotkeySettings { ToggleOutput = "Ctrl+Alt+S", SwitchSpeaker = "F9", SwitchHeadset = "F10" };
                mgr.Apply(new IntPtr(1234), s);
                Check(mgr.IsRegistered(GlobalHotkeyManager.IdToggleOutput) && !mgr.IsRegistered(GlobalHotkeyManager.IdSwitchSpeaker) && mgr.IsRegistered(GlobalHotkeyManager.IdSwitchHeadset),
                    "GlobalHotkeyManager registers available hotkeys and isolates occupied slot");
                Check(!String.IsNullOrEmpty(mgr.ErrorFor("speaker")) && mgr.ErrorFor("toggle") == null && mgr.ErrorFor("headset") == null,
                    "GlobalHotkeyManager reports conflict error for occupied slot only");
                Check(regCalls.Exists(delegate(string r) { return r.StartsWith(GlobalHotkeyManager.IdToggleOutput + ":" + ((GlobalHotkeySpec.ModControl | GlobalHotkeySpec.ModAlt | GlobalHotkeySpec.ModNoRepeat)) + ":"); }),
                    "GlobalHotkeyManager always passes MOD_NOREPEAT");
                mgr.SetSuspended(true);
                Check(!mgr.IsRegistered(GlobalHotkeyManager.IdToggleOutput) && unregCalls.Contains(GlobalHotkeyManager.IdToggleOutput),
                    "SetSuspended(true) unregisters active hotkeys during capture");
                mgr.SetSuspended(false);
                Check(mgr.IsRegistered(GlobalHotkeyManager.IdToggleOutput) && mgr.IsRegistered(GlobalHotkeyManager.IdSwitchHeadset),
                    "SetSuspended(false) restores hotkeys after capture");
            }
            Check(unregCalls.Contains(GlobalHotkeyManager.IdSwitchHeadset), "Dispose unregisters active hotkeys");

            // 4. TrayContext ToggleAudioOutput & HandleAudioHotkey dispatch
            var switchedTargets = new List<string>();
            string currentOut = "speaker";
            Func<AudioReading> makeAudio = delegate {
                return new AudioReading {
                    ActiveOutput = currentOut,
                    SpeakerAvailable = true,
                    HeadsetAvailable = true,
                    MicrophoneAvailable = true,
                    SpeakerId = "ep-spk",
                    HeadsetId = "ep-hs",
                    MicrophoneId = "ep-mic",
                    SpeakerName = "桌面扬声器",
                    HeadsetName = "无线耳机",
                    OperationSucceeded = true,
                    TimestampUtc = DateTime.UtcNow
                };
            };
            using (var ctx = new TrayContext(
                false,
                delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 90, TimestampUtc = DateTime.UtcNow } }; },
                delegate(int st) { return SampleDpi(); },
                delegate { return new HeadsetReading { Connected = true, ConnectionVerified = true, Percent = 75, TimestampUtc = DateTime.UtcNow, ConnectionTimestampUtc = DateTime.UtcNow }; },
                makeAudio,
                false,
                delegate(string ep) {
                    string t = ep == "ep-hs" ? "headset" : "speaker";
                    switchedTargets.Add(t);
                    currentOut = t;
                    return makeAudio();
                },
                null, null, null,
                delegate(AudioCommand cmd) {
                    if (cmd.Operation == "output") {
                        string t = cmd.Target ?? (cmd.Endpoint == "ep-hs" ? "headset" : "speaker");
                        switchedTargets.Add(t);
                        currentOut = t;
                    }
                    return makeAudio();
                })) {
                // Verify cold-start hotkey press when Audio == null triggers a read and executes once audio arrives
                ctx.Audio = null;
                ctx.HandleAudioHotkey(GlobalHotkeyManager.IdToggleOutput);
                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (switchedTargets.Count < 1 && DateTime.UtcNow < deadline) { Application.DoEvents(); System.Threading.Thread.Sleep(15); }
                Check(switchedTargets.Count >= 1 && switchedTargets[0] == "headset", "cold-start toggle hotkey queues read and switches speaker -> headset");

                ctx.HandleAudioHotkey(GlobalHotkeyManager.IdToggleOutput);
                deadline = DateTime.UtcNow.AddSeconds(2);
                while (switchedTargets.Count < 2 && DateTime.UtcNow < deadline) { Application.DoEvents(); System.Threading.Thread.Sleep(15); }
                Check(switchedTargets.Count >= 2 && switchedTargets[1] == "speaker", "toggle hotkey switches headset -> speaker");

                ctx.HandleAudioHotkey(GlobalHotkeyManager.IdSwitchHeadset);
                deadline = DateTime.UtcNow.AddSeconds(2);
                while (switchedTargets.Count < 3 && DateTime.UtcNow < deadline) { Application.DoEvents(); System.Threading.Thread.Sleep(15); }
                Check(switchedTargets.Count >= 3 && switchedTargets[2] == "headset", "direct headset hotkey selects headset");

                ctx.HandleAudioHotkey(GlobalHotkeyManager.IdSwitchSpeaker);
                deadline = DateTime.UtcNow.AddSeconds(2);
                while (switchedTargets.Count < 4 && DateTime.UtcNow < deadline) { Application.DoEvents(); System.Threading.Thread.Sleep(15); }
                Check(switchedTargets.Count >= 4 && switchedTargets[3] == "speaker", "direct speaker hotkey selects speaker");
            }

            // 5. Control Center Settings page UI capture, duplicate guard, Esc non-close, and clear
            using (var f = new Fixture("audio-hotkeys-ui"))
            using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Settings, delegate { }, delegate { })) {
                form.Opacity = 0;
                form.Show();
                Application.DoEvents();

                var toggleBtn = form.Controls.Find("AudioHotkeyToggleButton", true)[0] as ControlCenterButton;
                Check(toggleBtn != null && toggleBtn.Text == "未设置", "AudioHotkeyToggleButton starts unset");
                toggleBtn.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(toggleBtn, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(toggleBtn.Text == "按下快捷键…", "clicking hotkey button enters capture mode");
                Check(form.HandleHotkeyCaptureKey(Keys.Control | Keys.Alt | Keys.S, false), "capturing Ctrl+Alt+S succeeds");
                Application.DoEvents();
                Check(DeviceSettings.Current.AudioHotkeys.ToggleOutput == "Ctrl+Alt+S", "captured toggle hotkey persists in settings");

                var spkBtn = form.Controls.Find("AudioHotkeySpeakerButton", true)[0] as ControlCenterButton;
                spkBtn.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(spkBtn, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(form.HandleHotkeyCaptureKey(Keys.Control | Keys.Alt | Keys.S, false), "duplicate hotkey is intercepted");
                Check(DeviceSettings.Current.AudioHotkeys.SwitchSpeaker == null, "duplicate hotkey does not overwrite speaker slot");
                Check(form.HandleHotkeyCaptureKey(Keys.F9, false), "valid non-duplicate F9 binds speaker slot");
                Application.DoEvents();
                Check(DeviceSettings.Current.AudioHotkeys.SwitchSpeaker == "F9", "F9 persisted to SwitchSpeaker");

                var hsBtn = form.Controls.Find("AudioHotkeyHeadsetButton", true)[0] as ControlCenterButton;
                hsBtn.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(hsBtn, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(form.HandleHotkeyCaptureKey(Keys.Escape, false), "Esc cancels hotkey capture");
                Application.DoEvents();
                Check(!form.IsDisposed && form.Visible && DeviceSettings.Current.AudioHotkeys.SwitchHeadset == null, "Esc cancels capture without closing Control Center");

                var clearToggle = form.Controls.Find("AudioHotkeyToggleButtonClear", true)[0] as ControlCenterButton;
                Check(clearToggle != null, "clear button appears when toggle hotkey is set");
                clearToggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(clearToggle, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(DeviceSettings.Current.AudioHotkeys.ToggleOutput == null, "clear button removes toggle hotkey");

                form.Close();
                Application.DoEvents();
            }
        } finally {
            GlobalHotkeyManager.RegisterOverride = prevReg;
            GlobalHotkeyManager.UnregisterOverride = prevUnreg;
            try { if (Directory.Exists(hkDir)) Directory.Delete(hkDir, true); } catch (Exception) { /* temp cleanup */ }
        }
    }

    static void HighDpiScalingAndDynamicSwitch() {
        var min200 = ControlCenterForm.ResolveMinimumSize(new Rectangle(0, 0, 2880, 1728), 2.0f);
        Check(min200.Width == 1720 && min200.Height == 1160, "200% DPI on 2880x1728 resolves 1720x1160 minimum size");
        var min200Tight = ControlCenterForm.ResolveMinimumSize(new Rectangle(0, 0, 1920, 1032), 2.0f);
        Check(min200Tight.Width <= 1896 && min200Tight.Height <= 1008, "200% DPI clamps minimum size inside tight work area");

        var prevDpi = DialogDpi.DeviceDpiReader;
        try {
            DialogDpi.DeviceDpiReader = delegate { return 192; };
            using (var f = new Fixture("hidpi-200")) {
                using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                    form.Opacity = 0;
                    form.Show();
                    Application.DoEvents();

                    Check(Math.Abs(form.CurrentDpiScale - 2.0f) < 0.01f, "ControlCenterForm initializes at 2.0x scale under 192 DPI");
                    ControlCenterRail rail = null;
                    foreach (Control c in form.Controls) if (c is ControlCenterRail) rail = (ControlCenterRail)c;
                    Check(rail != null && rail.Width == ControlCenterTokens.SidebarWidth * 2, "ControlCenterRail scales to 2x width under 192 DPI");

                    form.SelectPage(ControlCenterPage.Settings);
                    Application.DoEvents();
                    var autoToggle = form.Controls.Find("AutoStartToggle", true)[0] as ControlCenterToggle;
                    var updateBtn = form.Controls.Find("CheckUpdatesButton", true)[0] as ControlCenterButton;
                    var hkBtn = form.Controls.Find("AudioHotkeyToggleButton", true)[0] as ControlCenterButton;
                    Check(autoToggle != null && autoToggle.Width == 80 && autoToggle.Height == 44, "ControlCenterToggle scales to 80x44 under 192 DPI");
                    Check(updateBtn != null && updateBtn.Height == ControlCenterTokens.ButtonHeight * 2, "ControlCenterButton scales to 2x height under 192 DPI");
                    Check(hkBtn != null && hkBtn.Height == ControlCenterTokens.ButtonHeight * 2 && hkBtn.Width >= 236, "AudioHotkeyToggleButton scales to 2x height and min-width under 192 DPI");

                    foreach (ControlCenterPage page in new[] { ControlCenterPage.Placement, ControlCenterPage.DesktopPlugins, ControlCenterPage.Appearance, ControlCenterPage.Diagnostics }) {
                        form.SelectPage(page);
                        Application.DoEvents();
                        using (var bmp = new Bitmap(Math.Max(100, form.Width), Math.Max(100, form.Height))) {
                            form.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                            Check(bmp.Width >= 100 && bmp.Height >= 100, "200% DPI renders page cleanly: " + page);
                        }
                    }

                    // Dynamic cross-monitor DPI transitions (200% -> 150% -> 100%)
                    DialogDpi.DeviceDpiReader = delegate { return 144; };
                    form.ApplyDpiScale(1.5f, false);
                    Application.DoEvents();
                    Check(Math.Abs(form.CurrentDpiScale - 1.5f) < 0.01f && rail.Width == (int)Math.Round(ControlCenterTokens.SidebarWidth * 1.5f), "ApplyDpiScale transitions cleanly to 150%");

                    DialogDpi.DeviceDpiReader = delegate { return 96; };
                    form.ApplyDpiScale(1.0f, false);
                    Application.DoEvents();
                    Check(Math.Abs(form.CurrentDpiScale - 1.0f) < 0.01f && rail.Width == ControlCenterTokens.SidebarWidth, "ApplyDpiScale transitions cleanly back to 100%");

                    form.Close();
                    Application.DoEvents();
                }
            }
        } finally {
            DialogDpi.DeviceDpiReader = prevDpi;
        }
    }

    static void BatteryDashboardAndHistoryPolish() {
        // 1. BatteryHistoryStore recording, heartbeat dedup, pruning, and JSON round-trip
        var store = new BatteryHistoryStore();
        DateTime t0 = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        Check(store.Record("dev-a", 90, false, t0), "first history point records");
        Check(!store.Record("dev-a", 90, false, t0.AddMinutes(5)), "identical point within 20min heartbeat is skipped");
        Check(store.Record("dev-a", 90, false, t0.AddMinutes(25)), "identical point after 20min heartbeat records");
        Check(store.Record("dev-a", 85, false, t0.AddHours(1)), "changed percent records immediately");
        Check(store.Record("dev-a", 75, false, t0.AddHours(3)), "subsequent discharge point records");
        Check(store.Record("dev-a", 95, true, t0.AddHours(4)), "charging transition records");
        string json = store.EncodeJson();
        var reloaded = new BatteryHistoryStore();
        reloaded.LoadJson(json, t0.AddHours(5));
        var pts = reloaded.SnapshotAll("dev-a");
        Check(pts.Count == 5 && pts[0].Percent == 90 && pts[4].Charging, "BatteryHistoryStore round-trips JSON cleanly");

        // 2. BatteryEstimator drain rate, step-wobble cancellation, and remaining time
        var wobble = new List<BatteryHistoryPoint> {
            new BatteryHistoryPoint { TimestampMs = BatteryHistoryStore.ToUnixMs(t0), Percent = 80, Charging = false },
            new BatteryHistoryPoint { TimestampMs = BatteryHistoryStore.ToUnixMs(t0.AddHours(1)), Percent = 70, Charging = false },
            new BatteryHistoryPoint { TimestampMs = BatteryHistoryStore.ToUnixMs(t0.AddHours(2)), Percent = 80, Charging = false }, // 10% step wobble cancels prior drop
            new BatteryHistoryPoint { TimestampMs = BatteryHistoryStore.ToUnixMs(t0.AddHours(4)), Percent = 70, Charging = false }  // net 10% drop over 4h = 2.5%/h
        };
        double? rate = BatteryEstimator.DrainRatePerHour(wobble);
        Check(rate.HasValue && Math.Abs(rate.Value - 2.5) < 0.05, "BatteryEstimator cancels 10% step wobble to compute accurate 2.5%/h rate");
        var summary = BatteryEstimator.Summarize(wobble, 50, false);
        Check(summary.EstimatedHoursLeft.HasValue && Math.Abs(summary.EstimatedHoursLeft.Value - 20.0) < 0.5, "BatteryEstimator estimates 20h remaining at 50%");
        Check(BatteryEstimator.FormatDurationRemaining(20.0) == "约剩 20 小时", "FormatDurationRemaining formats hours cleanly");
        Check(BatteryEstimator.FormatDurationRemaining(40.0) == "约剩 1 天 16 小时", "FormatDurationRemaining formats days+hours cleanly");
        Check(BatteryEstimator.FormatShortRemaining(40.0) == "约剩1天16h", "FormatShortRemaining formats compact ETA cleanly");
        Check(BatteryEstimator.AppendTooltipEta("鼠标 64%", "约剩7h") == "鼠标 64% · 约剩7h", "AppendTooltipEta appends compact ETA when within 63-char limit");
        string longTip = new string('A', 60);
        Check(BatteryEstimator.AppendTooltipEta(longTip, "约剩7h") == longTip, "AppendTooltipEta preserves original tooltip without exceeding 63-char NotifyIcon limit");
        Check(BatteryEstimator.FormatTimeAgo(t0, t0.AddMinutes(18)) == "18 分钟前", "FormatTimeAgo formats minutes cleanly");

        // 2b. NotificationMuteTracker (1h mute, expiry, session mute, unmute)
        var mute = new NotificationMuteTracker();
        Check(!mute.IsMuted("dev-a", t0), "device starts unmuted");
        mute.Mute("dev-a", TimeSpan.FromHours(1), t0);
        Check(mute.IsMuted("dev-a", t0.AddMinutes(30)) && mute.StatusLabel("dev-a", t0.AddMinutes(30)).Contains("30 分钟"), "1h mute stays active with remaining minute label");
        Check(!mute.IsMuted("dev-a", t0.AddMinutes(61)), "1h mute expires automatically");
        mute.Mute("dev-a", null, t0);
        Check(mute.IsMuted("dev-a", t0.AddDays(5)) && mute.StatusLabel("dev-a", t0) == "本次会话已静音", "session mute stays active until unmute");
        mute.Unmute("dev-a");
        Check(!mute.IsMuted("dev-a", t0), "Unmute clears session mute");

        // 2c. LowBatteryPolicy hysteresis with per-device 30% threshold override
        var lowPol = new LowBatteryPolicy();
        Check(lowPol.Observe("dev-30", new BatteryView { Percent = 30, Fresh = true }, true, 30), "30% per-device threshold triggers at 30%");
        Check(!lowPol.Observe("dev-30", new BatteryView { Percent = 29, Fresh = true }, true, 30), "30% threshold stays latched below 35%");
        Check(!lowPol.Observe("dev-30", new BatteryView { Percent = 35, Fresh = true }, true, 30) && !lowPol.IsLatched("dev-30"), "30% threshold resets latch at 35%");

        // 3. ChargeStateNotifier transition-only seeding and latching
        var notifier = new ChargeStateNotifier();
        Check(notifier.Observe("dev-a", true, 50, false, true, true, true) == ChargeAlertKind.None, "initial observe seeds silently");
        Check(notifier.Observe("dev-a", true, 52, true, true, true, true) == ChargeAlertKind.StartedCharging, "not-charging -> charging triggers StartedCharging once");
        Check(notifier.Observe("dev-a", true, 80, true, true, true, true) == ChargeAlertKind.None, "continued charging does not re-trigger");
        Check(notifier.Observe("dev-a", true, 100, true, true, true, true) == ChargeAlertKind.FullyCharged, "reaching 100% while charging triggers FullyCharged once");
        Check(notifier.Observe("dev-a", true, 100, true, true, true, true) == ChargeAlertKind.None, "staying at 100% stays latched");

        // 4. DeviceSettings persistence + malformed JSON resilience for new preferences
        string prefDir = Path.Combine(output, "hub-polish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(prefDir);
        string prefPath = Path.Combine(prefDir, "settings.json");
        var cfg = new AudioBindings { DeviceSortMode = "urgent", DevicesViewMode = "overview", ChargingNotifications = true, FullChargeNotifications = true };
        cfg.DeviceWarningThresholds["dev-a"] = 30;
        DeviceSettings.SaveBindings(prefPath, cfg);
        var loaded = DeviceSettings.LoadBindings(prefPath);
        Check(loaded.DeviceSortMode == "urgent" && loaded.DevicesViewMode == "overview" && loaded.ChargingNotifications && loaded.FullChargeNotifications && loaded.EffectiveWarningThreshold("dev-a") == 30 && loaded.EffectiveWarningThreshold("dev-b") == 20, "new sort/view/threshold/notification settings survive JSON round-trip");
        string badPath = Path.Combine(prefDir, "bad.json");
        File.WriteAllText(badPath, "{\"SchemaVersion\":1,\"Theme\":\"dark\",\"DeviceSortMode\":999,\"DevicesViewMode\":123,\"ChargingNotifications\":\"yes\",\"FullChargeNotifications\":42,\"DeviceWarningThresholds\":99}");
        var recovered = DeviceSettings.LoadBindings(badPath);
        Check(recovered.Theme == "dark" && recovered.DeviceSortMode == "manual" && recovered.DevicesViewMode == "split" && !recovered.ChargingNotifications && !recovered.FullChargeNotifications, "malformed new settings degrade cleanly without losing theme");

        // 5. Urgency sort ordering: draining lowest -> charging -> offline
        var sortInput = new List<ControlCenterDeviceItem> {
            new ControlCenterDeviceItem { Key = "offline", Battery = new BatteryView { Percent = 10, Fresh = false } },
            new ControlCenterDeviceItem { Key = "charging-20", Battery = new BatteryView { Percent = 20, Fresh = true, Charging = true } },
            new ControlCenterDeviceItem { Key = "drain-80", Battery = new BatteryView { Percent = 80, Fresh = true, Charging = false } },
            new ControlCenterDeviceItem { Key = "drain-15", Battery = new BatteryView { Percent = 15, Fresh = true, Charging = false } }
        };
        var sorted = ControlCenterForm.SortDevicesByUrgency(sortInput);
        Check(sorted[0].Key == "drain-15" && sorted[1].Key == "drain-80" && sorted[2].Key == "charging-20" && sorted[3].Key == "offline",
            "SortDevicesByUrgency orders draining lowest first, then charging, then offline");

        // 6. Control Center UI: charging badge, history chart rendering, sort toggle, and Reminders parent-child dimming
        using (var f = new Fixture("hub-ui")) {
            DateTime now = DateTime.UtcNow;
            f.Owner.Current = new BatteryReading { Percent = 67, Charging = true, TimestampUtc = now };
            f.Owner.BatteryHistory.Record("native:mouse", 88, false, now.AddHours(-6));
            f.Owner.BatteryHistory.Record("native:mouse", 76, false, now.AddHours(-3));
            f.Owner.BatteryHistory.Record("native:mouse", 62, false, now.AddHours(-1));
            f.Owner.BatteryHistory.Record("native:mouse", 67, true, now);
            using (var form = new ControlCenterForm(f.Owner, ControlCenterPage.Devices, delegate { }, delegate { })) {
                form.Opacity = 0;
                form.Show();
                Application.DoEvents();

                Check(form.Controls.Find("DeviceViewModeSegments", true).Length == 1, "Devices page exposes split/overview view mode switch");
                Check(form.Controls.Find("DeviceSortModeSegments", true).Length == 1, "Devices page exposes sort mode segmented control");
                Check(form.Controls.Find("DeviceChargingBadge", true).Length == 1, "charging device detail card renders emerald charging badge");
                Check(form.Controls.Find("DeviceBatteryHistoryChart", true).Length == 1, "Devices page renders interactive battery history chart");
                Check(form.Controls.Find("DeviceThresholdSegments", true).Length == 1, "device detail card exposes per-device low-battery threshold override");
                Check(form.Controls.Find("DeviceMuteButton", true).Length == 1, "device detail card exposes temporary mute action");
                using (var bmp = new Bitmap(Math.Max(200, form.Width), Math.Max(200, form.Height))) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                    Check(bmp.Width >= 200 && bmp.Height >= 200, "Devices split view with charging glow + history chart paints cleanly");
                }

                // Switch to Overview grid view and verify overview cards paint cleanly
                var ovPref = DeviceSettings.Current;
                ovPref.DevicesViewMode = "overview";
                f.Owner.SavePreferences(ovPref);
                form.SelectPage(ControlCenterPage.Appearance);
                form.SelectPage(ControlCenterPage.Devices);
                Application.DoEvents();
                Check(form.Controls.Find("DevicesOverviewGrid", true).Length == 1, "Devices overview mode renders responsive card grid");
                Check(form.Controls.Find("OverviewCard-native:mouse", true).Length == 1, "overview grid renders native mouse card");
                using (var bmp = new Bitmap(Math.Max(200, form.Width), Math.Max(200, form.Height))) {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                    Check(bmp.Width >= 200 && bmp.Height >= 200, "Devices overview grid paints cleanly");
                }
                var spPref = DeviceSettings.Current;
                spPref.DevicesViewMode = "split";
                f.Owner.SavePreferences(spPref);

                form.SelectPage(ControlCenterPage.Reminders);
                Application.DoEvents();
                var lowToggle = form.Controls.Find("LowBatteryNotifyToggle", true)[0] as ControlCenterToggle;
                var fullToggle = form.Controls.Find("FullChargeNotifyToggle", true)[0] as ControlCenterToggle;
                var chargeToggle = form.Controls.Find("ChargingNotifyToggle", true)[0] as ControlCenterToggle;
                var threshSeg = form.Controls.Find("WarningThresholdSegments", true)[0];
                Check(lowToggle != null && fullToggle != null && chargeToggle != null && threshSeg != null, "Reminders page renders all 3 notification toggles and threshold segments");

                // Settings page install directory action buttons must have opaque parent background (no black rounded corners)
                form.SelectPage(ControlCenterPage.Settings);
                Application.DoEvents();
                var openDirFound = form.Controls.Find("OpenInstallDirectoryButton", true);
                Check(openDirFound.Length == 1 && openDirFound[0].Parent != null && openDirFound[0].Parent.BackColor.A == 255, "install directory buttons sit on opaque card surface without black corners");
                using (var host = new Panel { BackColor = Color.White })
                using (var trans = new Panel { BackColor = Color.Transparent })
                using (var child = new Panel { BackColor = Color.Transparent }) {
                    host.Controls.Add(trans);
                    trans.Controls.Add(child);
                    Check(ControlCenterTokens.OpaqueHostColor(child, Color.Gray) == Color.White, "OpaqueHostColor walks past Transparent wrapper to nearest opaque ancestor");
                }
                Check(threshSeg.Enabled == lowToggle.Checked, "threshold segments follow LowBatteryNotifyToggle enabled state");
                lowToggle.GetType().GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(lowToggle, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Check(threshSeg.Enabled == lowToggle.Checked, "toggling LowBatteryNotifyToggle updates threshold enabled state in place");

                form.Close();
                Application.DoEvents();
            }
        }
    }

    [STAThread]
    static int Main(string[] args) {
        output = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Path.GetTempPath(), "myfinder-cc-tests");
        Directory.CreateDirectory(output);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        NativeDisplay.EnableDpiAwareness();
        Application.EnableVisualStyles();
        DialogVisibility.ConsumeStartupShowCommand();
        VisualDesign.HighContrastOverride = false;

        Run("single instance and dispose lifecycle", SingleInstanceAndLifecycle);
        Run("device capability grouping", DeviceCapabilityGrouping);
        Run("all 7 pages navigation and bounds clamp", AllPagesAndBoundsClamp);
        Run("menu parity controls and actions", MenuParityControlsAndActions);
        Run("high contrast rendering", HighContrastRendering);
        Run("skin plugin one-click launch, rescue, stop, and folder management", SkinPluginManagementCard);
        Run("auto-start toggles for main app and skin plugin", AutoStartToggles);
        Run("audio output global hotkeys: spec, manager, toggle/direct switch, and Control Center UI", AudioOutputGlobalHotkeys);
        Run("high-DPI 150%/200% scaling and dynamic DPI change", HighDpiScalingAndDynamicSwitch);
        Run("battery history estimator, charge notifier, urgency sort, and dashboard polish", BatteryDashboardAndHistoryPolish);
        Run("real WinForms screenshots (graphite dark/light)", RenderVerificationScreenshots);

        Console.WriteLine(checks + " checks, " + failures + " failed groups");
        return failures == 0 ? 0 : 1;
    }
}
