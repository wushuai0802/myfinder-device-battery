using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class VolumeMixerTests {
    static int checks;
    static int failures;
    static string outputDir;

    static void Check(bool condition, string message) {
        if (!condition) throw new Exception(message);
        checks++;
    }

    static void Run(string name, Action action) {
        try {
            action();
            Console.WriteLine("PASS " + name);
        } catch (Exception ex) {
            failures++;
            Console.Error.WriteLine("FAIL " + name + ": " + (ex.InnerException ?? ex).Message);
        }
    }

    static void WaitUntil(Func<bool> predicate, int timeoutMs) {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline) {
            Application.DoEvents();
            if (predicate()) return;
            Thread.Sleep(15);
        }
        Application.DoEvents();
    }

    static void SessionAggregationAndSanitization() {
        // 1. Multi-tab browser sessions aggregate by executable path, active-only filter excludes inactive & system sounds
        var raw = new List<RawAudioSession> {
            new RawAudioSession { ProcessId = 101, ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe", FileDescription = "Google Chrome", VolumePercent = 40, Muted = false, Active = true },
            new RawAudioSession { ProcessId = 102, ExecutablePath = @"c:\program files\google\chrome\application\chrome.exe", FileDescription = "Google Chrome", VolumePercent = 75, Muted = true, Active = true },
            new RawAudioSession { ProcessId = 200, ExecutablePath = @"D:\Music\cloudmusic.exe", RawDisplayName = "网易云音乐\u202E\r\n", VolumePercent = 62, Muted = false, Active = true },
            new RawAudioSession { ProcessId = 300, ExecutablePath = @"C:\Apps\discord.exe", FileDescription = "Discord", VolumePercent = 90, Muted = true, Active = true },
            new RawAudioSession { ProcessId = 301, ExecutablePath = @"C:\Apps\discord.exe", FileDescription = "Discord", VolumePercent = 85, Muted = true, Active = true },
            new RawAudioSession { ProcessId = 400, ExecutablePath = @"C:\Apps\paused.exe", FileDescription = "Paused Player", VolumePercent = 100, Muted = false, Active = false },
            new RawAudioSession { ProcessId = 0, RawDisplayName = "System Sounds", VolumePercent = 50, Muted = false, Active = true, IsSystemSounds = true }
        };

        var grouped = AudioControl.AggregateActiveSessions(raw, "ep-headset");
        Check(grouped.Length == 3, "aggregates active app sessions and excludes inactive + system sounds (got " + grouped.Length + ")");

        AudioAppSession chrome = Array.Find(grouped, delegate(AudioAppSession s) { return s.DisplayName == "Google Chrome"; });
        Check(chrome != null && chrome.SessionCount == 2 && chrome.VolumePercent == 75 && !chrome.Muted && chrome.EndpointId == "ep-headset",
            "Chrome multi-tab sessions merge case-insensitively with max volume and unmuted if any tab unmuted");

        AudioAppSession discord = Array.Find(grouped, delegate(AudioAppSession s) { return s.DisplayName == "Discord"; });
        Check(discord != null && discord.SessionCount == 2 && discord.Muted,
            "Discord stays muted when all sessions in group are muted");

        AudioAppSession netease = Array.Find(grouped, delegate(AudioAppSession s) { return s.DisplayName == "网易云音乐"; });
        Check(netease != null && netease.VolumePercent == 62,
            "DisplayName strips control & bidi override characters cleanly");

        // 2. Friendly name fallback hierarchy: DisplayName -> FileDescription -> exe stem -> pid
        Check(AudioControl.ResolveFriendlySessionName("@%SystemRoot%\\System32\\AudioSrv.Dll,-202", "Spotify Music", @"C:\Spotify\Spotify.exe", 99) == "Spotify Music",
            "unresolved @indirect display name falls back to FileDescription");
        Check(AudioControl.ResolveFriendlySessionName("", "", @"C:\Games\StarRail.exe", 88) == "StarRail",
            "empty display name and description fall back to executable stem");
        Check(AudioControl.ResolveFriendlySessionName("", "", "", 777) == "应用 #777",
            "elevated process without readable path falls back cleanly to pid label");

        // 3. AudioCommand & AudioReading JSON round-trip via AudioBrokerClient.Encode/Decode
        var cmd = new AudioCommand { Operation = "session-volume", Endpoint = "ep-1", SessionKey = "exe:c:\\a.exe", Percent = 42, IncludeSessions = true };
        var cmdBack = AudioBrokerClient.Decode<AudioCommand>(AudioBrokerClient.Encode(cmd));
        Check(cmdBack != null && cmdBack.Operation == "session-volume" && cmdBack.SessionKey == "exe:c:\\a.exe" && cmdBack.Percent == 42 && cmdBack.IncludeSessions,
            "AudioCommand round-trips session fields through JSON broker codec");

        var resp = new AudioResponse { Id = 7, Reading = new AudioReading { VolumeEndpointId = "ep-headset", OutputVolumePercent = 80, AppSessions = grouped, AppSessionsLoaded = true, OperationSucceeded = true, TimestampUtc = DateTime.UtcNow } };
        var respBack = AudioBrokerClient.Decode<AudioResponse>(AudioBrokerClient.Encode(resp));
        Check(respBack != null && respBack.Reading != null && respBack.Reading.AppSessionsLoaded && respBack.Reading.AppSessions.Length == 3,
            "AudioResponse round-trips AppSessions array through JSON broker codec");
    }

    static void MixerPopupNavigationDragMuteAndWidgetEntry() {
        DeviceSettings.UseTransientConfiguration(new AudioBindings {
            Theme = "dark",
            ThemeStyle = "graphite",
            VolumeCollapsed = false
        });

        var sessionVols = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sessionMutes = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        sessionVols["exe:c:\\apps\\cloudmusic.exe"] = 72;
        sessionMutes["exe:c:\\apps\\cloudmusic.exe"] = false;
        sessionVols["exe:c:\\apps\\chrome.exe"] = 48;
        sessionMutes["exe:c:\\apps\\chrome.exe"] = false;
        sessionVols["exe:c:\\apps\\discord.exe"] = 85;
        sessionMutes["exe:c:\\apps\\discord.exe"] = true;

        int masterVol = 78;
        int sessionReadCalls = 0;
        int sessionVolCalls = 0;
        int sessionMuteCalls = 0;
        string lastVolKey = null;
        int lastVolVal = -1;
        string lastMuteKey = null;
        bool lastMuteVal = false;

        Func<bool, AudioReading> makeReading = delegate(bool includeSessions) {
            var r = new AudioReading {
                ActiveOutput = "headset",
                SpeakerAvailable = true,
                HeadsetAvailable = true,
                MicrophoneAvailable = true,
                MicrophoneMuted = false,
                SpeakerId = "ep-speaker",
                HeadsetId = "ep-headset",
                MicrophoneId = "ep-mic",
                SpeakerName = "Realtek 扬声器",
                HeadsetName = "HyperX Cloud Alpha",
                MicrophoneName = "HyperX 麦克风",
                ConsoleOutputId = "ep-headset",
                MultimediaOutputId = "ep-headset",
                VolumeEndpointId = "ep-headset",
                OutputVolumePercent = masterVol,
                Devices = new[] {
                    new AudioDeviceChoice { Id = "ep-speaker", Name = "Realtek 扬声器", Flow = 0 },
                    new AudioDeviceChoice { Id = "ep-headset", Name = "HyperX Cloud Alpha", Flow = 0 }
                },
                OperationSucceeded = true,
                TimestampUtc = DateTime.UtcNow
            };
            if (includeSessions) {
                r.AppSessionsLoaded = true;
                r.AppSessions = new[] {
                    new AudioAppSession { Key = "exe:c:\\apps\\cloudmusic.exe", DisplayName = "网易云音乐", VolumePercent = sessionVols["exe:c:\\apps\\cloudmusic.exe"], Muted = sessionMutes["exe:c:\\apps\\cloudmusic.exe"], Active = true, SessionCount = 1, EndpointId = "ep-headset" },
                    new AudioAppSession { Key = "exe:c:\\apps\\chrome.exe", DisplayName = "Google Chrome", VolumePercent = sessionVols["exe:c:\\apps\\chrome.exe"], Muted = sessionMutes["exe:c:\\apps\\chrome.exe"], Active = true, SessionCount = 3, EndpointId = "ep-headset" },
                    new AudioAppSession { Key = "exe:c:\\apps\\discord.exe", DisplayName = "Discord", VolumePercent = sessionVols["exe:c:\\apps\\discord.exe"], Muted = sessionMutes["exe:c:\\apps\\discord.exe"], Active = true, SessionCount = 2, EndpointId = "ep-headset" }
                };
            }
            return r;
        };

        Func<AudioCommand, AudioReading> executor = delegate(AudioCommand cmd) {
            if (cmd.Operation == "read") {
                if (cmd.IncludeSessions) sessionReadCalls++;
                return makeReading(cmd.IncludeSessions);
            }
            if (cmd.Operation == "volume") {
                masterVol = cmd.Percent;
                return makeReading(cmd.IncludeSessions);
            }
            if (cmd.Operation == "session-volume") {
                sessionVolCalls++;
                lastVolKey = cmd.SessionKey;
                lastVolVal = cmd.Percent;
                sessionVols[cmd.SessionKey] = cmd.Percent;
                return makeReading(true);
            }
            if (cmd.Operation == "session-mute") {
                sessionMuteCalls++;
                lastMuteKey = cmd.SessionKey;
                lastMuteVal = cmd.Mute;
                sessionMutes[cmd.SessionKey] = cmd.Mute;
                return makeReading(true);
            }
            return makeReading(false);
        };

        var ctx = new TrayContext(
            false,
            delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 88, TimestampUtc = DateTime.UtcNow } }; },
            delegate(int stage) { return new DpiConfig { ActiveStage = 0, Stages = new List<DpiStage> { new DpiStage { XDpi = 800, YDpi = 800 }, new DpiStage { XDpi = 1600, YDpi = 1600 } }, DeviceKey = "mouse:test", TimestampUtc = DateTime.UtcNow }; },
            delegate { return new HeadsetReading { Connected = true, ConnectionVerified = true, Percent = 64, TimestampUtc = DateTime.UtcNow, ConnectionTimestampUtc = DateTime.UtcNow }; },
            delegate { return makeReading(false); },
            false,
            delegate(string t) { return makeReading(false); },
            delegate(bool m) { return makeReading(false); },
            delegate(string ep, int v) { masterVol = v; return makeReading(false); },
            null,
            executor,
            null,
            null,
            null,
            null,
            false);

        try {
            ctx.Audio = makeReading(false);
            Check(sessionReadCalls == 0, "idle tray startup never enumerates app audio sessions");

            // 1. Main page exposes VolumeMixerEntryId (242) next to volume slider
            var nav = new PopupNavigation();
            var mainControls = PopupPages.Build(ctx, nav, true);
            var mixerBtn = mainControls.Find(delegate(PopupControl c) { return c.Id == PopupPages.VolumeMixerEntryId; });
            Check(mixerBtn != null && mixerBtn.Enabled && mixerBtn.ActionKey == "volume:mixer", "Main popup exposes enabled VolumeMixerEntryId (242)");

            // 2. Routine Audio page also exposes VolumeMixerEntryId
            nav.Go(PopupPage.Audio, 200);
            var audioControls = PopupPages.Build(ctx, nav, true);
            Check(audioControls.Exists(delegate(PopupControl c) { return c.Id == PopupPages.VolumeMixerEntryId; }), "Audio sub-page exposes VolumeMixerEntryId");

            // 3. DesktopWidget expanded layout includes AudioMixer button and hits cleanly
            var widgetEntries = new List<DesktopWidgetEntry> {
                new DesktopWidgetEntry { Id = "m1", Name = "ATK A9 Air+", Kind = "mouse", Percent = 88, Fresh = true }
            };
            var widgetAudio = new DesktopWidgetAudioState { SpeakerAvailable = true, HeadsetAvailable = true, MicrophoneAvailable = true, ActiveOutput = "headset" };
            var expandedLayout = DesktopWidgetExpandedLayout.Build(widgetEntries, widgetAudio, false);
            Check(expandedLayout.HasAudioBar && !expandedLayout.AudioMixerRect.IsEmpty && expandedLayout.AudioMixerRect.Right <= expandedLayout.AudioBarRect.Right + 0.5f,
                "DesktopWidget expanded audio bar lays out AudioMixerRect cleanly inside AudioBarRect");
            var hit = expandedLayout.HitTest(expandedLayout.AudioMixerRect.X + 10f, expandedLayout.AudioMixerRect.Y + 10f);
            Check(hit.Kind == DesktopWidgetExpandedHitKind.AudioMixer, "DesktopWidget expanded hit-test resolves AudioMixer button");

            // 4. Open VolumeMixer via ShowVolumeMixerFromWidget -> loads sessions, mutates volume & mute!
            ctx.ShowVolumeMixerFromWidget();
            WaitUntil(delegate { return sessionReadCalls >= 1 && ctx.Audio != null && ctx.Audio.AppSessionsLoaded; }, 2000);
            Check(sessionReadCalls >= 1 && ctx.Audio.AppSessionsLoaded && ctx.Audio.AppSessions.Length == 3,
                "ShowVolumeMixerFromWidget opens mixer and loads active sessions on demand");

            var mixerNav = new PopupNavigation();
            mixerNav.Go(PopupPage.VolumeMixer, PopupPages.VolumeMixerEntryId);
            var mixerControls = PopupPages.Build(ctx, mixerNav, true);
            var neteaseSlider = mixerControls.Find(delegate(PopupControl c) { return c.Slider && c.SessionKey == "exe:c:\\apps\\cloudmusic.exe"; });
            var neteaseMute = mixerControls.Find(delegate(PopupControl c) { return c.ActionKey == "session:mute:exe:c:\\apps\\cloudmusic.exe"; });
            var chromeSlider = mixerControls.Find(delegate(PopupControl c) { return c.Slider && c.SessionKey == "exe:c:\\apps\\chrome.exe"; });
            Check(neteaseSlider != null && neteaseMute != null, "VolumeMixer builds paired mute button and slider row for each active app");
            Check(chromeSlider != null && chromeSlider.SessionCount == 3, "merged multi-session app passes SessionCount to UI row for badge rendering");
            Check(PopupPages.Hit(mixerControls, new PointF(neteaseMute.Rect.X + 10f, neteaseMute.Rect.Y + 10f)).Id == neteaseMute.Id,
                "clicking app icon tile hits mute button before slider");
            Check(PopupPages.Hit(mixerControls, new PointF(neteaseSlider.Rect.Right - 20f, neteaseSlider.Rect.Bottom - 8f)).Id == neteaseSlider.Id,
                "clicking slider track hits volume slider control");
            var muteBox = PopupPages.AppSessionMuteRect(neteaseSlider.Rect);
            var appTrack = PopupPages.AppSessionTrack(neteaseSlider.Rect);
            Check(appTrack.Left - 7.5f >= muteBox.Right + 2f,
                "0% hovered slider knob maintains safe visual clearance from left mute tile");

            // 4b. Dragging a muted app above 0% optimistically unmutes it in UI preview; 0% keeps mute state
            mixerNav.SessionVolumePreviewKey = "exe:c:\\apps\\discord.exe";
            mixerNav.SessionVolumePreviewValue = 60;
            var unmutedPreview = PopupPages.Build(ctx, mixerNav, true).Find(delegate(PopupControl c) { return c.Slider && c.SessionKey == "exe:c:\\apps\\discord.exe"; });
            Check(unmutedPreview != null && !unmutedPreview.SessionMuted && unmutedPreview.Value == "60%",
                "dragging a muted app slider above 0% optimistically previews unmuted state");
            mixerNav.SessionVolumePreviewValue = 0;
            var zeroPreview = PopupPages.Build(ctx, mixerNav, true).Find(delegate(PopupControl c) { return c.Slider && c.SessionKey == "exe:c:\\apps\\discord.exe"; });
            Check(zeroPreview != null && zeroPreview.SessionMuted && zeroPreview.Value == "已静音",
                "dragging a muted app slider to 0% keeps muted indicator");
            mixerNav.SessionVolumePreviewKey = null;
            mixerNav.SessionVolumePreviewValue = -1;

            // 4c. SymbolBounds registers exact stroke extents for mixer & speaker-off icons
            var mixerSym = InteractionLayout.SymbolBounds("mixer", new RectangleF(0, 0, 20, 20));
            var spkOffSym = InteractionLayout.SymbolBounds("speaker-off", new RectangleF(0, 0, 20, 20));
            Check(mixerSym.Height < 14.5f && spkOffSym.Width > 17.5f,
                "InteractionLayout.SymbolBounds provides exact bounds for mixer and speaker-off symbols");

            ctx.SelectAppSessionVolume("ep-headset", "exe:c:\\apps\\cloudmusic.exe", 35);
            WaitUntil(delegate { return sessionVolCalls >= 1 && !ctx.IsAudioBusy && ctx.Audio.AppSessions[0].VolumePercent == 35; }, 2000);
            Check(sessionVolCalls >= 1 && lastVolKey == "exe:c:\\apps\\cloudmusic.exe" && lastVolVal == 35 && ctx.Audio.AppSessions[0].VolumePercent == 35,
                "SelectAppSessionVolume dispatches session-volume command and updates session state");

            ctx.ToggleAppSessionMute("ep-headset", "exe:c:\\apps\\cloudmusic.exe", true);
            WaitUntil(delegate { return sessionMuteCalls >= 1 && !ctx.IsAudioBusy && ctx.Audio.AppSessions[0].Muted; }, 2000);
            Check(sessionMuteCalls >= 1 && lastMuteKey == "exe:c:\\apps\\cloudmusic.exe" && lastMuteVal && ctx.Audio.AppSessions[0].Muted,
                "ToggleAppSessionMute dispatches session-mute command and updates mute state");

            // 4d. Rapid interleaved volume + mute + cross-app commands must queue without overwriting each other
            int prevVolCalls = sessionVolCalls, prevMuteCalls = sessionMuteCalls;
            ctx.SelectAppSessionVolume("ep-headset", "exe:c:\\apps\\cloudmusic.exe", 61);
            ctx.ToggleAppSessionMute("ep-headset", "exe:c:\\apps\\cloudmusic.exe", true);
            ctx.SelectAppSessionVolume("ep-headset", "exe:c:\\apps\\chrome.exe", 22);
            WaitUntil(delegate {
                return !ctx.IsAudioBusy
                    && sessionVolCalls >= prevVolCalls + 2
                    && sessionMuteCalls >= prevMuteCalls + 1
                    && sessionVols["exe:c:\\apps\\cloudmusic.exe"] == 61
                    && sessionMutes["exe:c:\\apps\\cloudmusic.exe"]
                    && sessionVols["exe:c:\\apps\\chrome.exe"] == 22;
            }, 3000);
            Check(sessionVols["exe:c:\\apps\\cloudmusic.exe"] == 61 && sessionMutes["exe:c:\\apps\\cloudmusic.exe"] && sessionVols["exe:c:\\apps\\chrome.exe"] == 22,
                "FIFO session command queue preserves interleaved volume, mute, and cross-app commands without dropping writes");
            sessionVols["exe:c:\\apps\\chrome.exe"] = 48;

            // 5. Render dark & light visual verification screenshots!
            string shotDir = Path.Combine(outputDir, "mixer-screenshots");
            Directory.CreateDirectory(shotDir);
            ctx.Audio = makeReading(true); // restore clean screenshot values (72% / 48% / muted 85%)
            sessionVols["exe:c:\\apps\\cloudmusic.exe"] = 72;
            sessionMutes["exe:c:\\apps\\cloudmusic.exe"] = false;
            ctx.Audio = makeReading(true);

            foreach (bool isDark in new[] { true, false }) {
                string themeTag = isDark ? "dark" : "light";
                // A) VolumeMixer sub-page with 3 active apps (1 muted, 1 merged multi-tab)
                var pageNav = new PopupNavigation();
                pageNav.Go(PopupPage.VolumeMixer, PopupPages.VolumeMixerEntryId);
                var pageControls = PopupPages.Build(ctx, pageNav, true);
                Size sz = PopupPages.SizeFor(pageControls);
                using (var bmp = new Bitmap(sz.Width, sz.Height, PixelFormat.Format32bppPArgb))
                using (var g = Graphics.FromImage(bmp))
                using (CompactRenderer.BeginClearTypeSurface(bmp, g)) {
                    g.Clear(isDark ? Color.FromArgb(14, 17, 23) : Color.FromArgb(236, 240, 246));
                    InteractionRegion firstRowRegion = null;
                    InteractionLayout.Observer = delegate(InteractionRegion r) { if (r.Id == PopupPages.SessionSliderIdBase) firstRowRegion = r; };
                    try {
                        PopupPages.Paint(g, ctx, pageNav, pageControls, isDark, PopupPages.SessionSliderIdBase, -1, -1);
                    } finally {
                        InteractionLayout.Observer = null;
                    }
                    var firstRow = pageControls.Find(delegate(PopupControl c) { return c.Id == PopupPages.SessionSliderIdBase; });
                    var firstMuteRect = PopupPages.AppSessionMuteRect(firstRow.Rect);
                    Check(firstRowRegion != null && firstRowRegion.Bounds.Left <= firstMuteRect.Left + 0.5f,
                        "VolumeMixer row hover highlight encompasses left mute icon cleanly (" + themeTag + ")");
                    Check(bmp.GetPixel(60, (int)firstRow.Rect.Top + 12).A == 255,
                        "ClearType text on opaque card preserves full 255 alpha (" + themeTag + ")");
                    string file = Path.Combine(shotDir, "mixer-page-" + themeTag + ".png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 1500, "rendered VolumeMixer page screenshot: " + themeTag);
                }

                // A2) High-DPI (1.5x / 144 DPI) layered-window ClearType screenshot
                using (var bmp = new Bitmap((int)Math.Ceiling(sz.Width * 1.5f), (int)Math.Ceiling(sz.Height * 1.5f), PixelFormat.Format32bppPArgb))
                using (var g = Graphics.FromImage(bmp))
                using (CompactRenderer.BeginClearTypeSurface(bmp, g)) {
                    g.Clear(Color.Transparent);
                    g.ScaleTransform(1.5f, 1.5f);
                    PopupPages.Paint(g, ctx, pageNav, pageControls, isDark, PopupPages.SessionSliderIdBase, -1, -1);
                    // Outer transparent corner must stay transparent while interior card text stays opaque (A==255)
                    Check(bmp.GetPixel(0, 0).A == 0 && bmp.GetPixel(bmp.Width / 2, bmp.Height / 2).A == 255,
                        "1.5x layered ClearType preserves transparent rounded corners and opaque interior (" + themeTag + ")");
                    string file = Path.Combine(shotDir, "mixer-page-150dpi-" + themeTag + ".png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 2000, "rendered 1.5x DPI VolumeMixer screenshot: " + themeTag);
                }

                // B) Main panel system volume bar showing new Mixer icon next to Collapse toggle
                var mainNav = new PopupNavigation();
                var mainCtrls = PopupPages.Build(ctx, mainNav, true);
                RectangleF volRect = VisualDesign.SystemVolumeRectFor(true, ctx.Dpi);
                using (var bmp = new Bitmap((int)volRect.Width + 24, (int)volRect.Height + 24, PixelFormat.Format32bppPArgb))
                using (var g = Graphics.FromImage(bmp))
                using (CompactRenderer.BeginClearTypeSurface(bmp, g)) {
                    g.Clear(isDark ? Color.FromArgb(14, 17, 23) : Color.FromArgb(236, 240, 246));
                    g.TranslateTransform(12, 12);
                    CompactRenderer.SystemVolume(g, new RectangleF(0, 0, volRect.Width, volRect.Height), ctx.Audio, isDark, new PanelFeedback { HoverAction = PopupPages.VolumeMixerEntryId }, true);
                    string file = Path.Combine(shotDir, "mixer-main-bar-" + themeTag + ".png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 800, "rendered main volume bar with mixer button: " + themeTag);
                }
            }

            // C) Empty active sessions state screenshot (dark) + LargeFont screenshot + Collapsed main bar screenshot
            var emptyAudio = makeReading(true);
            emptyAudio.AppSessions = new AudioAppSession[0];
            ctx.Audio = emptyAudio;
            var emptyNav = new PopupNavigation();
            emptyNav.Go(PopupPage.VolumeMixer, PopupPages.VolumeMixerEntryId);
            var emptyControls = PopupPages.Build(ctx, emptyNav, true);
            Check(emptyControls.Exists(delegate(PopupControl c) { return c.ActionKey == "mixer:empty" && c.Information; }),
                "empty VolumeMixer uses dedicated centered empty-state control");
            Size emptySz = PopupPages.SizeFor(emptyControls);
            using (var bmp = new Bitmap(emptySz.Width, emptySz.Height, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp))
            using (CompactRenderer.BeginClearTypeSurface(bmp, g)) {
                g.Clear(Color.FromArgb(14, 17, 23));
                PopupPages.Paint(g, ctx, emptyNav, emptyControls, true, -1, -1, -1);
                string file = Path.Combine(shotDir, "mixer-page-empty-dark.png");
                bmp.Save(file, ImageFormat.Png);
                Check(File.Exists(file) && new FileInfo(file).Length > 1000, "rendered empty VolumeMixer screenshot");
            }

            // C1b) Verify translucent surface safely falls back to grayscale AA without turning transparent pixels opaque,
            // and mismatched bitmap DPI (144 vs 96) blits 1:1 without overflowing sentinel translucent border.
            using (var transBmp = new Bitmap(160, 40, PixelFormat.Format32bppPArgb))
            using (var transG = Graphics.FromImage(transBmp))
            using (CompactRenderer.BeginClearTypeSurface(transBmp, transG)) {
                transG.Clear(Color.FromArgb(128, 30, 34, 42));
                CompactRenderer.DrawLabel(transG, "半透明防彩边测试", new RectangleF(4, 4, 152, 32), 12f, false, Color.White, StringAlignment.Near);
                Check(transBmp.GetPixel(155, 2).A == 128, "translucent background falls back safely without forcing opaque alpha block");
            }
            using (var dpiBmp = new Bitmap(180, 48, PixelFormat.Format32bppPArgb)) {
                dpiBmp.SetResolution(144f, 144f);
                using (var dpiG = Graphics.FromImage(dpiBmp))
                using (CompactRenderer.BeginClearTypeSurface(dpiBmp, dpiG)) {
                    dpiG.Clear(Color.FromArgb(128, 10, 20, 30));
                    using (var solid = new SolidBrush(Color.FromArgb(255, 31, 31, 31))) dpiG.FillRectangle(solid, 10, 10, 150, 28);
                    CompactRenderer.DrawLabel(dpiG, "DPI 1:1 边界防越界", new RectangleF(10, 10, 150, 28), 12f, false, Color.White, StringAlignment.Near);
                }
                Check(dpiBmp.GetPixel(9, 12).A == 128 && dpiBmp.GetPixel(161, 12).A == 128 && dpiBmp.GetPixel(20, 20).A == 255,
                    "ClearType 1:1 pixel blit under mismatched bitmap DPI never overwrites adjacent sentinel pixels");
            }
            // C1b2) Verify dominant-color masked ClearType hits rounded pill buttons (e.g. 96 DPI low-res) without corrupting corner borders
            using (var pillBmp = new Bitmap(96, 36, PixelFormat.Format32bppPArgb)) {
                int fallbackDraws = 0;
                CompactRenderer.TextRasterObserver = delegate { fallbackDraws++; };
                try {
                    using (var pillG = Graphics.FromImage(pillBmp))
                    using (CompactRenderer.BeginClearTypeSurface(pillBmp, pillG)) {
                        pillG.Clear(Color.FromArgb(255, 24, 28, 34));
                        var pillRect = new RectangleF(8, 5, 80, 26);
                        CompactRenderer.Fill(pillG, pillRect, Color.FromArgb(255, 58, 66, 78), 7f);
                        CompactRenderer.Outline(pillG, pillRect, Color.FromArgb(255, 110, 125, 145), 1f);
                        CompactRenderer.DrawLabel(pillG, "800", pillRect, 12f, true, Color.White, StringAlignment.Center);
                    }
                } finally {
                    CompactRenderer.TextRasterObserver = null;
                }
                // Corner outside rounded pill keeps outer card color (not overwritten by pill fill), and zero GDI+ fallback occurred
                Color outerCorner = pillBmp.GetPixel(8, 5);
                Check(fallbackDraws == 0 && outerCorner.R == 24 && outerCorner.G == 28 && outerCorner.B == 34 && outerCorner.A == 255,
                    "rounded pill button renders via dominant-color ClearType mask while preserving outer corner pixels");
            }
            // C1b3) Verify a 1px stripe crossing glyph strokes cleanly falls back to GDI+ (never drops stroke pixels)
            using (var stripeBmp = new Bitmap(96, 36, PixelFormat.Format32bppPArgb)) {
                int fallbackDraws = 0;
                CompactRenderer.TextRasterObserver = delegate { fallbackDraws++; };
                try {
                    using (var sg = Graphics.FromImage(stripeBmp))
                    using (CompactRenderer.BeginClearTypeSurface(stripeBmp, sg)) {
                        sg.Clear(Color.FromArgb(255, 40, 44, 52));
                        using (var line = new SolidBrush(Color.FromArgb(255, 80, 120, 180))) sg.FillRectangle(line, 0, 18, 96, 1);
                        CompactRenderer.DrawLabel(sg, "800", new RectangleF(8, 5, 80, 26), 12f, true, Color.White, StringAlignment.Center);
                    }
                } finally {
                    CompactRenderer.TextRasterObserver = null;
                }
                Check(fallbackDraws == 1, "glyph crossing non-dominant 1px stripe falls back to GDI+ without dropping strokes");
            }
            // C1b4) ClearTypePatchCache hit/pixel-exact replay for uniform and masked rounded-pill surfaces + Clear accounting
            ClearTypePatchCache.Clear();
            Check(ClearTypePatchCache.Count == 0 && ClearTypePatchCache.Bytes == 0,
                "ClearTypePatchCache.Clear releases all cached patches and resets byte accounting");
            using (var firstBmp = new Bitmap(96, 36, PixelFormat.Format32bppPArgb))
            using (var secondBmp = new Bitmap(96, 36, PixelFormat.Format32bppPArgb)) {
                using (var g1 = Graphics.FromImage(firstBmp))
                using (CompactRenderer.BeginClearTypeSurface(firstBmp, g1)) {
                    g1.Clear(Color.FromArgb(255, 30, 34, 42));
                    CompactRenderer.DrawLabel(g1, "ATK A9", new RectangleF(8, 6, 80, 24), 12f, true, Color.White, StringAlignment.Near);
                }
                int countAfterFirst = ClearTypePatchCache.Count;
                using (var g2 = Graphics.FromImage(secondBmp))
                using (CompactRenderer.BeginClearTypeSurface(secondBmp, g2)) {
                    g2.Clear(Color.FromArgb(255, 30, 34, 42));
                    CompactRenderer.DrawLabel(g2, "ATK A9", new RectangleF(8, 6, 80, 24), 12f, true, Color.White, StringAlignment.Near);
                }
                bool exactUniform = true;
                for (int y = 0; y < firstBmp.Height && exactUniform; y++) {
                    for (int x = 0; x < firstBmp.Width; x++) {
                        if (firstBmp.GetPixel(x, y).ToArgb() != secondBmp.GetPixel(x, y).ToArgb()) { exactUniform = false; break; }
                    }
                }
                Check(countAfterFirst == 1 && ClearTypePatchCache.Count == 1 && exactUniform,
                    "ClearTypePatchCache caches uniform patch once and replays pixel-identical output");
            }
            ClearTypePatchCache.Clear();
            using (var pillA = new Bitmap(96, 36, PixelFormat.Format32bppPArgb))
            using (var pillB = new Bitmap(96, 36, PixelFormat.Format32bppPArgb)) {
                Action<Bitmap> paintPill = delegate(Bitmap dst) {
                    using (var pg = Graphics.FromImage(dst))
                    using (CompactRenderer.BeginClearTypeSurface(dst, pg)) {
                        pg.Clear(Color.FromArgb(255, 24, 28, 34));
                        var pr = new RectangleF(8, 5, 80, 26);
                        CompactRenderer.Fill(pg, pr, Color.FromArgb(255, 58, 66, 78), 7f);
                        CompactRenderer.Outline(pg, pr, Color.FromArgb(255, 110, 125, 145), 1f);
                        CompactRenderer.DrawLabel(pg, "800", pr, 12f, true, Color.White, StringAlignment.Center);
                    }
                };
                paintPill(pillA);
                int countAfterMask = ClearTypePatchCache.Count;
                paintPill(pillB);
                bool exactMask = true;
                for (int y = 0; y < pillA.Height && exactMask; y++) {
                    for (int x = 0; x < pillA.Width; x++) {
                        if (pillA.GetPixel(x, y).ToArgb() != pillB.GetPixel(x, y).ToArgb()) { exactMask = false; break; }
                    }
                }
                Color outerA = pillA.GetPixel(8, 5);
                Check(countAfterMask == 1 && ClearTypePatchCache.Count == 1 && exactMask && outerA.R == 24 && outerA.G == 28 && outerA.B == 34,
                    "ClearTypePatchCache masked pill replay is pixel-identical and preserves outer rounded corners");
                int fallbackAfterWarm = 0;
                LabelRasterCache.Clear();
                CompactRenderer.TextRasterObserver = delegate { fallbackAfterWarm++; };
                try {
                    using (var stripeWarm = new Bitmap(96, 36, PixelFormat.Format32bppPArgb))
                    using (var sg = Graphics.FromImage(stripeWarm))
                    using (CompactRenderer.BeginClearTypeSurface(stripeWarm, sg)) {
                        sg.Clear(Color.FromArgb(255, 58, 66, 78));
                        using (var line = new SolidBrush(Color.FromArgb(255, 80, 120, 180))) sg.FillRectangle(line, 0, 18, 96, 1);
                        CompactRenderer.DrawLabel(sg, "800", new RectangleF(8, 5, 80, 26), 12f, true, Color.White, StringAlignment.Center);
                    }
                } finally {
                    CompactRenderer.TextRasterObserver = null;
                }
                Check(fallbackAfterWarm == 1,
                    "ClearTypePatchCache masked hit check still falls back to GDI+ when a 1px stripe crosses cached glyphs");
            }
            ClearTypePatchCache.Clear();
            Check(ClearTypePatchCache.Count == 0 && ClearTypePatchCache.Bytes == 0,
                "ClearTypePatchCache.Clear returns count and bytes to zero after masked entries");

            // C1c) Verify long app name + 2-digit session badge (x12) never overlaps title or percentage
            var edgeAudio = makeReading(true);
            edgeAudio.AppSessions = new[] {
                new AudioAppSession { Key = "k-zero", DisplayName = "QQ", VolumePercent = 0, Muted = false, Active = true, SessionCount = 2, EndpointId = "ep-headset" },
                new AudioAppSession { Key = "k-long", DisplayName = "Microsoft Edge 浏览器超长测试标题名称", VolumePercent = 100, Muted = false, Active = true, SessionCount = 12, EndpointId = "ep-headset" }
            };
            ctx.Audio = edgeAudio;
            var edgeNav = new PopupNavigation();
            edgeNav.Go(PopupPage.VolumeMixer, PopupPages.VolumeMixerEntryId);
            var edgeCtrls = PopupPages.Build(ctx, edgeNav, true);
            Size edgeSz = PopupPages.SizeFor(edgeCtrls);
            using (var bmp = new Bitmap((int)Math.Ceiling(edgeSz.Width * 1.25f), (int)Math.Ceiling(edgeSz.Height * 1.25f), PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp))
            using (CompactRenderer.BeginClearTypeSurface(bmp, g)) {
                g.Clear(Color.FromArgb(14, 17, 23));
                g.ScaleTransform(1.25f, 1.25f);
                DrawnLabel longTitleLbl = null, badgeLbl = null, pctLbl = null;
                CompactRenderer.LabelObserver = delegate(DrawnLabel lbl) {
                    if (lbl.Text == "Microsoft Edge 浏览器超长测试标题名称") longTitleLbl = lbl;
                    else if (lbl.Text == "×12") badgeLbl = lbl;
                    else if (lbl.Text == "100%") pctLbl = lbl;
                };
                try {
                    PopupPages.Paint(g, ctx, edgeNav, edgeCtrls, true, PopupPages.SessionSliderIdBase, -1, -1);
                } finally {
                    CompactRenderer.LabelObserver = null;
                }
                Check(longTitleLbl != null && badgeLbl != null && pctLbl != null
                    && badgeLbl.LogicalRect.Left >= longTitleLbl.LogicalRect.Right + 4f
                    && badgeLbl.LogicalRect.Right <= pctLbl.LogicalRect.Left - 1f,
                    "long app title + 2-digit session count badge maintain clean separation without overlap");
                string edgeFile = Path.Combine(shotDir, "mixer-page-edge-125-dark.png");
                bmp.Save(edgeFile, ImageFormat.Png);
            }

            // C2) LargeFont VolumeMixer screenshot (dark) & Collapsed main bar screenshot
            ctx.Audio = makeReading(true);
            var savedCfg = DeviceSettings.Current;
            try {
                DeviceSettings.UseTransientConfiguration(new AudioBindings { FontSize = "large", VolumeCollapsed = false });
                var largeNav = new PopupNavigation();
                largeNav.Go(PopupPage.VolumeMixer, PopupPages.VolumeMixerEntryId);
                var largeControls = PopupPages.Build(ctx, largeNav, true);
                Size largeSz = PopupPages.SizeFor(largeControls);
                Check(largeSz.Width == VisualDesign.PanelWidth && VisualDesign.LargeFont, "LargeFont setting applies to VolumeMixer panel width");
                using (var bmp = new Bitmap(largeSz.Width, largeSz.Height, PixelFormat.Format32bppPArgb))
                using (var g = Graphics.FromImage(bmp))
                using (CompactRenderer.BeginClearTypeSurface(bmp, g)) {
                    g.Clear(Color.FromArgb(14, 17, 23));
                    PopupPages.Paint(g, ctx, largeNav, largeControls, true, PopupPages.SessionSliderIdBase, -1, -1);
                    string file = Path.Combine(shotDir, "mixer-page-large-dark.png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 1500, "rendered LargeFont VolumeMixer screenshot");
                }
                DeviceSettings.UseTransientConfiguration(new AudioBindings { FontSize = "normal", VolumeCollapsed = true });
                var collapsedRect = new RectangleF(0, 0, VisualDesign.PanelWidth, VisualDesign.CurrentSystemVolumeHeight);
                Check(DeviceSettings.Current.VolumeCollapsed && collapsedRect.Height == 32, "Collapsed main bar uses 32px height");
                using (var bmp = new Bitmap((int)collapsedRect.Width + 24, (int)collapsedRect.Height + 24, PixelFormat.Format32bppPArgb))
                using (var g = Graphics.FromImage(bmp))
                using (CompactRenderer.BeginClearTypeSurface(bmp, g)) {
                    g.Clear(Color.FromArgb(14, 17, 23));
                    g.TranslateTransform(12, 12);
                    CompactRenderer.SystemVolume(g, collapsedRect, ctx.Audio, true, new PanelFeedback { HoverAction = PopupPages.VolumeMixerEntryId }, true);
                    string file = Path.Combine(shotDir, "mixer-main-bar-collapsed-dark.png");
                    bmp.Save(file, ImageFormat.Png);
                    Check(File.Exists(file) && new FileInfo(file).Length > 600, "rendered collapsed main volume bar with mixer hover");
                }
            } finally {
                DeviceSettings.UseTransientConfiguration(savedCfg);
            }

            // D) DesktopWidget expanded view showing Speaker + Headset + Mic + Mixer icon bar
            var expandedSz = expandedLayout.LogicalSize;
            using (var bmp = new Bitmap(expandedSz.Width + 24, expandedSz.Height + 24, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp)) {
                g.Clear(Color.FromArgb(14, 17, 23));
                g.TranslateTransform(12, 12);
                DesktopWidgetRenderer.Paint(g, expandedSz, widgetEntries, ThemePalette.Current(true), true, new DesktopWidgetSettings { BackgroundOpacityPercent = 92 }, true, false, false, widgetAudio, new DesktopWidgetExpandedHit { Kind = DesktopWidgetExpandedHitKind.AudioMixer, RowIndex = -1, StageIndex = -1 });
                string file = Path.Combine(shotDir, "widget-expanded-mixer-dark.png");
                bmp.Save(file, ImageFormat.Png);
                Check(File.Exists(file) && new FileInfo(file).Length > 1500, "rendered DesktopWidget expanded audio mixer bar screenshot");
            }
        } finally {
            ctx.Dispose();
        }
    }

    static void BrokerFailureNoSpinAndCrossSurfaceParity() {
        DeviceSettings.UseTransientConfiguration(new AudioBindings {
            Theme = "dark",
            DpiControlEnabled = true,
            VolumeCollapsed = false
        });

        // 1. UNC path icon lookup returns null immediately without SMB network stall
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Check(AppSessionIconCache.Get16(@"\\192.0.2.1\nonexistent_share\app.exe") == null, "UNC path icon lookup is skipped safely");
        Check(AppSessionIconCache.Get16("//192.0.2.1/nonexistent_share/app.exe") == null, "forward-slash UNC path icon lookup is skipped safely");
        Check(sw.ElapsedMilliseconds < 250, "UNC icon guard completes without network timeout");

        // 2. Slider hit-zone excludes top-row app title / badge area while accepting slider track band
        var sampleRow = new RectangleF(10f, 90f, 300f, 54f);
        var sampleTrack = PopupPages.AppSessionTrack(sampleRow);
        Check(!PopupPages.IsAppSessionSliderHit(sampleRow, new PointF(sampleRow.X + 72f, sampleRow.Y + 10f)),
            "clicking app title text above track does not trigger slider jump");
        Check(PopupPages.IsAppSessionSliderHit(sampleRow, new PointF(sampleTrack.Left + 36f, sampleTrack.Top + 3f)),
            "clicking slider track band triggers slider interaction");

        // 3. AudioBroker failure while VolumeMixer is open must NOT enter an infinite reconcile spin loop
        int failingCalls = 0;
        var failCtx = new TrayContext(
            false,
            delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 90, TimestampUtc = DateTime.UtcNow } }; },
            delegate(int stage) { return null; },
            delegate { return null; },
            delegate { return new AudioReading { Error = "read fallback failed", OperationSucceeded = false, TimestampUtc = DateTime.UtcNow }; },
            false,
            delegate(string t) { return new AudioReading { Error = "output failed", OperationSucceeded = false, TimestampUtc = DateTime.UtcNow }; },
            delegate(bool m) { return new AudioReading { Error = "mute failed", OperationSucceeded = false, TimestampUtc = DateTime.UtcNow }; },
            delegate(string ep, int v) { return new AudioReading { Error = "vol failed", OperationSucceeded = false, TimestampUtc = DateTime.UtcNow }; },
            null,
            delegate(AudioCommand cmd) {
                Interlocked.Increment(ref failingCalls);
                return new AudioReading {
                    Error = "broker unavailable",
                    OperationSucceeded = false,
                    AppSessionsLoaded = false,
                    TimestampUtc = DateTime.UtcNow
                };
            },
            null, null, null, null, false);
        try {
            failCtx.ShowVolumeMixerFromWidget();
            WaitUntil(delegate { return failingCalls >= 1 && !failCtx.IsAudioBusy; }, 1500);
            int afterSettle = failingCalls;
            var spinDeadline = DateTime.UtcNow.AddMilliseconds(220);
            while (DateTime.UtcNow < spinDeadline) {
                Application.DoEvents();
                Thread.Sleep(15);
            }
            Check(failingCalls == afterSettle && failingCalls <= 2,
                "failed session read with VolumeMixer open settles cleanly without spin loop (calls=" + failingCalls + ")");
        } finally {
            failCtx.Dispose();
        }

        // 4. SelectAudioOutput barrier clears stale pendingSessionOps and reloads new endpoint sessions;
        //    also verify Tray menu & Control Center AudioBindingsCard expose VolumeMixer entries + DpiControlToggleId coexistence
        var holdGate = new ManualResetEventSlim(true);
        string currentEp = "ep-headset";
        int staleSessionWrites = 0;
        int speakerSessionReads = 0;
        Func<bool, AudioReading> buildEpReading = delegate(bool withSessions) {
            var r = new AudioReading {
                ActiveOutput = currentEp == "ep-speaker" ? "speaker" : "headset",
                SpeakerAvailable = true,
                HeadsetAvailable = true,
                MicrophoneAvailable = true,
                MicrophoneMuted = false,
                SpeakerId = "ep-speaker",
                HeadsetId = "ep-headset",
                MicrophoneId = "ep-mic",
                SpeakerName = "Edifier 桌面音箱",
                HeadsetName = "ROG Pelta",
                VolumeEndpointId = currentEp,
                OutputVolumePercent = 66,
                OperationSucceeded = true,
                TimestampUtc = DateTime.UtcNow
            };
            if (withSessions) {
                r.AppSessionsLoaded = true;
                r.AppSessions = new[] {
                    new AudioAppSession { Key = "exe:c:\\apps\\spotify.exe", DisplayName = "Spotify", VolumePercent = 80, Active = true, SessionCount = 1, EndpointId = currentEp }
                };
            }
            return r;
        };

        var barrierCtx = new TrayContext(
            false,
            delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 80, TimestampUtc = DateTime.UtcNow } }; },
            delegate(int stage) { return null; },
            delegate { return null; },
            delegate { return buildEpReading(false); },
            false,
            delegate(string t) { currentEp = t == "speaker" ? "ep-speaker" : "ep-headset"; return buildEpReading(false); },
            delegate(bool m) { return buildEpReading(false); },
            delegate(string ep, int v) { return buildEpReading(false); },
            null,
            delegate(AudioCommand cmd) {
                holdGate.Wait(2000);
                if (cmd.Operation == "session-volume") {
                    Interlocked.Increment(ref staleSessionWrites);
                    return buildEpReading(true);
                }
                if (cmd.Operation == "output") {
                    currentEp = cmd.Target == "speaker" ? "ep-speaker" : "ep-headset";
                    return buildEpReading(false);
                }
                if (cmd.Operation == "read" && cmd.IncludeSessions && currentEp == "ep-speaker") {
                    Interlocked.Increment(ref speakerSessionReads);
                }
                return buildEpReading(cmd.IncludeSessions);
            },
            null, null, null, null, false);
        try {
            barrierCtx.Audio = buildEpReading(true);
            barrierCtx.ShowVolumeMixerFromWidget();
            WaitUntil(delegate { return !barrierCtx.IsAudioBusy; }, 1500);

            // Hold worker in-flight on a refresh, queue a session-volume on ep-headset, then switch output to speaker
            holdGate.Reset();
            barrierCtx.RefreshAudioSessions();
            Thread.Sleep(30);
            barrierCtx.SelectAppSessionVolume("ep-headset", "exe:c:\\apps\\spotify.exe", 15);
            barrierCtx.SelectAudioOutput("speaker");
            holdGate.Set();

            WaitUntil(delegate {
                return !barrierCtx.IsAudioBusy && currentEp == "ep-speaker" && speakerSessionReads >= 1
                    && barrierCtx.Audio != null && barrierCtx.Audio.AppSessionsLoaded && barrierCtx.Audio.VolumeEndpointId == "ep-speaker";
            }, 2500);
            Check(staleSessionWrites == 0, "SelectAudioOutput barrier drops queued session writes targeting previous output endpoint");
            Check(speakerSessionReads >= 1 && barrierCtx.Audio.AppSessionsLoaded && barrierCtx.Audio.AppSessions[0].EndpointId == "ep-speaker",
                "switching output while VolumeMixer is open automatically reloads active sessions for new output");

            // Check Tray context menu shortcut
            var trayField = typeof(TrayContext).GetField("tray", BindingFlags.NonPublic | BindingFlags.Instance);
            var notifyIcon = (NotifyIcon)trayField.GetValue(barrierCtx);
            Check(notifyIcon != null && notifyIcon.ContextMenuStrip != null
                && notifyIcon.ContextMenuStrip.Items.Find("TrayVolumeMixerMenuItem", false).Length == 1,
                "System tray right-click menu exposes direct TrayVolumeMixerMenuItem shortcut");

            // Check More page exposes VolumeMixerEntryId (242) and Control Center Settings exposes DpiControlSettingRow
            var moreNav = new PopupNavigation { VisibleChoices = 20, MaximumHeight = 2000 };
            moreNav.Go(PopupPage.More, 1);
            var moreCtrls = PopupPages.Build(barrierCtx, moreNav, true);
            Check(PopupPages.VolumeMixerEntryId == 242
                && moreCtrls.Exists(delegate(PopupControl c) { return c.Id == PopupPages.VolumeMixerEntryId; }),
                "More page exposes direct VolumeMixerEntryId (242) shortcut");

            // Check Control Center Settings AudioBindingsCard exposes AudioVolumeMixerRow, AudioOpenVolumeMixerButton & DpiControlSettingRow
            using (var cc = new ControlCenterForm(barrierCtx, ControlCenterPage.Settings, null, null)) {
                cc.Show();
                Application.DoEvents();
                Check(cc.Controls.Find("AudioVolumeMixerRow", true).Length == 1
                    && cc.Controls.Find("AudioOpenVolumeMixerButton", true).Length == 1
                    && cc.Controls.Find("DpiControlSettingRow", true).Length == 1,
                    "Control Center Settings exposes Volume Mixer row, open button, and DPI control toggle");
            }
        } finally {
            holdGate.Set();
            barrierCtx.Dispose();
        }
    }

    static void FakeBroker() {
        using (var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
        using (var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true }) {
            string line;
            while ((line = AppRuntime.ReadLineBounded(input, 131072)) != null) {
                var command = AudioBrokerClient.Decode<AudioCommand>(line);
                if (command == null || command.Operation == "exit") break;
                bool cleanUtf8 = (command.SessionKey ?? "").IndexOf('\uFFFD') < 0 && (command.Endpoint ?? "").IndexOf('\uFFFD') < 0;
                var reading = new AudioReading {
                    VolumeEndpointId = command.Endpoint ?? "ep-default",
                    OutputVolumePercent = command.Percent,
                    AppSessionsLoaded = command.IncludeSessions,
                    AppSessions = new[] {
                        new AudioAppSession {
                            Key = command.SessionKey ?? "",
                            DisplayName = command.Operation ?? "",
                            VolumePercent = command.Percent,
                            Muted = command.Mute,
                            Active = true,
                            SessionCount = 1,
                            EndpointId = command.Endpoint ?? ""
                        }
                    },
                    OperationSucceeded = cleanUtf8,
                    Error = cleanUtf8 ? null : ("UTF-8 mojibake detected: " + command.SessionKey),
                    TimestampUtc = DateTime.UtcNow
                };
                output.WriteLine(AudioBrokerClient.Encode(new AudioResponse { Id = command.Id, Reading = reading }));
            }
        }
    }

    static void ChinesePathBrokerEncodingPathFallbackDisambiguationAndLiveRefresh() {
        // 1. Real child-process --audio-broker UTF-8 StandardInput round-trip (regression for CP936 GBK mojibake on Chinese Windows paths)
        string chineseSessionKey = @"exe:c:\users\王小明_测试\appdata\local\quark\application\quark.exe";
        string chineseEndpoint = "ep-扬声器-中文端点";
        using (var broker = new AudioBrokerClient(Assembly.GetExecutingAssembly().Location, 3000)) {
            var r1 = broker.Query(new AudioCommand {
                Operation = "session-volume",
                Endpoint = chineseEndpoint,
                SessionKey = chineseSessionKey,
                Percent = 36,
                IncludeSessions = true
            });
            Check(r1 != null && r1.OperationSucceeded && r1.AppSessions != null && r1.AppSessions.Length == 1
                && r1.AppSessions[0].Key == chineseSessionKey
                && r1.VolumeEndpointId == chineseEndpoint
                && r1.AppSessions[0].VolumePercent == 36,
                "first broker stdin line preserves non-ASCII Chinese SessionKey without UTF-8 BOM or CP936 mojibake: " + (r1 == null ? "null" : r1.Error));

            var r2 = broker.Query(new AudioCommand {
                Operation = "session-mute",
                Endpoint = chineseEndpoint,
                SessionKey = chineseSessionKey,
                Mute = true,
                IncludeSessions = true
            });
            Check(r2 != null && r2.OperationSucceeded && r2.AppSessions[0].Key == chineseSessionKey && r2.AppSessions[0].Muted,
                "subsequent broker stdin commands continue preserving Chinese SessionKey cleanly");
        }

        // 2. Elevated / NT AUTHORITY\SYSTEM executable path fallback (IconPath + SessionIdentifier HarddiskVolume mapping)
        Check(AudioControl.ExtractExePathFromIconPath(@"D:\Program Files\Netease\GameViewer\bin\GameViewerServer.exe")
            == @"D:\Program Files\Netease\GameViewer\bin\GameViewerServer.exe",
            "plain .exe IconPath resolves directly");
        Check(AudioControl.ExtractExePathFromIconPath("\"C:\\Program Files\\Apps\\Helper.exe\", -101")
            == @"C:\Program Files\Apps\Helper.exe",
            "quoted .exe IconPath with negative resource index strips index and quotes");
        Check(AudioControl.ExtractExePathFromIconPath("\"C:\\Program Files\\Apps\\Helper.exe,-101\"")
            == @"C:\Program Files\Apps\Helper.exe",
            "outer-quoted .exe,-index IconPath strips outer quotes and resource index");
        Check(AudioControl.ExtractExePathFromIconPath(@"@%SystemRoot%\System32\AudioSrv.Dll,-203") == "",
            "@indirect dll resource IconPath is rejected as executable path");
        Check(AudioControl.ExtractExePathFromIconPath(@"C:\Windows\System32\shell32.dll,-50") == "",
            "non-.exe dll IconPath is rejected");
        Check(AudioControl.ExtractExePathFromIconPath(@"\\192.0.2.1\share\remote.exe") == "",
            "UNC IconPath is rejected so icon extraction never blocks on SMB");

        var volMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { @"\Device\HarddiskVolume3", "D:" },
            { @"\Device\HarddiskVolume1", "C:" }
        };
        string uuSessionId = @"{0.0.0.00000000}.{25ffd615-3159-4bc5-8cb7-b8401a0b75bf}|\Device\HarddiskVolume3\Program Files\Netease\GameViewer\bin\GameViewerServer.exe%b{00000000-0000-0000-0000-000000000000}";
        Check(AudioControl.ExtractExePathFromSessionIdentifier(uuSessionId, volMap)
            == @"D:\Program Files\Netease\GameViewer\bin\GameViewerServer.exe",
            "WASAPI SessionIdentifier maps \\Device\\HarddiskVolumeN path to drive-letter .exe path");
        Check(AudioControl.ExtractExePathFromSessionIdentifier(@"{0.0.0.00000000}.{25ffd615-3159-4bc5-8cb7-b8401a0b75bf}|#", volMap) == "",
            "system-sounds SessionIdentifier (#) resolves to empty path");
        Check(AudioControl.ResolveSessionExecutablePath("", "", uuSessionId, volMap)
            == @"D:\Program Files\Netease\GameViewer\bin\GameViewerServer.exe",
            "ResolveSessionExecutablePath falls back from empty OpenProcess path to SessionIdentifier when IconPath is empty");
        Check(AudioControl.ResolveSessionExecutablePath(@"C:\Direct\App.exe", @"D:\Other\Icon.exe", uuSessionId, volMap)
            == @"C:\Direct\App.exe",
            "ResolveSessionExecutablePath prefers direct OpenProcess path when readable");

        // 3. Plan A: Duplicate DisplayName disambiguation across distinct .exe binaries WITHOUT merging independent volumes!
        var uuRaw = new List<RawAudioSession> {
            new RawAudioSession {
                ProcessId = 27836,
                ExecutablePath = @"D:\Program Files\Netease\GameViewer\bin\GameViewer.exe",
                RawDisplayName = "网易UU远程",
                FileDescription = "网易UU远程",
                VolumePercent = 0,
                Muted = false,
                Active = true
            },
            new RawAudioSession {
                ProcessId = 60968,
                ExecutablePath = @"D:\Program Files\Netease\GameViewer\bin\GameViewerServer.exe",
                RawDisplayName = "网易UU远程",
                FileDescription = "网易UU远程服务",
                VolumePercent = 100,
                Muted = false,
                Active = true
            }
        };
        var uuGrouped = AudioControl.AggregateActiveSessions(uuRaw, "ep-speaker");
        Check(uuGrouped.Length == 2, "client and service .exe sessions stay independent rows rather than overwriting 0% anti-echo with 100%");
        var uuClient = Array.Find(uuGrouped, delegate(AudioAppSession s) { return s.DisplayName == "网易UU远程"; });
        var uuService = Array.Find(uuGrouped, delegate(AudioAppSession s) { return s.DisplayName == "网易UU远程服务"; });
        Check(uuClient != null && uuClient.VolumePercent == 0 && uuClient.ExecutablePath.EndsWith("GameViewer.exe", StringComparison.OrdinalIgnoreCase)
            && uuService != null && uuService.VolumePercent == 100 && uuService.ExecutablePath.EndsWith("GameViewerServer.exe", StringComparison.OrdinalIgnoreCase),
            "colliding RawDisplayName upgrades service row to distinct FileDescription while preserving both executable icons and volumes");

        var sameDescRaw = new List<RawAudioSession> {
            new RawAudioSession { ProcessId = 501, ExecutablePath = @"C:\Tools\accel.exe", RawDisplayName = "极速加速器", FileDescription = "极速加速器", VolumePercent = 50, Active = true },
            new RawAudioSession { ProcessId = 502, ExecutablePath = @"C:\Tools\accel_daemon.exe", RawDisplayName = "极速加速器", FileDescription = "极速加速器", VolumePercent = 100, Active = true }
        };
        var sameDescGrouped = AudioControl.AggregateActiveSessions(sameDescRaw, "ep-speaker");
        Check(sameDescGrouped.Length == 2
            && Array.Exists(sameDescGrouped, delegate(AudioAppSession s) { return s.DisplayName == "极速加速器 (accel)"; })
            && Array.Exists(sameDescGrouped, delegate(AudioAppSession s) { return s.DisplayName == "极速加速器 (accel_daemon)"; }),
            "when both RawDisplayName and FileDescription collide across distinct .exe files, executable stem disambiguates cleanly");

        var sameStemDiffDirRaw = new List<RawAudioSession> {
            new RawAudioSession { ProcessId = 701, ExecutablePath = @"C:\v1\app.exe", RawDisplayName = "超长同名客户端名称测试一二三四五六七八九十甲乙丙丁戊己庚辛壬癸子丑寅卯辰巳午未申酉戌亥", FileDescription = "", VolumePercent = 40, Active = true },
            new RawAudioSession { ProcessId = 702, ExecutablePath = @"D:\v2\app.exe", RawDisplayName = "超长同名客户端名称测试一二三四五六七八九十甲乙丙丁戊己庚辛壬癸子丑寅卯辰巳午未申酉戌亥", FileDescription = "", VolumePercent = 80, Active = true }
        };
        var sameStemGrouped = AudioControl.AggregateActiveSessions(sameStemDiffDirRaw, "ep-speaker");
        Check(sameStemGrouped.Length == 2 && sameStemGrouped[0].DisplayName != sameStemGrouped[1].DisplayName
            && Array.Exists(sameStemGrouped, delegate(AudioAppSession s) { return s.DisplayName.EndsWith("(#701)", StringComparison.Ordinal); })
            && Array.Exists(sameStemGrouped, delegate(AudioAppSession s) { return s.DisplayName.EndsWith("(#702)", StringComparison.Ordinal); }),
            "same exe filename in distinct directories with 48-char title falls back to #pid without truncating off qualifier");

        // 4. Soft SessionNotice (matched==0 when app stops mid-action) + Live active-session refresh while VolumeMixer is open
        int dynamicAppCount = 1;
        int includeSessionsReadCount = 0;
        int plainReadCount = 0;
        Func<bool, AudioReading> buildLive = delegate(bool includeSessions) {
            var r = new AudioReading {
                ActiveOutput = "speaker",
                SpeakerAvailable = true,
                SpeakerId = "ep-speaker",
                SpeakerName = "Realtek 扬声器",
                VolumeEndpointId = "ep-speaker",
                OutputVolumePercent = 50,
                OperationSucceeded = true,
                TimestampUtc = DateTime.UtcNow
            };
            if (includeSessions) {
                r.AppSessionsLoaded = true;
                var list = new List<AudioAppSession> {
                    new AudioAppSession { Key = @"exe:c:\apps\quark.exe", DisplayName = "Quark", VolumePercent = 80, Active = true, SessionCount = 1, EndpointId = "ep-speaker" }
                };
                if (dynamicAppCount >= 2) {
                    list.Add(new AudioAppSession { Key = @"exe:c:\apps\wechatappex.exe", DisplayName = "WeChatAppEx", VolumePercent = 100, Active = true, SessionCount = 1, EndpointId = "ep-speaker" });
                }
                r.AppSessions = list.ToArray();
            }
            return r;
        };

        var liveCtx = new TrayContext(
            false,
            delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 95, TimestampUtc = DateTime.UtcNow } }; },
            delegate(int stage) { return null; },
            delegate { return null; },
            delegate { Interlocked.Increment(ref plainReadCount); return buildLive(false); },
            false,
            delegate(string t) { return buildLive(false); },
            delegate(bool m) { return buildLive(false); },
            delegate(string ep, int v) { return buildLive(false); },
            null,
            delegate(AudioCommand cmd) {
                if (cmd.Operation == "read") {
                    if (cmd.IncludeSessions) Interlocked.Increment(ref includeSessionsReadCount);
                    else Interlocked.Increment(ref plainReadCount);
                    return buildLive(cmd.IncludeSessions);
                }
                if (cmd.Operation == "session-volume" && cmd.SessionKey == @"exe:c:\apps\vanished.exe") {
                    var after = buildLive(true);
                    after.SessionNotice = "该应用刚停止发声，列表已刷新。";
                    after.OperationSucceeded = true;
                    return after;
                }
                return buildLive(cmd.IncludeSessions);
            },
            null, null, null, null, false);

        try {
            liveCtx.Audio = buildLive(false);
            liveCtx.ShowVolumeMixerFromWidget();
            WaitUntil(delegate { return !liveCtx.IsAudioBusy && liveCtx.Audio.AppSessionsLoaded && liveCtx.Audio.AppSessions.Length == 1; }, 2000);

            // 4a. App stops right before session-volume: soft SessionNotice appears ONLY on VolumeMixer, AudioBlocked stays false, Main Panel AudioFailure stays null!
            liveCtx.SelectAppSessionVolume("ep-speaker", @"exe:c:\apps\vanished.exe", 40);
            WaitUntil(delegate { return !liveCtx.IsAudioBusy && liveCtx.GetFeedback().SessionNotice == "该应用刚停止发声，列表已刷新。"; }, 2000);
            var fb = liveCtx.GetFeedback();
            Check(!fb.AudioBlocked && String.IsNullOrEmpty(fb.AudioFailure) && fb.SessionNotice == "该应用刚停止发声，列表已刷新。",
                "stopped app produces non-blocking SessionNotice without tripping AudioBlocked or leaking red AudioFailure to Main Panel");

            // Render VolumeMixer & Verify footer shows soft SessionNotice (non-error)
            var mixerNav = new PopupNavigation();
            mixerNav.Go(PopupPage.VolumeMixer, PopupPages.VolumeMixerEntryId);
            var mixerCtrls = PopupPages.Build(liveCtx, mixerNav, true);
            Size mixerSz = PopupPages.SizeFor(mixerCtrls);
            DrawnLabel softNoticeLbl = null;
            using (var bmp = new Bitmap(mixerSz.Width, mixerSz.Height, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp)) {
                CompactRenderer.LabelObserver = delegate(DrawnLabel lbl) {
                    if (lbl.Text == "该应用刚停止发声，列表已刷新。") softNoticeLbl = lbl;
                };
                try {
                    PopupPages.Paint(g, liveCtx, mixerNav, mixerCtrls, true, -1, -1, -1);
                } finally {
                    CompactRenderer.LabelObserver = null;
                }
            }
            Check(softNoticeLbl != null, "VolumeMixer footer displays soft SessionNotice text cleanly");

            // 4b. While VolumeMixer stays open, a second app (WeChatAppEx / QQ音乐小程序) starts playing; RefreshAudioDevices (RequestAudioRead) includes sessions!
            int beforeInc = includeSessionsReadCount;
            dynamicAppCount = 2;
            liveCtx.RefreshAudioDevices();
            WaitUntil(delegate { return !liveCtx.IsAudioBusy && includeSessionsReadCount > beforeInc && liveCtx.Audio.AppSessions.Length == 2; }, 2000);
            Check(liveCtx.Audio.AppSessions.Length == 2,
                "background/forced RequestAudioRead refreshes active sessions automatically while VolumeMixer is open");

            // 4c. Once popup closes / navigates away from VolumeMixer, RequestAudioRead goes back to plain read (IncludeSessions=false)
            var detailsField = typeof(TrayContext).GetField("details", BindingFlags.NonPublic | BindingFlags.Instance);
            var detailsForm = (Form)detailsField.GetValue(liveCtx);
            if (detailsForm != null && !detailsForm.IsDisposed) detailsForm.Hide();
            var navField = detailsForm.GetType().GetField("navigation", BindingFlags.NonPublic | BindingFlags.Instance);
            var realNav = (PopupNavigation)navField.GetValue(detailsForm);
            realNav.Reset();
            int incBeforeClosed = includeSessionsReadCount;
            int plainBeforeClosed = plainReadCount;
            liveCtx.RefreshAudioDevices();
            WaitUntil(delegate { return !liveCtx.IsAudioBusy && plainReadCount > plainBeforeClosed; }, 2000);
            Check(includeSessionsReadCount == incBeforeClosed,
                "once VolumeMixer is closed, RequestAudioRead returns to zero-session-overhead plain audio reads");
        } finally {
            liveCtx.Dispose();
        }
    }

    static void PerAppAudioRoutingEndToEnd() {
        // 1. Pure token format/unpack & label helpers
        string epSpk = "{0.0.0.00000000}.{11111111-1111-1111-1111-111111111111}";
        string epHst = "{0.0.0.00000000}.{22222222-2222-2222-2222-222222222222}";
        string epUsb = "{0.0.0.00000000}.{33333333-3333-3333-3333-333333333333}";
        string token = AppAudioPolicy.FormatRenderEndpointToken(epHst);
        Check(token == AppAudioPolicy.MmDevApiPrefix + epHst + AppAudioPolicy.RenderInterfaceSuffix,
            "#1984: FormatRenderEndpointToken produces exact SWD#MMDEVAPI render device interface token");
        Check(AppAudioPolicy.UnpackRenderEndpointToken(token) == epHst,
            "#1984: UnpackRenderEndpointToken round-trips render token back to endpoint ID");
        Check(AppAudioPolicy.FormatRenderEndpointToken("bad\nid") == "",
            "#1984: FormatRenderEndpointToken rejects control characters");

        var sampleReading = new AudioReading {
            ActiveOutput = "speaker",
            SpeakerAvailable = true, HeadsetAvailable = true,
            SpeakerId = epSpk, SpeakerName = "扬声器 (Realtek Audio)",
            HeadsetId = epHst, HeadsetName = "耳机 (HECATE G4 S)",
            VolumeEndpointId = epSpk, OutputVolumePercent = 66,
            Devices = new[] {
                new AudioDeviceChoice { Id = epSpk, Name = "扬声器 (Realtek Audio)", Flow = 0, FormFactor = 1 },
                new AudioDeviceChoice { Id = epHst, Name = "耳机 (HECATE G4 S)", Flow = 0, FormFactor = 5 },
                new AudioDeviceChoice { Id = epUsb, Name = "USB Audio (Desk DAC)", Flow = 0, FormFactor = 1 },
                new AudioDeviceChoice { Id = "mic-1", Name = "麦克风", Flow = 1, FormFactor = 4 }
            }
        };
        Check(AppAudioPolicy.ActiveRenderDevices(sampleReading).Length == 3,
            "#1984: ActiveRenderDevices returns active Flow=0 render endpoints only");
        Check(AppAudioPolicy.ShortEndpointLabel(null, epHst, sampleReading) == "耳机",
            "#1984: ShortEndpointLabel maps bound headset endpoint to 耳机");
        Check(AppAudioPolicy.ShortEndpointLabel(null, epSpk, sampleReading) == "扬声器",
            "#1984: ShortEndpointLabel maps bound speaker endpoint to 扬声器");
        Check(AppAudioPolicy.ShortEndpointLabel(null, epUsb, sampleReading) == "USB Audio",
            "#1984: ShortEndpointLabel extracts clean short prefix for arbitrary sound card");
        Check(AppAudioPolicy.ShortEndpointLabel(null, "", sampleReading) == "默认",
            "#1984: empty routed endpoint maps to 默认");

        // 2. AudioCommand & AudioAppSession JSON round-trip + ProcessIds aggregation
        var raw = new List<RawAudioSession> {
            new RawAudioSession { ProcessId = 4001, ExecutablePath = @"D:\Games\Valorant.exe", FileDescription = "Valorant", VolumePercent = 80, Muted = false, Active = true },
            new RawAudioSession { ProcessId = 4002, ExecutablePath = @"D:\Games\Valorant.exe", FileDescription = "Valorant", VolumePercent = 60, Muted = false, Active = true }
        };
        var agg = AudioControl.AggregateActiveSessions(raw, epHst);
        Check(agg.Length == 1 && agg[0].ProcessIds != null && agg[0].ProcessIds.Length == 2 && agg[0].ProcessIds[0] == 4001 && agg[0].ProcessIds[1] == 4002,
            "#1984: AggregateActiveSessions collects deduped ProcessIds for multi-process app routing");

        var routeCmd = new AudioCommand { Operation = "session-route", Endpoint = epSpk, SessionKey = agg[0].Key, TargetEndpoint = epHst, IncludeSessions = true };
        var routeCmdBack = AudioBrokerClient.Decode<AudioCommand>(AudioBrokerClient.Encode(routeCmd));
        Check(routeCmdBack != null && routeCmdBack.Operation == "session-route" && routeCmdBack.TargetEndpoint == epHst && routeCmdBack.SessionKey == agg[0].Key,
            "#1984: AudioCommand round-trips session-route TargetEndpoint through broker JSON codec");

        // 3. DeviceSettings AppAudioRoutes persistence & XML type guard
        string cfgPath = Path.Combine(outputDir, "app-audio-routes-settings.json");
        var cfg = new AudioBindings();
        cfg.SetAppAudioRoute(agg[0].Key, epHst);
        DeviceSettings.SaveBindings(cfgPath, cfg);
        var reloaded = DeviceSettings.LoadBindings(cfgPath);
        Check(reloaded.AppAudioRouteFor(agg[0].Key) == epHst && reloaded.Clone().AppAudioRouteFor(agg[0].Key) == epHst,
            "#1984: AppAudioRoutes persists across SaveBindings/LoadBindings and Clone");
        File.WriteAllText(cfgPath, "{\"SchemaVersion\":1,\"AppAudioRoutes\":\"bad-type\"}");
        Check(DeviceSettings.LoadBindings(cfgPath).AppAudioRoutes.Count == 0,
            "#1984: malformed AppAudioRoutes JSON value is stripped safely without losing settings");

        // 4. VolumeMixer UI renders clickable route pills & SelectAppSessionOutput dispatches session-route and adjusts non-default endpoint volume
        DeviceSettings.UseTransientConfiguration(new AudioBindings { Theme = "dark", ThemeStyle = "graphite" });
        string currentGameEp = epSpk;
        string currentGameRoute = "";
        int currentGameVol = 75;
        int routeCalls = 0;
        int secondaryVolCalls = 0;
        string lastTargetEp = null;

        Func<bool, AudioReading> makeMultiEpReading = delegate(bool includeSessions) {
            var r = new AudioReading {
                ActiveOutput = "speaker",
                SpeakerAvailable = true, HeadsetAvailable = true, MicrophoneAvailable = true, MicrophoneMuted = false,
                SpeakerId = epSpk, SpeakerName = "扬声器 (Realtek Audio)",
                HeadsetId = epHst, HeadsetName = "耳机 (HECATE G4 S)",
                ConsoleOutputId = epSpk, MultimediaOutputId = epSpk, VolumeEndpointId = epSpk,
                OutputVolumePercent = 65, OperationSucceeded = true, TimestampUtc = DateTime.UtcNow,
                Devices = sampleReading.Devices
            };
            if (includeSessions) {
                r.AppSessionsLoaded = true;
                r.AppSessions = new[] {
                    new AudioAppSession { Key = "exe:d:\\games\\valorant.exe", DisplayName = "Valorant", ExecutablePath = @"D:\Games\Valorant.exe", VolumePercent = currentGameVol, Muted = false, Active = true, SessionCount = 1, EndpointId = currentGameEp, EndpointName = currentGameEp == epHst ? "耳机 (HECATE G4 S)" : "扬声器 (Realtek Audio)", RoutedEndpointId = currentGameRoute, ProcessIds = new uint[] { 4001 } },
                    new AudioAppSession { Key = "exe:d:\\music\\cloudmusic.exe", DisplayName = "网易云音乐", ExecutablePath = @"D:\Music\cloudmusic.exe", VolumePercent = 50, Muted = false, Active = true, SessionCount = 1, EndpointId = epSpk, EndpointName = "扬声器 (Realtek Audio)", RoutedEndpointId = "", ProcessIds = new uint[] { 5001 } }
                };
            }
            return r;
        };

        var ctx = new TrayContext(
            false,
            delegate(bool inc) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 88, TimestampUtc = DateTime.UtcNow } }; },
            null,
            delegate { return new HeadsetReading { Connected = true, Percent = 90, TimestampUtc = DateTime.UtcNow }; },
            delegate { return makeMultiEpReading(false); },
            false,
            null, null, null, null,
            delegate(AudioCommand cmd) {
                if (cmd.Operation == "session-route") {
                    routeCalls++;
                    lastTargetEp = cmd.TargetEndpoint;
                    currentGameRoute = cmd.TargetEndpoint ?? "";
                    currentGameEp = String.IsNullOrEmpty(currentGameRoute) ? epSpk : currentGameRoute;
                    var r = makeMultiEpReading(true);
                    r.SessionNotice = String.IsNullOrEmpty(currentGameRoute) ? "已恢复该应用跟随系统默认输出。" : "已将该应用输出切换至 耳机 (HECATE G4 S)。";
                    return r;
                }
                if (cmd.Operation == "session-volume" && AudioControl.SameId(cmd.Endpoint, epHst)) {
                    secondaryVolCalls++;
                    currentGameVol = cmd.Percent;
                    return makeMultiEpReading(true);
                }
                return makeMultiEpReading(cmd.IncludeSessions);
            },
            null, null, null, null, false);
        try {
            ctx.RefreshAudioSessions();
            WaitUntil(delegate { return !ctx.IsAudioBusy && ctx.Audio != null && ctx.Audio.AppSessionsLoaded; }, 2000);

            var nav = new PopupNavigation();
            nav.Go(PopupPage.VolumeMixer, PopupPages.VolumeMixerEntryId);
            var ctrls = PopupPages.Build(ctx, nav, true);
            var routeCtrl = ctrls.Find(delegate(PopupControl c) { return c.Id >= PopupPages.SessionRouteIdBase && c.Id < PopupPages.SessionRouteIdBase + 64 && c.SessionKey == "exe:d:\\games\\valorant.exe"; });
            Check(routeCtrl != null && routeCtrl.SessionRouteLabel == "默认",
                "#1984: VolumeMixer exposes clickable route pill showing 默认 before custom routing");

            // Route game to Headset while system default remains Speaker
            ctx.SelectAppSessionOutput(epSpk, "exe:d:\\games\\valorant.exe", epHst);
            WaitUntil(delegate { return !ctx.IsAudioBusy && routeCalls == 1; }, 2000);
            Check(routeCalls == 1 && lastTargetEp == epHst, "#1984: SelectAppSessionOutput dispatches session-route with headset endpoint ID");
            Check(DeviceSettings.Current.AppAudioRouteFor("exe:d:\\games\\valorant.exe") == epHst, "#1984: SelectAppSessionOutput persists route rule in DeviceSettings");

            var ctrlsAfter = PopupPages.Build(ctx, nav, true);
            var routedPill = ctrlsAfter.Find(delegate(PopupControl c) { return c.Id >= PopupPages.SessionRouteIdBase && c.Id < PopupPages.SessionRouteIdBase + 64 && c.SessionKey == "exe:d:\\games\\valorant.exe"; });
            Check(routedPill != null && routedPill.SessionRouteLabel == "耳机" && routedPill.SessionRoutedEndpointId == epHst,
                "#1984: VolumeMixer route pill updates to 耳机 after routing");

            // Paint routed VolumeMixer row cleanly without exceptions
            Size sz = PopupPages.SizeFor(ctrlsAfter);
            using (var bmp = new Bitmap(sz.Width, sz.Height, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp)) {
                PopupPages.Paint(g, ctx, nav, ctrlsAfter, true, routedPill.Id, -1, -1);
            }

            // Adjust volume of the game now playing on secondary (non-default) headset endpoint
            ctx.SelectAppSessionVolume(epHst, "exe:d:\\games\\valorant.exe", 42);
            WaitUntil(delegate { return !ctx.IsAudioBusy && secondaryVolCalls == 1; }, 2000);
            Check(secondaryVolCalls == 1 && currentGameVol == 42,
                "#1984: routed app on secondary render endpoint can still be volume-controlled while system default stays on speaker");

            // Reset route back to system default
            ctx.SelectAppSessionOutput(epHst, "exe:d:\\games\\valorant.exe", null);
            WaitUntil(delegate { return !ctx.IsAudioBusy && routeCalls == 2; }, 2000);
            Check(lastTargetEp == null && DeviceSettings.Current.AppAudioRouteFor("exe:d:\\games\\valorant.exe") == null,
                "#1984: resetting app route to system default clears persisted rule cleanly");
        } finally {
            ctx.Dispose();
        }
    }

    static void InlineMainPanelAppVolumeAndControls() {
        string cfgPath = Path.Combine(outputDir, "inline-app-volume-settings.json");
        var pref = new AudioBindings { BatteryEstimateMode = "active" };
        Check(!pref.InlineAppVolume, "InlineAppVolume defaults to false so default tray popup stays compact");
        pref.InlineAppVolume = true;
        DeviceSettings.SaveBindings(cfgPath, pref);
        var loaded = DeviceSettings.LoadBindings(cfgPath);
        Check(loaded.InlineAppVolume && loaded.Clone().InlineAppVolume && loaded.BatteryEstimateMode == "active",
            "InlineAppVolume round-trips and clones cleanly alongside Order=68 BatteryEstimateMode");

        var prev = DeviceSettings.Current;
        string epSpk = "{0.0.0.00000000}.{inline-spk-001}";
        var s1 = new AudioAppSession { Key = "exe:c:\\music.exe", DisplayName = "网易云音乐", VolumePercent = 65, Muted = false, EndpointId = epSpk, SessionCount = 1 };
        var s2 = new AudioAppSession { Key = "exe:c:\\browser.exe", DisplayName = "Chrome", VolumePercent = 40, Muted = true, EndpointId = epSpk, SessionCount = 2 };
        var s3 = new AudioAppSession { Key = "exe:c:\\game.exe", DisplayName = "Valorant", VolumePercent = 80, Muted = false, EndpointId = epSpk, SessionCount = 1 };
        var reading = new AudioReading {
            TimestampUtc = DateTime.UtcNow,
            SpeakerAvailable = true,
            HeadsetAvailable = true,
            ActiveOutput = "speaker",
            SpeakerId = epSpk,
            VolumeEndpointId = epSpk,
            OutputVolumePercent = 55,
            AppSessionsLoaded = true,
            AppSessions = new[] { s1, s2, s3 },
            OperationSucceeded = true
        };
        try {
            DeviceSettings.UseTransientConfiguration(new AudioBindings { PanelLayout = "ring", InlineAppVolume = false, RememberReadings = false, ReducedMotion = true });
            using (var ctx = new TrayContext(false, delegate(bool b) { return new MouseSnapshot(); }, delegate(int s) { return null; }, null, delegate { return reading; }, false, null, null, null, null, delegate(AudioCommand cmd) { return reading; })) {
                ctx.Audio = reading;
                ctx.WirelessDevices = new[] { new WirelessDevice { Id = "mouse-1", Name = "ATK Mouse", Kind = "mouse", Transport = "2.4G", Percent = 88, Fresh = true, Online = true, ConnectionState = "connected", ConfirmedAtUtc = DateTime.UtcNow.ToString("o") } };

                var offLayout = WirelessLayout.Build(ctx, 0, 560, false, 0, true);
                Check(!offLayout.InlineApps && offLayout.InlineRows.Count == 0, "InlineApps remains disabled when InlineAppVolume toggle is off");

                DeviceSettings.UseTransientConfiguration(new AudioBindings { PanelLayout = "ring", InlineAppVolume = true, RememberReadings = false, ReducedMotion = true });
                var on3Layout = WirelessLayout.Build(ctx, 0, 560, false, 0, true);
                Check(on3Layout.InlineApps && on3Layout.InlineRows.Count == 2 && on3Layout.InlineTotal == 3 && on3Layout.InlineMoreRect.Height > 0,
                    "Ring layout with InlineAppVolume=true shows 2 active apps and a More Apps entry when 3 apps are active");
                var nav = new PopupNavigation();
                var ctrls3 = PopupPages.Build(ctx, nav, false, on3Layout);
                Check(ctrls3.Exists(delegate(PopupControl c) { return c.Id == PopupPages.VolumeMixerRefreshId; }), "inline section exposes Refresh button");
                Check(ctrls3.Exists(delegate(PopupControl c) { return c.Id == PopupPages.SessionSliderIdBase && c.SessionKey == s1.Key; }), "inline section exposes first app slider");
                Check(ctrls3.Exists(delegate(PopupControl c) { return c.Id == PopupPages.SessionMuteIdBase + 1 && c.SessionKey == s2.Key; }), "inline section exposes second app mute button");
                Check(ctrls3.Exists(delegate(PopupControl c) { return c.Id == PopupPages.VolumeMixerEntryId && c.Text == "更多应用"; }), "inline section exposes More Apps button opening VolumeMixer");

                using (var bmp = new Bitmap(on3Layout.Size.Width, on3Layout.Size.Height, PixelFormat.Format32bppPArgb))
                using (var g = Graphics.FromImage(bmp)) {
                    CompactRenderer.PaintWireless(g, ctx, on3Layout, true, new PanelFeedback { SessionVolumePreviewKey = s1.Key, SessionVolumePreviewValue = 72 }, 1f);
                }

                // 2 active apps -> no More Apps row; 0 active apps -> empty state rect
                reading.AppSessions = new[] { s1, s2 };
                var on2Layout = WirelessLayout.Build(ctx, 0, 560, false, 0, true);
                Check(on2Layout.InlineApps && on2Layout.InlineRows.Count == 2 && on2Layout.InlineMoreRect.Height == 0,
                    "2 active apps render cleanly without redundant More Apps row");

                reading.AppSessions = new AudioAppSession[0];
                var on0Layout = WirelessLayout.Build(ctx, 0, 560, false, 0, true);
                Check(on0Layout.InlineApps && on0Layout.InlineRows.Count == 0 && on0Layout.InlineEmptyRect.Height > 0,
                    "0 active apps render empty-state notice inside inline card");

                // Grid layout does not enable inline app volume card
                DeviceSettings.UseTransientConfiguration(new AudioBindings { PanelLayout = "grid", InlineAppVolume = true, RememberReadings = false, ReducedMotion = true });
                var gridLayout = WirelessLayout.Build(ctx, 0, 560, false, 0, true);
                Check(!gridLayout.InlineApps, "Grid layout keeps InlineApps disabled");

                // Control Center Settings exposes AudioInlineMixerRow & search hits it
                DeviceSettings.UseTransientConfiguration(new AudioBindings { PanelLayout = "ring", InlineAppVolume = true, RememberReadings = false, ReducedMotion = true });
                using (var cc = new ControlCenterForm(ctx, ControlCenterPage.Settings, delegate(string s) { }, delegate(string s) { })) {
                    var unused = cc.Handle;
                    Check(cc.Controls.Find("AudioInlineMixerRow", true).Length == 1 && cc.Controls.Find("AudioInlineMixerToggle", true).Length == 1,
                        "Control Center Settings exposes AudioInlineMixerRow and AudioInlineMixerToggle");
                }
                var searchHits = ControlCenterSearchIndex.Search("常驻应用音量");
                Check(searchHits.Exists(delegate(ControlCenterSearchSettingItem it) { return it.Title.Contains("常驻应用音量"); }),
                    "Control Center Ctrl+K search discovers inline app volume setting");
                ctx.ExitThread();
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }

    static void DefaultAudioInputSwitching2239() {
        string epSpk = "{0.0.0.00000000}.{2239-spk-001}";
        string epMic1 = "{0.0.1.00000000}.{2239-mic-k20}";
        string epMic2 = "{0.0.1.00000000}.{2239-mic-v9pro2}";
        string currentInput = epMic1;
        int inputSwitchCalls = 0;
        string lastInputTarget = null;

        Func<AudioReading> makeReading = delegate {
            return new AudioReading {
                TimestampUtc = DateTime.UtcNow,
                SpeakerAvailable = true,
                HeadsetAvailable = false,
                MicrophoneAvailable = true,
                MicrophoneMuted = false,
                ActiveOutput = "speaker",
                SpeakerId = epSpk,
                SpeakerName = "扬声器 (MCHOSE K20)",
                MicrophoneId = currentInput,
                MicrophoneName = currentInput == epMic1 ? "麦克风 (MCHOSE K20)" : "麦克风 (MCHOSE V9 Pro 2)",
                ConsoleOutputId = epSpk,
                MultimediaOutputId = epSpk,
                ConsoleInputId = currentInput,
                MultimediaInputId = currentInput,
                CommunicationsInputId = currentInput,
                VolumeEndpointId = epSpk,
                OutputVolumePercent = 60,
                Devices = new[] {
                    new AudioDeviceChoice { Id = epSpk, Name = "扬声器 (MCHOSE K20)", Flow = 0, FormFactor = 1 },
                    new AudioDeviceChoice { Id = epMic1, Name = "麦克风 (MCHOSE K20)", Flow = 1, FormFactor = 4 },
                    new AudioDeviceChoice { Id = epMic2, Name = "麦克风 (MCHOSE V9 Pro 2)", Flow = 1, FormFactor = 3 }
                },
                OperationSucceeded = true
            };
        };

        var r0 = makeReading();
        var caps = AudioControl.ActiveCaptureDevices(r0);
        Check(caps.Length == 2 && AudioControl.CurrentInputId(r0) == epMic1 && AudioControl.CurrentInputName(r0) == "麦克风 (MCHOSE K20)",
            "#2239: ActiveCaptureDevices filters Flow==1 endpoints and resolves current default input name");

        var prev = DeviceSettings.Current;
        try {
            DeviceSettings.UseTransientConfiguration(new AudioBindings { PanelLayout = "ring", RememberReadings = false, ReducedMotion = true });
            using (var ctx = new TrayContext(
                false,
                delegate(bool b) { return new MouseSnapshot(); },
                delegate(int s) { return null; },
                null,
                makeReading,
                false,
                null,
                null,
                null,
                null,
                delegate(AudioCommand cmd) {
                    if (cmd != null && cmd.Operation == "input") {
                        inputSwitchCalls++;
                        lastInputTarget = cmd.Endpoint;
                        currentInput = cmd.Endpoint;
                    }
                    return makeReading();
                })) {
                ctx.Audio = makeReading();
                var nav = new PopupNavigation();
                nav.Go(PopupPage.Audio, 200);
                var ctrls = PopupPages.Build(ctx, nav, false);
                var mic1Ctrl = ctrls.Find(delegate(PopupControl c) { return c.Id == PopupPages.InputDeviceIdBase && c.EndpointId == epMic1; });
                var mic2Ctrl = ctrls.Find(delegate(PopupControl c) { return c.Id == PopupPages.InputDeviceIdBase + 1 && c.EndpointId == epMic2; });
                Check(mic1Ctrl != null && mic1Ctrl.Selected && mic1Ctrl.Value == "当前默认", "#2239: PopupPage.Audio marks current default mic");
                Check(mic2Ctrl != null && !mic2Ctrl.Selected && mic2Ctrl.Value == "切换" && mic2Ctrl.Enabled, "#2239: PopupPage.Audio lists alternate mic for one-click switch");

                // Reject non-capture (render) endpoint ID
                ctx.SelectAudioInput(epSpk);
                Check(inputSwitchCalls == 0, "#2239: SelectAudioInput rejects render-only Flow==0 endpoint");

                // Switch default input to second mic (2.4G headset mic)
                ctx.SelectAudioInput(epMic2);
                WaitUntil(delegate { return !ctx.IsAudioBusy && inputSwitchCalls == 1; }, 2000);
                Check(inputSwitchCalls == 1 && lastInputTarget == epMic2 && AudioControl.CurrentInputId(ctx.Audio) == epMic2,
                    "#2239: SelectAudioInput dispatches input command and updates active capture endpoint");

                var ctrlsAfter = PopupPages.Build(ctx, nav, false);
                var mic2After = ctrlsAfter.Find(delegate(PopupControl c) { return c.EndpointId == epMic2; });
                Check(mic2After != null && mic2After.Selected && mic2After.Value == "当前默认", "#2239: PopupPage.Audio updates selection after input switch");

                // Paint PopupPage.Audio cleanly without exceptions
                Size sz = PopupPages.SizeFor(ctrlsAfter);
                using (var bmp = new Bitmap(sz.Width, sz.Height, PixelFormat.Format32bppPArgb))
                using (var g = Graphics.FromImage(bmp)) {
                    PopupPages.Paint(g, ctx, nav, ctrlsAfter, true, mic2After.Id, -1, -1);
                }

                // Control Center Settings exposes AudioDefaultInputRow & search index finds it
                using (var cc = new ControlCenterForm(ctx, ControlCenterPage.Settings, delegate(string s) { }, delegate(string s) { })) {
                    var unused = cc.Handle;
                    Check(cc.Controls.Find("AudioDefaultInputRow", true).Length == 1 && cc.Controls.Find("AudioDefaultInputButton", true).Length == 1,
                        "#2239: Control Center Settings exposes AudioDefaultInputRow and AudioDefaultInputButton");
                }
                var hits = ControlCenterSearchIndex.Search("音频输入");
                Check(hits.Exists(delegate(ControlCenterSearchSettingItem it) { return it.Title.Contains("音频输入"); }),
                    "#2239: Control Center Ctrl+K search discovers audio input switcher");
                ctx.ExitThread();
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }

    static bool IsBitmapDisposed(Bitmap bmp) {
        try {
            int unused = bmp.Width;
            return unused < 0;
        } catch (ArgumentException) {
            return true;
        }
    }

    static void AppSessionIconCacheLruEvictionAndNegativeTtl() {
        DateTime fakeNow = new DateTime(2026, 12, 10, 6, 0, 0, DateTimeKind.Utc);
        int extractCalls = 0;
        bool failTransient = true;
        AppSessionIconCache.ClearCache();
        AppSessionIconCache.ClockOverride = delegate { return fakeNow; };
        AppSessionIconCache.ExtractOverride = delegate(string path) {
            extractCalls++;
            if (path.EndsWith("transient.exe", StringComparison.OrdinalIgnoreCase) && failTransient) return null;
            return new Bitmap(16, 16, PixelFormat.Format32bppArgb);
        };
        try {
            // 1. Negative cache suppresses immediate hot-loop retries, then recovers after TTL expiry
            string transientPath = @"C:\Apps\transient.exe";
            Check(AppSessionIconCache.Get16(transientPath) == null && extractCalls == 1, "transient failure returns null on first probe");
            fakeNow = fakeNow.AddSeconds(10);
            Check(AppSessionIconCache.Get16(transientPath) == null && extractCalls == 1, "negative cache suppresses duplicate disk probe within 30s TTL");
            failTransient = false;
            fakeNow = fakeNow.AddSeconds(25);
            Bitmap recovered = AppSessionIconCache.Get16(transientPath);
            Check(recovered != null && !IsBitmapDisposed(recovered) && extractCalls == 2, "negative cache expires after 30s TTL and recovers valid icon");

            // 2. LRU eviction disposes evicted Bitmap GDI handles and retains recently touched entries
            AppSessionIconCache.ClearCache();
            Bitmap hotBmp = AppSessionIconCache.Get16(@"C:\Apps\hot.exe");
            Bitmap coldBmp = AppSessionIconCache.Get16(@"C:\Apps\cold.exe");
            Check(hotBmp != null && coldBmp != null, "initial hot and cold bitmaps allocated");
            for (int i = 0; i < AppSessionIconCache.MaxEntries - 2; i++) {
                Check(AppSessionIconCache.Get16(@"C:\Apps\filler_" + i + ".exe") != null, "fill icon cache #" + i);
            }
            // Touch hot.exe so cold.exe becomes the LRU victim
            Check(Object.ReferenceEquals(AppSessionIconCache.Get16(@"C:\Apps\hot.exe"), hotBmp), "re-touching hot.exe returns cached bitmap and promotes LRU order");
            Bitmap overflow = AppSessionIconCache.Get16(@"C:\Apps\overflow.exe");
            Check(overflow != null && AppSessionIconCache.CachedCount == AppSessionIconCache.MaxEntries, "cache stays bounded at MaxEntries after overflow");
            Check(IsBitmapDisposed(coldBmp), "LRU-evicted Bitmap is explicitly disposed (zero GDI leak)");
            Check(!IsBitmapDisposed(hotBmp), "recently used Bitmap remains alive after overflow eviction");

            // 3. ClearCache disposes all cached bitmaps
            AppSessionIconCache.ClearCache();
            Check(AppSessionIconCache.CachedCount == 0 && IsBitmapDisposed(hotBmp) && IsBitmapDisposed(overflow), "ClearCache disposes all retained bitmaps");

            // 4. Mapped network drives, Unknown/NoRootDirectory drives, and relative paths are rejected without probing disk
            int beforeNetCalls = extractCalls;
            AppSessionIconCache.DriveTypeOverride = delegate(string root) {
                if (root.StartsWith("Z:", StringComparison.OrdinalIgnoreCase)) return DriveType.Network;
                if (root.StartsWith("Y:", StringComparison.OrdinalIgnoreCase)) return DriveType.Unknown;
                if (root.StartsWith("X:", StringComparison.OrdinalIgnoreCase)) return DriveType.NoRootDirectory;
                return DriveType.Fixed;
            };
            Check(AppSessionIconCache.Get16(@"Z:\share\app.exe") == null, "mapped network drive path is rejected before probing");
            Check(AppSessionIconCache.Get16(@"Y:\unknown\app.exe") == null, "unknown drive type path is rejected before probing");
            Check(AppSessionIconCache.Get16(@"X:\missing\app.exe") == null, "NoRootDirectory drive path is rejected before probing");
            Check(AppSessionIconCache.Get16(@"relative\app.exe") == null, "relative executable path is rejected before probing");
            Check(extractCalls == beforeNetCalls, "rejected network/relative paths trigger zero disk extraction probes");

            // 5. TryDraw16 draws safely under cache lock even under concurrent ClearCache churn
            var drawErrors = new List<Exception>();
            bool stopChurn = false;
            var churner = new Thread((ThreadStart)delegate {
                int k = 0;
                while (!stopChurn) {
                    AppSessionIconCache.Get16(@"C:\Apps\churn_" + (k++ % 160) + ".exe");
                    if ((k % 17) == 0) AppSessionIconCache.ClearCache();
                }
            });
            churner.Start();
            try {
                using (var surface = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
                using (var g = Graphics.FromImage(surface)) {
                    for (int i = 0; i < 80; i++) {
                        try {
                            Check(AppSessionIconCache.TryDraw16(g, @"C:\Apps\churn_" + (i % 10) + ".exe", new RectangleF(4, 4, 16, 16)), "TryDraw16 succeeds atomically under cache lock");
                        } catch (Exception ex) {
                            lock (drawErrors) drawErrors.Add(ex);
                        }
                    }
                }
            } finally {
                stopChurn = true;
                churner.Join();
            }
            Check(drawErrors.Count == 0, "TryDraw16 suffers zero use-after-dispose exceptions under concurrent ClearCache/LRU eviction");
        } finally {
            AppSessionIconCache.ClockOverride = null;
            AppSessionIconCache.ExtractOverride = null;
            AppSessionIconCache.DriveTypeOverride = null;
            AppSessionIconCache.ClearCache();
        }
    }

    [STAThread]
    static int Main(string[] args) {
        if (args.Length == 1 && args[0] == "--audio-broker") { FakeBroker(); return 0; }
        outputDir = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Path.GetTempPath(), "myfinder-mixer-tests");
        Directory.CreateDirectory(outputDir);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        NativeDisplay.EnableDpiAwareness();
        Application.EnableVisualStyles();
        DialogVisibility.ConsumeStartupShowCommand();
        VisualDesign.HighContrastOverride = false;

        Run("WASAPI active app session aggregation, sanitization, and JSON codec", SessionAggregationAndSanitization);
        Run("VolumeMixer sub-page navigation, mute/volume actions, widget quick entry, and visual screenshots", MixerPopupNavigationDragMuteAndWidgetEntry);
        Run("AudioBroker failure no-spin guard, output-switch session barrier, and cross-surface parity", BrokerFailureNoSpinAndCrossSurfaceParity);
        Run("Chinese-path AudioBroker UTF-8 stdin, SYSTEM path fallback, Plan A disambiguation, and live refresh", ChinesePathBrokerEncodingPathFallbackDisambiguationAndLiveRefresh);
        Run("#1984 per-app audio output routing (token codec, persistence, VolumeMixer pill & secondary endpoint control)", PerAppAudioRoutingEndToEnd);
        Run("PR #2222 opt-in main panel inline app volume (layout, controls, painting, Grid guard & Control Center toggle)", InlineMainPanelAppVolumeAndControls);
        Run("#2239 default audio input (microphone) switching across PopupPage.Audio, Broker IPC & Control Center", DefaultAudioInputSwitching2239);
        Run("AppSessionIconCache LRU GDI bitmap disposal and negative-cache TTL recovery", AppSessionIconCacheLruEvictionAndNegativeTtl);
        Run("AppAudioPolicy token sanitization, surrogate label clamp, and active render filter", AppAudioPolicySanitizationAndSurrogateSafety);
        Run("AudioSessions volume scalar bounds, clock rollback refresh, and surrogate sanitization", AudioSessionsHardeningGuards);

        Console.WriteLine(checks + " checks, " + failures + " failed groups");
        return failures == 0 ? 0 : 1;
    }

    static void AudioSessionsHardeningGuards() {
        Check(AudioControl.ScalarToVolumePercent(float.NaN) == 0, "ScalarToVolumePercent maps NaN to 0");
        Check(AudioControl.ScalarToVolumePercent(float.NegativeInfinity) == 0, "ScalarToVolumePercent maps -Infinity to 0");
        Check(AudioControl.ScalarToVolumePercent(float.PositiveInfinity) == 100, "ScalarToVolumePercent maps +Infinity to 100 instead of int.MinValue->0");
        Check(AudioControl.ScalarToVolumePercent(0.55f) == 55, "ScalarToVolumePercent preserves normal volume");

        var t0 = new DateTime(2026, 12, 11, 8, 0, 0, DateTimeKind.Utc);
        Check(!AudioControl.ShouldRefreshVolumeMap(t0.AddSeconds(10), t0), "volume map does not refresh inside 15s window");
        Check(AudioControl.ShouldRefreshVolumeMap(t0.AddSeconds(15), t0), "volume map refreshes at 15s boundary");
        Check(AudioControl.ShouldRefreshVolumeMap(t0.AddMinutes(-5), t0), "volume map refreshes immediately on backward clock rollback");

        string boundaryName = new string('A', 47) + "😀Z";
        string sanitized = AudioControl.SanitizeSessionName(boundaryName);
        Check(sanitized.Length <= 48, "SanitizeSessionName stays within 48 chars");
        for (int i = 0; i < sanitized.Length; i++) {
            if (Char.IsHighSurrogate(sanitized[i])) Check(i + 1 < sanitized.Length && Char.IsLowSurrogate(sanitized[++i]), "SanitizeSessionName never leaves an orphan high surrogate at boundary");
        }
        Check(!AudioControl.SanitizeSessionName("App\u061cName").Contains("\u061c"), "SanitizeSessionName strips Arabic Letter Mark U+061C");

        // suffix " (v2)" = 5 chars -> maxBase = 43 -> put high surrogate at index 42
        string qual = AudioControl.AppendSessionQualifier(new string('B', 42) + "😀rest", "v2");
        Check(qual.EndsWith(" (v2)") && qual.Length <= 48, "AppendSessionQualifier keeps suffix within 48 chars");
        for (int i = 0; i < qual.Length; i++) {
            if (Char.IsHighSurrogate(qual[i])) Check(i + 1 < qual.Length && Char.IsLowSurrogate(qual[++i]), "AppendSessionQualifier never splits UTF-16 surrogate pairs");
        }
    }

    static void AppAudioPolicySanitizationAndSurrogateSafety() {
        Check(AppAudioPolicy.UnpackRenderEndpointToken(AppAudioPolicy.MmDevApiPrefix + "{0.0.0.00000000}.{abc}\r\n" + AppAudioPolicy.RenderInterfaceSuffix) == "",
            "UnpackRenderEndpointToken rejects control characters inside unpacked endpoint ID");
        Check(AppAudioPolicy.UnpackRenderEndpointToken(new string('x', 1100)) == "",
            "UnpackRenderEndpointToken rejects oversized raw tokens");
        string emojiLabel = AppAudioPolicy.ShortEndpointLabel("Audio1😀Speaker", "ep-other", null);
        Check(emojiLabel.EndsWith("…"), "ShortEndpointLabel truncates overlong emoji endpoint name");
        for (int i = 0; i < emojiLabel.Length; i++) {
            if (Char.IsHighSurrogate(emojiLabel[i])) {
                Check(i + 1 < emojiLabel.Length && Char.IsLowSurrogate(emojiLabel[++i]), "ShortEndpointLabel never splits UTF-16 surrogate pairs");
            }
        }
        var active = AppAudioPolicy.ActiveRenderDevices(new AudioReading {
            Devices = new[] {
                new AudioDeviceChoice { Id = "ep-good", Flow = 0, Name = "Good" },
                new AudioDeviceChoice { Id = "ep-bad\n", Flow = 0, Name = "Bad" },
                new AudioDeviceChoice { Id = new string('a', 600), Flow = 0, Name = "Long" },
                new AudioDeviceChoice { Id = "ep-cap", Flow = 1, Name = "Mic" }
            }
        });
        Check(active.Length == 1 && active[0].Id == "ep-good", "ActiveRenderDevices filters out control-char, oversized, and capture endpoints");

        Check(AppAudioPolicy.FormatRenderEndpointToken(AppAudioPolicy.MmDevApiPrefix) == "",
            "FormatRenderEndpointToken rejects bare MMDEVAPI prefix without endpoint ID");
        Check(AppAudioPolicy.FormatRenderEndpointToken(AppAudioPolicy.MmDevApiPrefix + AppAudioPolicy.RenderInterfaceSuffix) == "",
            "FormatRenderEndpointToken rejects empty endpoint ID between prefix and suffix");
        Check(AppAudioPolicy.FormatRenderEndpointToken(AppAudioPolicy.MmDevApiPrefix + "{0.0.0.00000000}.{abc}" + AppAudioPolicy.CaptureInterfaceSuffix) == "",
            "FormatRenderEndpointToken rejects capture-interface tokens");
        Check(AppAudioPolicy.FormatRenderEndpointToken(AppAudioPolicy.MmDevApiPrefix + "{0.0.0.00000000}.{abc}") ==
            AppAudioPolicy.MmDevApiPrefix + "{0.0.0.00000000}.{abc}" + AppAudioPolicy.RenderInterfaceSuffix,
            "FormatRenderEndpointToken appends missing render suffix to prefixed endpoint ID");

        var routedReading = new AudioReading {
            Devices = new[] {
                new AudioDeviceChoice { Id = "ep-dac", Flow = 0, Name = "USB DAC (Desk)" },
                new AudioDeviceChoice { Id = "ep-old", Flow = 0, Name = "Old Speaker (Realtek)" }
            }
        };
        Check(AppAudioPolicy.ShortEndpointLabel("Old Speaker (Realtek)", "ep-dac", routedReading) == "USB DAC",
            "ShortEndpointLabel prefers routed endpoint device name over stale session endpointName");

        var methods = typeof(AppAudioPolicy).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        int dllCount = 0;
        bool allSys32 = true;
        foreach (var mi in methods) {
            if (Attribute.IsDefined(mi, typeof(System.Runtime.InteropServices.DllImportAttribute))) {
                dllCount++;
                var sp = (System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute)Attribute.GetCustomAttribute(mi, typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute));
                if (sp == null || sp.Paths != System.Runtime.InteropServices.DllImportSearchPath.System32) allSys32 = false;
            }
        }
        Check(dllCount == 4 && allSys32, "AppAudioPolicy pins all combase.dll P/Invokes to DllImportSearchPath.System32");
    }
}
