using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using MyFinderSkinWidget;

static class SkinWidgetTests {
    const int GWL_EXSTYLE = -20;
    const long WS_EX_TRANSPARENT = 0x00000020L;

    [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
    static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
    static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    static long ReadNativeExStyle(IntPtr hWnd) {
        return (IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, GWL_EXSTYLE) : new IntPtr(GetWindowLong32(hWnd, GWL_EXSTYLE))).ToInt64();
    }

    static int checks;
    static int failures;
    static string outputDir;
    static string skinsDir;

    static void Check(bool cond, string msg) {
        if (!cond) throw new Exception(msg);
        checks++;
    }

    static void Run(string name, Action act) {
        try {
            act();
            Console.WriteLine("PASS " + name);
        } catch (Exception ex) {
            failures++;
            Console.Error.WriteLine("FAIL " + name + ": " + (ex.InnerException ?? ex).Message);
        }
    }

    static void SkinSchemaAndSecurity() {
        string[] expectedSkins = {
            "bento-glass.json", "daylight-glass.json", "nothing-matrix.json", "analog-rack.json", "cyber-telemetry.json", "mond-minimal.json",
            "glass-minimal.json", "neon-hud-rings.json", "vertical-bars-card.json", "desktop-corner-grid.json"
        };
        for (int i = 0; i < expectedSkins.Length; i++) {
            string path = Path.Combine(skinsDir, expectedSkins[i]);
            LoadedSkin sk;
            string err;
            Check(SkinLoader.TryLoadFromFile(path, out sk, out err), "built-in skin loads cleanly (" + expectedSkins[i] + "): " + err);
            Check(sk.Warnings.Count == 0, "built-in skin has zero warnings (" + expectedSkins[i] + ")");
            sk.Dispose();
        }

        // CSS #RRGGBB and #RRGGBBAA color parsing
        Color c;
        Check(SkinColorParser.TryParseHex("#112233", out c) && c.A == 255 && c.R == 0x11 && c.G == 0x22 && c.B == 0x33, "#RRGGBB parses with alpha 255");
        Check(SkinColorParser.TryParseHex("#11223380", out c) && c.A == 0x80 && c.R == 0x11 && c.G == 0x22 && c.B == 0x33, "CSS #RRGGBBAA puts alpha last");
        Check(SkinColorParser.TryParseHex("transparent", out c) && c.A == 0, "transparent keyword parses to alpha 0");
        Check(!SkinColorParser.TryParseHex("#123", out c), "invalid 3-digit hex rejected");

        // ColorStops + semantic tokens
        var devLow = new ApiDeviceSnapshot { Name = "M1\u202Eevil\r\n", Kind = "mouse", Percent = 12, Online = true, Low = true };
        var devNull = new ApiDeviceSnapshot { Name = "KB", Kind = "keyboard", Percent = null, Online = false };
        var stops = new List<SkinColorStop> {
            new SkinColorStop { At = 15, Color = "#EF4444FF" },
            new SkinColorStop { At = 100, Color = "#22C55EFF" }
        };
        Color resolved = SkinColorParser.Resolve("auto", devLow, stops, Color.White);
        Check(resolved.R == 0xEF && resolved.G == 0x44 && resolved.B == 0x44, "colorStops matches lowest threshold >= percent");

        // Template expansion + bidi/control sanitization + null percent + v1.1 summary/index tokens
        var snap = new ApiSnapshot {
            DeviceCount = 2,
            AppVersion = "1.4.1",
            Devices = new List<ApiDeviceSnapshot> {
                new ApiDeviceSnapshot { Name = "M1", Kind = "mouse", Transport = "2.4 GHz", Percent = 12, Online = true, Low = true, Charging = true },
                new ApiDeviceSnapshot { Name = "KB", Kind = "keyboard", Transport = "Bluetooth", Percent = 68, Online = true }
            }
        };
        Check(SkinTemplateEngine.Expand("{name} {percentText} {{{kindLabel}}}", devLow, snap) == "M1evil 12% {鼠标}", "template expands placeholders, escapes braces, and strips bidi/control chars");
        Check(SkinTemplateEngine.Expand("{percentText}/{status}", devNull, snap) == "--/离线", "null percent renders as -- and offline status");
        Check(SkinTemplateEngine.Expand("{onlineCount}/{onlineCount2}/{chargingCount}/{minPercentText}", null, snap) == "2/02/1/12%", "v1.1 snapshot summary tokens expand accurately");
        Check(SkinTemplateEngine.Expand("{index}:{kindUpper}:{transportShort}", snap.Devices[0], snap, 1) == "02:MOUSE:2.4G", "v1.1 index, kindUpper, and transportShort tokens expand accurately");
        Check(SkinTemplateEngine.MatchesCondition("low", devLow) && !SkinTemplateEngine.MatchesCondition("charging", devLow), "visibleWhen filters low and charging accurately");
        Check(!SkinTemplateEngine.MatchesCondition("notFirst", devLow, 0) && SkinTemplateEngine.MatchesCondition("notFirst", devLow, 1), "v1.1 visibleWhen=notFirst hides index 0 and shows index >= 1");

        // Path traversal / ADS / reserved device name rejections
        Check(!SkinSecurity.IsSafeRelativeAssetPath("../secret.png"), "rejects parent traversal");
        Check(!SkinSecurity.IsSafeRelativeAssetPath(@"C:\Windows\win.ini"), "rejects drive absolute path");
        Check(!SkinSecurity.IsSafeRelativeAssetPath("icon.png:stream"), "rejects NTFS ADS");
        Check(!SkinSecurity.IsSafeRelativeAssetPath("CON.png"), "rejects Windows reserved device name");
        Check(!SkinSecurity.IsSafeRelativeAssetPath(@"\\server\share\a.png"), "rejects UNC path");
        Check(SkinSecurity.IsSafeRelativeAssetPath("assets/logo.png"), "accepts clean relative path");

        // PNG decompression bomb header check (30000x30000 rejected before GDI+ decode)
        string tmpSkinDir = Path.Combine(outputDir, "tmp-skin-sec");
        Directory.CreateDirectory(tmpSkinDir);
        byte[] bombPng = new byte[32];
        byte[] sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' };
        Buffer.BlockCopy(sig, 0, bombPng, 0, sig.Length);
        // Width = 30000 (0x00007530), Height = 30000
        bombPng[18] = 0x75; bombPng[19] = 0x30;
        bombPng[22] = 0x75; bombPng[23] = 0x30;
        File.WriteAllBytes(Path.Combine(tmpSkinDir, "bomb.png"), bombPng);
        long budget = 0;
        Bitmap badBmp;
        string imgErr;
        Check(!SkinSecurity.TryLoadSafePng(tmpSkinDir, "bomb.png", ref budget, out badBmp, out imgErr) && badBmp == null && imgErr.Contains("超限"), "PNG IHDR decompression bomb rejected before GDI+ decode");

        // Valid local PNG loads into cloned memory Bitmap without keeping file locked
        string goodPngPath = Path.Combine(tmpSkinDir, "badge.png");
        using (var tiny = new Bitmap(8, 8, PixelFormat.Format32bppPArgb)) tiny.Save(goodPngPath, ImageFormat.Png);
        Bitmap goodBmp;
        Check(SkinSecurity.TryLoadSafePng(tmpSkinDir, "badge.png", ref budget, out goodBmp, out imgErr) && goodBmp != null && goodBmp.Width == 8 && budget == 256, "valid local PNG loads cleanly and accounts decode budget");
        File.Delete(goodPngPath); // Must succeed immediately (no file lock)
        Check(!File.Exists(goodPngPath), "loaded PNG releases file handle immediately for hot-reload");
        goodBmp.Dispose();

        // Invalid skin schema rejected cleanly
        LoadedSkin invalidSkin;
        string parseErr;
        byte[] badJson = Encoding.UTF8.GetBytes("{\"schema\":99,\"id\":\"x\",\"name\":\"x\",\"canvas\":{},\"layout\":{\"mode\":\"horizontal\"}}");
        Check(!SkinLoader.TryLoadFromBytes(badJson, "bad.json", tmpSkinDir, out invalidSkin, out parseErr), "unsupported schema version rejected");

        // v1.1 DoS guard: expanded sub-primitives budget (> 1024 rejected cleanly)
        var dosSb = new StringBuilder();
        dosSb.Append("{\"schema\":1,\"id\":\"dos\",\"name\":\"dos\",\"canvas\":{},\"layout\":{\"mode\":\"vertical\",\"maxDevices\":8},\"deviceTemplate\":[");
        for (int k = 0; k < 10; k++) {
            if (k > 0) dosSb.Append(',');
            dosSb.Append("{\"type\":\"bar\",\"x\":0,\"y\":0,\"width\":100,\"height\":8,\"segments\":32}");
        }
        dosSb.Append("]}");
        byte[] dosJson = Encoding.UTF8.GetBytes(dosSb.ToString());
        Check(!SkinLoader.TryLoadFromBytes(dosJson, "dos.json", tmpSkinDir, out invalidSkin, out parseErr) && parseErr.Contains("1024"), "v1.1 expanded sub-primitive DoS budget rejects > 1024 sub-shapes");

        // v1.1 headerHeight + footerHeight logical canvas sizing
        LoadedSkin bentoSkin;
        Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, "bento-glass.json"), out bentoSkin, out parseErr), "load bento-glass for header/footer sizing check");
        Size bentoSz = SkinRenderer.ComputeLogicalSize(bentoSkin.Document, snap, ApiConnectionState.Connected);
        Check(bentoSz.Width >= 240 && bentoSz.Height >= 110, "bento-glass headerHeight and grid sizing produce valid canvas bounds");
        bentoSkin.Dispose();
    }

    static void LoopbackPortGuardAndLiveSse() {
        string token1 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        string token2 = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        string activeToken = token1;
        bool rejectOriginObserved = false;
        int connectionsAccepted = 0;

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(4);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        int myPid = Process.GetCurrentProcess().Id;

        try {
            string reason;
            Check(LoopbackPortGuard.VerifyLoopbackPortOwner(port, myPid, out reason), "GetExtendedTcpTable verifies current process owns loopback listening port: " + reason);
            Check(!LoopbackPortGuard.VerifyLoopbackPortOwner(port, 999999, out reason), "GetExtendedTcpTable rejects mismatched/stale PID before sending Bearer token");

            string sessionPath = Path.Combine(outputDir, "mock-api-session.json");
            WriteSession(sessionPath, port, myPid, token1);

            volatile_bool stopServer = new volatile_bool();
            var serverThread = new Thread((ThreadStart)delegate {
                while (!stopServer.Value) {
                    if (!listener.Pending()) { Thread.Sleep(15); continue; }
                    using (var client = listener.AcceptTcpClient())
                    using (var stream = client.GetStream()) {
                        stream.ReadTimeout = 3000;
                        connectionsAccepted++;
                        byte[] buf = new byte[4096];
                        int n = stream.Read(buf, 0, buf.Length);
                        string req = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                        if (req.IndexOf("Origin:", StringComparison.OrdinalIgnoreCase) >= 0) rejectOriginObserved = true;

                        bool authOk = req.IndexOf("Authorization: Bearer " + activeToken, StringComparison.Ordinal) >= 0;
                        if (!authOk) {
                            byte[] unauth = Encoding.ASCII.GetBytes("HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nContent-Length: 24\r\nConnection: close\r\n\r\n{\"error\":\"unauthorized\"}");
                            stream.Write(unauth, 0, unauth.Length);
                            stream.Flush();
                            continue;
                        }

                        // Send HTTP 200 chunked SSE stream with keepalive + snapshot event!
                        byte[] hdr = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nTransfer-Encoding: chunked\r\nCache-Control: no-store\r\n\r\n");
                        stream.Write(hdr, 0, hdr.Length);
                        string sseFrame = ": keepalive\n\nevent: snapshot\ndata: {\"schema\":1,\"generatedAtUtc\":\"2026-11-29T02:00:00Z\",\"appVersion\":\"1.4.1-beta.8\",\"deviceCount\":1,\"devices\":[{\"id\":\"m1\",\"name\":\"ATK A9 Air+\",\"kind\":\"mouse\",\"transport\":\"2.4 GHz\",\"capability\":\"battery\",\"percent\":94,\"fresh\":true,\"charging\":false,\"approximate\":false,\"low\":false,\"online\":true,\"connectionState\":\"connected\",\"confirmedAtUtc\":\"2026-11-29T02:00:00Z\"}]}\n\n";
                        byte[] payload = Encoding.UTF8.GetBytes(sseFrame);
                        byte[] chunkHead = Encoding.ASCII.GetBytes(payload.Length.ToString("x", CultureInfo.InvariantCulture) + "\r\n");
                        stream.Write(chunkHead, 0, chunkHead.Length);
                        stream.Write(payload, 0, payload.Length);
                        stream.Write(new byte[] { (byte)'\r', (byte)'\n' }, 0, 2);
                        stream.Flush();

                        // Keep open briefly until token rotates or test stops
                        DateTime holdUntil = DateTime.UtcNow.AddSeconds(4);
                        while (!stopServer.Value && activeToken == token1 && DateTime.UtcNow < holdUntil) {
                            Thread.Sleep(25);
                        }
                    }
                }
            }) { IsBackground = true };
            serverThread.Start();

            ApiSnapshot received = null;
            var gotSnapshot = new ManualResetEventSlim(false);
            var gotUnauth = new ManualResetEventSlim(false);
            var gotSecondSnapshot = new ManualResetEventSlim(false);
            int snapCount = 0;

            using (var client = new LocalApiClient(sessionPath)) {
                client.SnapshotReceived += delegate(ApiSnapshot s) {
                    received = s;
                    int c = Interlocked.Increment(ref snapCount);
                    if (c == 1) gotSnapshot.Set();
                    else if (c >= 2) gotSecondSnapshot.Set();
                };
                client.StateChanged += delegate(ApiConnectionState st, string msg) {
                    if (st == ApiConnectionState.Unauthorized) gotUnauth.Set();
                };
                client.Start();

                Check(gotSnapshot.Wait(4000), "LocalApiClient connects and parses chunked SSE snapshot frame");
                Check(!rejectOriginObserved, "LocalApiClient never sends browser Origin header");
                Check(received != null && received.Devices != null && received.Devices.Count == 1 && received.Devices[0].Percent == 94 && received.Devices[0].Name == "ATK A9 Air+", "parsed live snapshot matches device battery and name");

                // Rotate token on server -> trigger 401 -> update api-session.json -> verify auto-recovery!
                activeToken = token2;
                client.TriggerReconnect();
                Check(gotUnauth.Wait(4000), "rotated token yields Unauthorized state");
                WriteSession(sessionPath, port, myPid, token2);
                Check(gotSecondSnapshot.Wait(5000), "updating api-session.json with rotated token automatically reconnects and delivers fresh snapshot");
            }

            stopServer.Value = true;
            serverThread.Join(1000);
            Check(connectionsAccepted >= 2, "mock loopback SSE server handled initial + rotated connections");
        } finally {
            listener.Stop();
        }
    }

    sealed class volatile_bool { public volatile bool Value; }

    static void WriteSession(string path, int port, int pid, string token) {
        string json = "{\"schema\":1,\"host\":\"127.0.0.1\",\"port\":" + port + ",\"rpcUrl\":\"http://127.0.0.1:" + port + "/rpc\",\"eventsUrl\":\"http://127.0.0.1:" + port + "/events\",\"token\":\"" + token + "\",\"pid\":" + pid + ",\"startedAtUtc\":\"2026-11-29T02:00:00Z\"}";
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }

    static void LayeredWindowClickThroughAndSettings() {
        // Atomic settings persistence + traversal sanitization
        string cfgPath = Path.Combine(outputDir, "plugin-settings.json");
        var st = new PluginSettings { SkinName = "../evil.json", AnchorXRatio = 0.25, AnchorYRatio = 0.75, ClickThrough = true, TopMost = true, OpacityPercent = 85 };
        PluginSettings.SaveAtomic(cfgPath, st);
        var loaded = PluginSettings.Load(cfgPath);
        Check(loaded.SkinName == "bento-glass.json" && loaded.ClickThrough && loaded.TopMost && loaded.OpacityPercent == 85 && Math.Abs(loaded.AnchorXRatio - 0.25) < 0.001, "PluginSettings saves atomically and sanitizes invalid skin path to bento-glass.json");

        // 0% transparent hit-test alpha vs click-through true alpha=0 check
        LoadedSkin minimal;
        string err;
        Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, "glass-minimal.json"), out minimal, out err), "load glass-minimal for alpha check");
        var snap = new ApiSnapshot {
            Schema = 1, DeviceCount = 1,
            Devices = new List<ApiDeviceSnapshot> { new ApiDeviceSnapshot { Id = "m1", Name = "ATK", Kind = "mouse", Capability = "battery", Percent = 88, Online = true } }
        };
        Size lsz = SkinRenderer.ComputeLogicalSize(minimal.Document, snap, ApiConnectionState.Connected);
        using (var unlockedBmp = DibLayeredSurface.RenderToBitmap(lsz, 1.0f, delegate(Graphics g, SizeF sz) {
            SkinRenderer.Paint(g, sz, minimal, snap, ApiConnectionState.Connected, "", false, false, "");
        })) {
            Check(unlockedBmp.GetPixel(lsz.Width / 2, 2).A >= 1, "unlocked 0% transparent skin keeps alpha=1 hit-test backing inside canvas");
        }
        using (var lockedBmp = DibLayeredSurface.RenderToBitmap(lsz, 1.0f, delegate(Graphics g, SizeF sz) {
            SkinRenderer.Paint(g, sz, minimal, snap, ApiConnectionState.Connected, "", true, false, "");
        })) {
            Check(lockedBmp.GetPixel(lsz.Width / 2, 2).A == 0, "click-through 0% transparent skin omits alpha=1 backing pixels");
        }

        // Live LayeredSkinWindow Win32 WS_EX_TRANSPARENT + WM_NCHITTEST + Ctrl+LeftAlt temp unlock + WM_CANCELMODE + Rescue
        using (var menu = new ContextMenuStrip())
        using (var win = new LayeredSkinWindow(menu, true, false, 0.8, 0.1, "", 100)) {
            win.Show();
            win.ApplyViewState(minimal, snap, ApiConnectionState.Connected, "", "");
            Application.DoEvents();
            Check(win.IsClickThroughActive && (ReadNativeExStyle(win.Handle) & WS_EX_TRANSPARENT) != 0, "LayeredSkinWindow enables native WS_EX_TRANSPARENT when click-through is configured");
            Check(SendMessage(win.Handle, 0x0084, IntPtr.Zero, IntPtr.Zero) == new IntPtr(-1), "WM_NCHITTEST returns HTTRANSPARENT while click-through is active");

            win.EvaluateTempUnlockTick(true);
            Application.DoEvents();
            Check(win.IsTempUnlocked && !win.IsClickThroughActive && (ReadNativeExStyle(win.Handle) & WS_EX_TRANSPARENT) == 0, "Ctrl+LeftAlt near window clears WS_EX_TRANSPARENT temporarily");

            win.EvaluateTempUnlockTick(false);
            Application.DoEvents();
            Check(!win.IsTempUnlocked && win.IsClickThroughActive && (ReadNativeExStyle(win.Handle) & WS_EX_TRANSPARENT) != 0, "releasing Ctrl+LeftAlt restores native WS_EX_TRANSPARENT");

            // Stuck drag cleared by WM_CANCELMODE
            win.GetType().GetField("dragging", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(win, true);
            win.EvaluateTempUnlockTick(false);
            Check(!win.IsClickThroughActive, "dragging suspends click-through");
            SendMessage(win.Handle, 0x001F, IntPtr.Zero, IntPtr.Zero);
            Application.DoEvents();
            Check(!(bool)win.GetType().GetField("dragging", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(win) && win.IsClickThroughActive, "WM_CANCELMODE resets stuck drag state and restores click-through");

            win.ResetPositionAndUnlock();
            Application.DoEvents();
            Check(!win.IsClickThroughActive && (ReadNativeExStyle(win.Handle) & WS_EX_TRANSPARENT) == 0, "ResetPositionAndUnlock unlocks click-through cleanly");

            // Verify ReloadRequested and ExitRequested named Win32 messages dispatch cleanly
            int reloadCount = 0;
            int exitCount = 0;
            win.ReloadRequested += delegate { reloadCount++; };
            win.ExitRequested += delegate { exitCount++; };
            SendMessage(win.Handle, (int)LayeredSkinWindow.ReloadMessageId, IntPtr.Zero, IntPtr.Zero);
            SendMessage(win.Handle, (int)LayeredSkinWindow.ExitMessageId, IntPtr.Zero, IntPtr.Zero);
            Application.DoEvents();
            Check(reloadCount == 1 && exitCount == 1, "ReloadMessageId and ExitMessageId dispatch events for Control Center IPC");
        }
        minimal.Dispose();
    }

    static void NamedEventIpcReloadRescueExit() {
        // Guard: skip live named-event collision only if a real user plugin is already holding the same session events;
        // otherwise verify end-to-end SkinPluginContext reload, rescue, and exit via named EventWaitHandles.
        EventWaitHandle probe = null;
        bool externalRunning = false;
        try {
            externalRunning = EventWaitHandle.TryOpenExisting(SkinPluginContext.ReloadEventName, EventWaitHandleRights.Modify, out probe);
        } catch (UnauthorizedAccessException) {
            externalRunning = true;
        } finally {
            if (probe != null) probe.Dispose();
        }
        if (externalRunning) {
            Console.WriteLine("SKIP live named-event test because another SkinPluginContext owns session events");
            return;
        }

        string tempDir = Path.Combine(outputDir, "ipc-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string settingsFile = Path.Combine(tempDir, "settings.json");
        string missingSession = Path.Combine(tempDir, "no-session.json");
        PluginSettings.SaveAtomic(settingsFile, new PluginSettings {
            SkinName = "bento-glass.json",
            ClickThrough = true,
            TopMost = false,
            OpacityPercent = 100
        });

        bool exited = false;
        using (var ctx = new SkinPluginContext(skinsDir, null, settingsFile, missingSession, null, false)) {
            ctx.ThreadExit += delegate { exited = true; };
            Application.DoEvents();

            var settingsField = typeof(SkinPluginContext).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic);
            var curSettings = (PluginSettings)settingsField.GetValue(ctx);
            Check(String.Equals(curSettings.SkinName, "bento-glass.json", StringComparison.OrdinalIgnoreCase), "context boots with bento-glass.json");

            // 1. External skin switch via settings.json + ReloadEventName
            PluginSettings.SaveAtomic(settingsFile, new PluginSettings {
                SkinName = "daylight-glass.json",
                ClickThrough = true,
                TopMost = true,
                OpacityPercent = 85
            });
            using (var ev = EventWaitHandle.OpenExisting(SkinPluginContext.ReloadEventName, EventWaitHandleRights.Modify)) {
                Check(ev.Set(), "signal ReloadEventName");
            }
            for (int i = 0; i < 40 && !String.Equals(curSettings.SkinName, "daylight-glass.json", StringComparison.OrdinalIgnoreCase); i++) {
                Thread.Sleep(25);
                Application.DoEvents();
            }
            Check(String.Equals(curSettings.SkinName, "daylight-glass.json", StringComparison.OrdinalIgnoreCase) && curSettings.TopMost && curSettings.OpacityPercent == 85,
                "named reload event switches active skin and options immediately");

            // 2. External rescue unlocks click-through
            using (var ev = EventWaitHandle.OpenExisting(SkinPluginContext.RescueEventName, EventWaitHandleRights.Modify)) {
                Check(ev.Set(), "signal RescueEventName");
            }
            for (int i = 0; i < 40 && curSettings.ClickThrough; i++) {
                Thread.Sleep(25);
                Application.DoEvents();
            }
            Check(!curSettings.ClickThrough, "named rescue event unlocks click-through immediately");

            // 3. External exit terminates context cleanly
            using (var ev = EventWaitHandle.OpenExisting(SkinPluginContext.ExitEventName, EventWaitHandleRights.Modify)) {
                Check(ev.Set(), "signal ExitEventName");
            }
            for (int i = 0; i < 40 && !exited; i++) {
                Thread.Sleep(25);
                Application.DoEvents();
            }
            Check(exited, "named exit event triggers SkinPluginContext.ExitThread cleanly");
        }
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch (IOException ex) { Console.Error.WriteLine("ipc temp cleanup: " + ex.Message); }
    }

    static void ThemedPluginContextMenuRender() {
        var prevDark = PluginContextMenu.DarkOverrideForTest;
        var prevStyle = PluginContextMenu.StyleOverrideForTest;
        try {
            PluginContextMenu.StyleOverrideForTest = "graphite";
            using (var menu = new ContextMenuStrip()) {
                PluginContextMenu.Apply(menu);
                var skinsSub = new ToolStripMenuItem("切换透明皮肤");
                skinsSub.DropDownItems.Add(new ToolStripMenuItem("bento-glass") { Checked = true });
                skinsSub.DropDownItems.Add(new ToolStripMenuItem("daylight-glass"));
                skinsSub.DropDownItems.Add(new ToolStripMenuItem("mond-minimal"));
                menu.Items.Add(skinsSub);
                menu.Items.Add(new ToolStripMenuItem("重新加载皮肤"));
                menu.Items.Add(new ToolStripMenuItem("打开自定义皮肤目录"));
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(new ToolStripMenuItem("锁定位置（鼠标穿透）") { Checked = true });
                menu.Items.Add(new ToolStripMenuItem("总在最前"));
                menu.Items.Add(new ToolStripMenuItem("归位并解锁"));
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(new ToolStripMenuItem("重连 MyFinder 本机接口"));
                menu.Items.Add(new ToolStripMenuItem("退出透明皮肤插件"));

                PluginContextMenu.DarkOverrideForTest = true;
                PluginContextMenu.SyncMenuTheme(menu);
                var subDrop = skinsSub.DropDown as ToolStripDropDownMenu;
                Check(!menu.ShowImageMargin && menu.ShowCheckMargin, "root menu hides legacy image gutter and enables check margin");
                Check(subDrop != null && !subDrop.ShowImageMargin && subDrop.ShowCheckMargin && ReferenceEquals(subDrop.Renderer, menu.Renderer),
                    "submenu shares Fluent renderer without legacy image gutter");

                menu.Show(new Point(-3000, -3000));
                Application.DoEvents();
                Bitmap darkShot = new Bitmap(Math.Max(1, menu.Width), Math.Max(1, menu.Height));
                menu.DrawToBitmap(darkShot, new Rectangle(0, 0, menu.Width, menu.Height));
                menu.Close();

                PluginContextMenu.DarkOverrideForTest = false;
                PluginContextMenu.SyncMenuTheme(menu);
                menu.Show(new Point(-3000, -3000));
                Application.DoEvents();
                Bitmap lightShot = new Bitmap(Math.Max(1, menu.Width), Math.Max(1, menu.Height));
                menu.DrawToBitmap(lightShot, new Rectangle(0, 0, menu.Width, menu.Height));
                menu.Close();

                int gap = 24, pad = 20;
                int cw = pad * 2 + darkShot.Width + gap + lightShot.Width;
                int ch = pad * 2 + Math.Max(darkShot.Height, lightShot.Height);
                string outFile = Path.Combine(outputDir, "plugin-context-menu-dark-light.png");
                using (var sheet = new Bitmap(cw, ch))
                using (var g = Graphics.FromImage(sheet)) {
                    using (var lb = new SolidBrush(Color.FromArgb(24, 26, 30))) g.FillRectangle(lb, 0, 0, cw / 2, ch);
                    using (var rb = new SolidBrush(Color.FromArgb(238, 241, 246))) g.FillRectangle(rb, cw / 2, 0, cw - cw / 2, ch);
                    g.DrawImageUnscaled(darkShot, pad, pad);
                    g.DrawImageUnscaled(lightShot, pad + darkShot.Width + gap, pad);
                    sheet.Save(outFile, ImageFormat.Png);
                }
                darkShot.Dispose();
                lightShot.Dispose();
                Check(File.Exists(outFile) && new FileInfo(outFile).Length > 1024, "rendered plugin Fluent context menu dark/light showcase");
            }
        } finally {
            PluginContextMenu.DarkOverrideForTest = prevDark;
            PluginContextMenu.StyleOverrideForTest = prevStyle;
        }
    }

    static void VisualShowcaseAndColdStartRender() {
        int rc = Program.RenderPreviewSheet(skinsDir, outputDir);
        string sheetFile = Path.Combine(outputDir, "phase2-skins-wallpapers-showcase.png");
        string cardsFile = Path.Combine(outputDir, "phase2-v11-6cards-showcase.png");
        Check(rc == 0 && File.Exists(sheetFile) && new FileInfo(sheetFile).Length > 4000, "multi-wallpaper classic showcase PNG rendered");
        Check(File.Exists(cardsFile) && new FileInfo(cardsFile).Length > 10000, "v1.1 6-card high-DPI showcase PNG rendered");

        // Also render cold-start onboarding, unauthorized, offline badge, and reload-error states
        LoadedSkin sk;
        string err;
        Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, "vertical-bars-card.json"), out sk, out err), "load skin for states showcase");
        var snap = new ApiSnapshot {
            Schema = 1, DeviceCount = 2,
            Devices = new List<ApiDeviceSnapshot> {
                new ApiDeviceSnapshot { Id = "m1", Name = "ATK A9 Air+", Kind = "mouse", Capability = "battery", Percent = 82, Online = true },
                new ApiDeviceSnapshot { Id = "h1", Name = "ROG Delta II", Kind = "headset", Capability = "battery", Percent = 14, Low = true, Online = true }
            }
        };
        using (var stateBmp = new Bitmap(680, 310, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(stateBmp)) {
            g.Clear(Color.FromArgb(24, 32, 46));
            Size waitSz = SkinRenderer.ComputeLogicalSize(sk.Document, null, ApiConnectionState.WaitingForApi);
            using (var b = DibLayeredSurface.RenderToBitmap(waitSz, 1.0f, delegate(Graphics sg, SizeF sz) {
                SkinRenderer.Paint(sg, sz, sk, null, ApiConnectionState.WaitingForApi, "请在「控制中心 → 设置」开启本机只读开放接口", false, false, "");
            })) g.DrawImageUnscaled(b, 20, 20);

            Size unauthSz = SkinRenderer.ComputeLogicalSize(sk.Document, null, ApiConnectionState.Unauthorized);
            using (var b = DibLayeredSurface.RenderToBitmap(unauthSz, 1.0f, delegate(Graphics sg, SizeF sz) {
                SkinRenderer.Paint(sg, sz, sk, null, ApiConnectionState.Unauthorized, "会话令牌已过期，等待自动刷新", false, false, "");
            })) g.DrawImageUnscaled(b, 350, 20);

            Size cardSz = SkinRenderer.ComputeLogicalSize(sk.Document, snap, ApiConnectionState.Offline);
            using (var b = DibLayeredSurface.RenderToBitmap(cardSz, 1.0f, delegate(Graphics sg, SizeF sz) {
                SkinRenderer.Paint(sg, sz, sk, snap, ApiConnectionState.Offline, "", true, false, "");
            })) g.DrawImageUnscaled(b, 20, 100);

            Size errSz = SkinRenderer.ComputeLogicalSize(sk.Document, snap, ApiConnectionState.Connected, "JSON 语法错误");
            using (var b = DibLayeredSurface.RenderToBitmap(errSz, 1.0f, delegate(Graphics sg, SizeF sz) {
                SkinRenderer.Paint(sg, sz, sk, snap, ApiConnectionState.Connected, "", false, true, "JSON 语法错误");
            })) g.DrawImageUnscaled(b, 350, 100);

            string statesFile = Path.Combine(outputDir, "phase2-states-showcase.png");
            stateBmp.Save(statesFile, ImageFormat.Png);
            Check(File.Exists(statesFile) && new FileInfo(statesFile).Length > 2000, "cold-start / offline / error states showcase PNG rendered");
        }
        sk.Dispose();

        // Narrow 1-device vs 2-device header anti-overlap regression (bento-glass + analog-rack)
        var oneDevSnap = new ApiSnapshot {
            Schema = 1, DeviceCount = 1,
            Devices = new List<ApiDeviceSnapshot> {
                new ApiDeviceSnapshot { Id = "m1", Name = "ATK A9 Air+", Kind = "mouse", Transport = "2.4 GHz", Capability = "battery", Percent = 65, Online = true }
            }
        };
        var twoDevSnap = new ApiSnapshot {
            Schema = 1, DeviceCount = 2,
            Devices = new List<ApiDeviceSnapshot> {
                new ApiDeviceSnapshot { Id = "m1", Name = "ATK A9 Air+", Kind = "mouse", Transport = "2.4 GHz", Capability = "battery", Percent = 65, Online = true },
                new ApiDeviceSnapshot { Id = "k1", Name = "VGN Neon75", Kind = "keyboard", Transport = "2.4 GHz", Capability = "battery", Percent = 42, Online = true }
            }
        };
        LoadedSkin bento, rack;
        Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, "bento-glass.json"), out bento, out err), "load bento-glass for narrow overlap check");
        Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, "analog-rack.json"), out rack, out err), "load analog-rack for narrow overlap check");
        using (var probeBmp = new Bitmap(16, 16, PixelFormat.Format32bppArgb))
        using (var pg = Graphics.FromImage(probeBmp)) {
            Size bento1Sz = SkinRenderer.ComputeLogicalSize(bento.Document, oneDevSnap, ApiConnectionState.Connected);
            var bento1Plan = SkinRenderer.ResolveRootElementLayout(pg, bento.Document.Elements, bento1Sz, bento.Document.Canvas.Padding, oneDevSnap.Devices[0], oneDevSnap);
            Check(!bento1Plan[0].Skip && !bento1Plan[1].Skip && bento1Plan[2].Skip && bento1Plan[3].Skip, "bento-glass 1-device hides colliding right summary pill while keeping header title clean");

            Size bento2Sz = SkinRenderer.ComputeLogicalSize(bento.Document, twoDevSnap, ApiConnectionState.Connected);
            var bento2Plan = SkinRenderer.ResolveRootElementLayout(pg, bento.Document.Elements, bento2Sz, bento.Document.Canvas.Padding, twoDevSnap.Devices[0], twoDevSnap);
            Check(!bento2Plan[0].Skip && !bento2Plan[1].Skip && !bento2Plan[2].Skip && !bento2Plan[3].Skip && bento2Plan[1].Rect.Right <= bento2Plan[2].Rect.Left - 5.5f, "bento-glass 2-device keeps both header title and right summary pill with clean gap");

            Size rack1Sz = SkinRenderer.ComputeLogicalSize(rack.Document, oneDevSnap, ApiConnectionState.Connected);
            var rack1Plan = SkinRenderer.ResolveRootElementLayout(pg, rack.Document.Elements, rack1Sz, rack.Document.Canvas.Padding, oneDevSnap.Devices[0], oneDevSnap);
            Check(!rack1Plan[1].Skip && !rack1Plan[2].Skip && rack1Plan[1].Rect.Right <= rack1Plan[2].Rect.Left - 5.5f, "analog-rack 1-device clamps left header title so it never collides with LIVE badge");
        }
        using (var narrowBmp = new Bitmap(760, 260, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(narrowBmp)) {
            g.Clear(Color.FromArgb(30, 41, 59));
            Size b1 = SkinRenderer.ComputeLogicalSize(bento.Document, oneDevSnap, ApiConnectionState.Connected);
            using (var b = DibLayeredSurface.RenderToBitmap(b1, 1.0f, delegate(Graphics sg, SizeF sz) {
                SkinRenderer.Paint(sg, sz, bento, oneDevSnap, ApiConnectionState.Connected, "", false, false, "");
            })) g.DrawImageUnscaled(b, 20, 20);

            Size b2 = SkinRenderer.ComputeLogicalSize(bento.Document, twoDevSnap, ApiConnectionState.Connected);
            using (var b = DibLayeredSurface.RenderToBitmap(b2, 1.0f, delegate(Graphics sg, SizeF sz) {
                SkinRenderer.Paint(sg, sz, bento, twoDevSnap, ApiConnectionState.Connected, "", false, false, "");
            })) g.DrawImageUnscaled(b, 210, 20);

            Size r1 = SkinRenderer.ComputeLogicalSize(rack.Document, oneDevSnap, ApiConnectionState.Connected);
            using (var b = DibLayeredSurface.RenderToBitmap(r1, 1.0f, delegate(Graphics sg, SizeF sz) {
                SkinRenderer.Paint(sg, sz, rack, oneDevSnap, ApiConnectionState.Connected, "", false, false, "");
            })) g.DrawImageUnscaled(b, 560, 20);

            string narrowFile = Path.Combine(outputDir, "skin-narrow-header-fix.png");
            narrowBmp.Save(narrowFile, ImageFormat.Png);
            Check(File.Exists(narrowFile) && new FileInfo(narrowFile).Length > 2000, "narrow 1-device vs 2-device header fix showcase PNG rendered");
        }
        bento.Dispose();
        rack.Dispose();
    }

    [STAThread]
    static int Main(string[] args) {
        outputDir = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Path.GetTempPath(), "myfinder-skin-widget-tests");
        skinsDir = args.Length > 1 ? Path.GetFullPath(args[1]) : Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "skins"));
        Directory.CreateDirectory(outputDir);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();

        Run("JSON skin schema, CSS colors, templates, and PNG/path security", SkinSchemaAndSecurity);
        Run("GetExtendedTcpTable PID port guard and live chunked SSE + 401 rotation", LoopbackPortGuardAndLiveSse);
        Run("LayeredSkinWindow click-through, Ctrl+LeftAlt unlock, WM_CANCELMODE, atomic settings", LayeredWindowClickThroughAndSettings);
        Run("named EventWaitHandle IPC reload, rescue, and graceful exit", NamedEventIpcReloadRescueExit);
        Run("PluginContextMenu Fluent dark/light styling and submenu sync", ThemedPluginContextMenuRender);
        Run("multi-wallpaper 4-skin & cold-start/offline visual showcase", VisualShowcaseAndColdStartRender);

        Console.WriteLine(checks + " checks, " + failures + " failed groups");
        return failures == 0 ? 0 : 1;
    }
}
