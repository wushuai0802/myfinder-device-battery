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

static partial class SkinWidgetTests {
    const int GWL_EXSTYLE = -20;
    const long WS_EX_TRANSPARENT = 0x00000020L;

    [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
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
            "bento-glass.json", "ink-crystal.json", "braun-ceramic.json", "nothing-matrix.json", "analog-rack.json", "cyber-telemetry.json", "mond-minimal.json",
            "pro-telemetry-dock.json", "tws-earbuds-studio.json",
            "glass-minimal.json", "neon-hud-rings.json", "vertical-bars-card.json", "desktop-corner-grid.json", "obsidian-ultra-slim.json",
            "supporter-obsidian-carbon.json", "supporter-aurora-pulse.json", "supporter-champagne-acoustic.json", "supporter-holo-prism.json", "supporter-split-flap.json",
            "supporter-neo-brutal.json", "supporter-amber-glass.json", "supporter-sakura-bloom.json", "supporter-starlit-ink.json", "supporter-cyber-hud.json"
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

        // Surrogate-safe sanitization, zero/negative maxLen guard, author/fontFamily sanitization, and colorStops cap
        Check(SkinSecurity.SanitizeUntrustedText("hello", 0) == "" && SkinSecurity.SanitizeUntrustedText("hello", -5) == "", "SanitizeUntrustedText handles non-positive maxLen cleanly");
        string emojiTrunc = SkinSecurity.SanitizeUntrustedText("12345678😀9", 9);
        Check(emojiTrunc == "12345678", "SanitizeUntrustedText never splits UTF-16 surrogate pair at maxLen boundary");
        var emojiDev = new ApiDeviceSnapshot { Name = "12345678😀EXTRA", Kind = "mouse", Transport = "1234😀X", Percent = 50, Online = true };
        string expandedShort = SkinTemplateEngine.Expand("{shortName}|{transportShort}", emojiDev, snap);
        Check(!expandedShort.Contains("\uD83D") && expandedShort == "12345678…|1234", "shortName and transportShort never emit unpaired high surrogates");

        byte[] unsanitizedMeta = Encoding.UTF8.GetBytes("{\"schema\":1,\"id\":\"s1\",\"name\":\"S1\",\"author\":\"Auth\\u202E\\r\\nName\",\"canvas\":{},\"layout\":{\"mode\":\"horizontal\"},\"elements\":[{\"type\":\"text\",\"fontFamily\":\"Segoe\\u202E\\nUI\",\"text\":\"hi\"}]}");
        LoadedSkin metaSkin;
        Check(SkinLoader.TryLoadFromBytes(unsanitizedMeta, "meta.json", tmpSkinDir, out metaSkin, out parseErr), "skin with dirty author/fontFamily loads with sanitized metadata");
        Check(metaSkin.Document.Author == "AuthName" && metaSkin.Document.Elements[0].FontFamily == "SegoeUI", "author and fontFamily strip control and bidi characters");
        metaSkin.Dispose();

        var stopSb = new StringBuilder();
        stopSb.Append("{\"schema\":1,\"id\":\"stops\",\"name\":\"stops\",\"canvas\":{},\"layout\":{\"mode\":\"horizontal\"},\"elements\":[{\"type\":\"bar\",\"x\":0,\"y\":0,\"width\":40,\"height\":8,\"colorStops\":[");
        for (int s = 0; s < SkinSecurity.MaxColorStops + 1; s++) {
            if (s > 0) stopSb.Append(',');
            stopSb.Append("{\"at\":").Append(s).Append(",\"color\":\"#112233\"}");
        }
        stopSb.Append("]}]}");
        Check(!SkinLoader.TryLoadFromBytes(Encoding.UTF8.GetBytes(stopSb.ToString()), "stops.json", tmpSkinDir, out invalidSkin, out parseErr) && parseErr.Contains("colorStops"), "excessive colorStops count rejected");

        // TryLoadFromFile rejects directory, empty/oversize file, and junction/reparse paths; TryLoadSafePng rejects empty root
        Check(!SkinLoader.TryLoadFromFile(tmpSkinDir, out invalidSkin, out parseErr), "TryLoadFromFile rejects directory path");
        string oversizeSkinPath = Path.Combine(tmpSkinDir, "oversize.json");
        File.WriteAllBytes(oversizeSkinPath, new byte[SkinSecurity.MaxJsonBytes + 32]);
        Check(!SkinLoader.TryLoadFromFile(oversizeSkinPath, out invalidSkin, out parseErr), "TryLoadFromFile rejects files exceeding MaxJsonBytes");
        Check(!SkinSecurity.TryLoadSafePng("", "badge.png", ref budget, out badBmp, out imgErr), "TryLoadSafePng rejects empty skinRootDir safely");
        string juncLink = Path.Combine(tmpSkinDir, "skin-junc");
        string juncTarget = Path.Combine(tmpSkinDir, "skin-real");
        string innerEscapeLink = Path.Combine(tmpSkinDir, "inner-escape");
        Directory.CreateDirectory(juncTarget);
        File.Copy(Path.Combine(skinsDir, "bento-glass.json"), Path.Combine(juncTarget, "linked.json"), true);
        using (var tinyJunc = new Bitmap(8, 8, PixelFormat.Format32bppPArgb)) tinyJunc.Save(Path.Combine(juncTarget, "icon.png"), ImageFormat.Png);
        var jpsi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe")) {
            Arguments = "-NoProfile -Command \"New-Item -ItemType Junction -Path '" + juncLink.Replace("'", "''") + "' -Target '" + juncTarget.Replace("'", "''") + "' -ErrorAction Stop | Out-Null; New-Item -ItemType Junction -Path '" + innerEscapeLink.Replace("'", "''") + "' -Target '" + juncTarget.Replace("'", "''") + "' -ErrorAction Stop | Out-Null\"",
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        };
        using (var jp = Process.Start(jpsi)) { Check(jp != null && jp.WaitForExit(10000) && jp.ExitCode == 0, "create skin junction fixtures"); }
        try {
            // Red Line 2: ancestor directory junction (e.g. redirected %LocalAppData%) must still load legitimate skin JSON & PNG
            LoadedSkin ancestorJuncSkin;
            Check(SkinLoader.TryLoadFromFile(Path.Combine(juncLink, "linked.json"), out ancestorJuncSkin, out parseErr) && ancestorJuncSkin != null, "TryLoadFromFile allows skin JSON beneath an ancestor directory junction: " + parseErr);
            if (ancestorJuncSkin != null) ancestorJuncSkin.Dispose();
            long juncBudget = 0;
            Bitmap juncPng;
            Check(SkinSecurity.TryLoadSafePng(juncLink, "icon.png", ref juncBudget, out juncPng, out imgErr) && juncPng != null, "TryLoadSafePng allows PNG inside skin directory mounted via ancestor junction: " + imgErr);
            if (juncPng != null) juncPng.Dispose();
            // Anti-escape: an inner junction inside skinRootDir must still be rejected
            long escBudget = 0;
            Bitmap escPng;
            Check(!SkinSecurity.TryLoadSafePng(tmpSkinDir, "inner-escape/icon.png", ref escBudget, out escPng, out imgErr) && escPng == null, "TryLoadSafePng rejects PNG traversed through an inner junction inside skin root");
        } finally {
            try { if (Directory.Exists(juncLink) && (File.GetAttributes(juncLink) & FileAttributes.ReparsePoint) != 0) Directory.Delete(juncLink, false); } catch { }
            try { if (Directory.Exists(innerEscapeLink) && (File.GetAttributes(innerEscapeLink) & FileAttributes.ReparsePoint) != 0) Directory.Delete(innerEscapeLink, false); } catch { }
        }

        // Untrusted doc.Id with invalid path chars and omitted doc.Name must not throw ArgumentException
        byte[] dirtyIdJson = Encoding.UTF8.GetBytes("{\"schema\":1,\"id\":\"bad|name<>\\\"skin.json\",\"canvas\":{},\"layout\":{\"mode\":\"horizontal\"},\"elements\":[{\"type\":\"text\",\"text\":\"ok\"}]}");
        LoadedSkin dirtyIdSkin;
        Check(SkinLoader.TryLoadFromBytes(dirtyIdJson, "dirty-id.json", tmpSkinDir, out dirtyIdSkin, out parseErr) && dirtyIdSkin != null && !String.IsNullOrEmpty(dirtyIdSkin.Document.Name), "TryLoadFromBytes sanitizes invalid path characters in doc.Id without throwing ArgumentException");
        if (dirtyIdSkin != null) dirtyIdSkin.Dispose();

        // System32 P/Invoke pinning across all plugin modules
        Action<Type, int, string> checkPluginSys32 = delegate(Type targetType, int expected, string label) {
            int count = 0;
            bool allSys32 = true;
            foreach (var mi in targetType.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)) {
                if (Attribute.IsDefined(mi, typeof(DllImportAttribute))) {
                    count++;
                    var sp = (DefaultDllImportSearchPathsAttribute)Attribute.GetCustomAttribute(mi, typeof(DefaultDllImportSearchPathsAttribute));
                    if (sp == null || sp.Paths != DllImportSearchPath.System32) allSys32 = false;
                }
            }
            Check(count == expected && allSys32, label + " pins all " + expected + " Win32 P/Invokes to DllImportSearchPath.System32");
        };
        checkPluginSys32(typeof(NativeDpi), 2, "NativeDpi");
        checkPluginSys32(typeof(DibLayeredSurface), 13, "DibLayeredSurface");
        checkPluginSys32(typeof(LayeredSkinWindow), 10, "LayeredSkinWindow");
        checkPluginSys32(typeof(LoopbackPortGuard), 1, "LoopbackPortGuard");
        checkPluginSys32(typeof(PluginContextMenu), 1, "PluginContextMenu");
        checkPluginSys32(typeof(SkinPluginContext), 1, "SkinPluginContext");
        checkPluginSys32(typeof(Program), 3, "Program");
        checkPluginSys32(typeof(SkinSecurity), 5, "SkinSecurity");

        // Bounded SSE line reader & long chunk-extension framing checks
        using (var sr = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(new string('A', 200))), Encoding.UTF8)) {
            bool tooLong;
            string line = LocalApiClient.ReadLineBounded(sr, 64, out tooLong);
            Check(tooLong && line == null, "LocalApiClient.ReadLineBounded rejects oversized unterminated SSE line before unbounded buffering");
        }
        var chunkedType = typeof(LocalApiClient).GetNestedType("ChunkedReadStream", BindingFlags.NonPublic);
        Check(chunkedType != null, "LocalApiClient.ChunkedReadStream exists");
        string longExtPayload = "5;" + new string('x', 180) + "\r\nhello\r\n0\r\n\r\n";
        using (var rawMs = new MemoryStream(Encoding.ASCII.GetBytes(longExtPayload)))
        using (var cs = (Stream)Activator.CreateInstance(chunkedType, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { rawMs }, null))
        using (var csr = new StreamReader(cs, Encoding.ASCII)) {
            Check(csr.ReadToEnd() == "hello", "ChunkedReadStream drains >128-byte chunk extension headers cleanly without corrupting body");
        }

        // CreateFontSafe survives nonexistent / unsupported-style font families without throwing
        using (var safeFont = SkinRenderer.CreateFontSafe("NoSuchFontFamily_12345", 12f, true)) {
            Check(safeFont != null, "SkinRenderer.CreateFontSafe returns fallback font cleanly");
        }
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
            var watchField = win.GetType().GetField("unlockWatchTimer", BindingFlags.Instance | BindingFlags.NonPublic);
            var watchTimer = (System.Windows.Forms.Timer)watchField.GetValue(win);
            Check(watchTimer.Enabled && watchTimer.Interval == 250, "click-through keeps Ctrl+LeftAlt watch timer armed at 250ms while resting");
            Check(SendMessage(win.Handle, 0x0084, IntPtr.Zero, IntPtr.Zero) == new IntPtr(-1), "WM_NCHITTEST returns HTTRANSPARENT while click-through is active");

            win.EvaluateTempUnlockTick(true);
            Application.DoEvents();
            Check(win.IsTempUnlocked && !win.IsClickThroughActive && (ReadNativeExStyle(win.Handle) & WS_EX_TRANSPARENT) == 0, "Ctrl+LeftAlt near window clears WS_EX_TRANSPARENT temporarily");
            Check(watchTimer.Enabled && watchTimer.Interval == 50, "active temp-unlock tightens watch timer to 50ms");

            win.EvaluateTempUnlockTick(false);
            Application.DoEvents();
            Check(!win.IsTempUnlocked && win.IsClickThroughActive && (ReadNativeExStyle(win.Handle) & WS_EX_TRANSPARENT) != 0, "releasing Ctrl+LeftAlt restores native WS_EX_TRANSPARENT");
            Check(watchTimer.Enabled && watchTimer.Interval == 250, "releasing temp-unlock relaxes watch timer back to 250ms");

            // Stuck drag cleared by WM_CANCELMODE
            win.GetType().GetField("dragging", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(win, true);
            win.EvaluateTempUnlockTick(false);
            Check(!win.IsClickThroughActive, "dragging suspends click-through");
            SendMessage(win.Handle, 0x001F, IntPtr.Zero, IntPtr.Zero);
            Application.DoEvents();
            Check(!(bool)win.GetType().GetField("dragging", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(win) && win.IsClickThroughActive, "WM_CANCELMODE resets stuck drag state and restores click-through");

            win.ResetPositionAndUnlock();
            Application.DoEvents();
            Check(!win.IsClickThroughActive && (ReadNativeExStyle(win.Handle) & WS_EX_TRANSPARENT) == 0 && !watchTimer.Enabled, "ResetPositionAndUnlock unlocks click-through and stops watch timer cleanly");

            // Verify ReloadRequested and ExitRequested named Win32 messages dispatch cleanly
            int reloadCount = 0;
            int exitCount = 0;
            win.ReloadRequested += delegate { reloadCount++; };
            win.ExitRequested += delegate { exitCount++; };
            SendMessage(win.Handle, (int)LayeredSkinWindow.ReloadMessageId, IntPtr.Zero, IntPtr.Zero);
            SendMessage(win.Handle, (int)LayeredSkinWindow.ExitMessageId, IntPtr.Zero, IntPtr.Zero);
            Application.DoEvents();
            Check(reloadCount == 1 && exitCount == 1, "ReloadMessageId and ExitMessageId dispatch events for Control Center IPC");

            // Verify 64-bit WParam on WM_WTSSESSION_CHANGE does not throw OverflowException
            if (IntPtr.Size == 8) {
                SendMessage(win.Handle, 0x02B1, new IntPtr(0x100000008L), IntPtr.Zero);
                Application.DoEvents();
                Check(!win.IsDisposed, "WM_WTSSESSION_CHANGE handles 64-bit WParam without OverflowException");
            }
        }
        // Verify DibLayeredSurface non-finite DPI, huge size clamping, and post-dispose LayeredSkinWindow safety
        Check(DibLayeredSurface.ComputePhysicalSize(new Size(120, 40), float.NaN) == new Size(120, 40), "ComputePhysicalSize sanitizes NaN dpiScale to 1x");
        Check(DibLayeredSurface.ComputePhysicalSize(new Size(120, 40), float.PositiveInfinity) == new Size(120, 40), "ComputePhysicalSize sanitizes Infinity dpiScale to 1x");
        Check(DibLayeredSurface.ComputePhysicalSize(new Size(int.MaxValue, int.MaxValue), 2f) == new Size(4096, 4096), "ComputePhysicalSize clamps huge logical sizes without int overflow");
        using (var nanBmp = DibLayeredSurface.RenderToBitmap(new Size(40, 20), float.NaN, delegate { })) {
            Check(nanBmp.Width == 40 && nanBmp.Height == 20, "RenderToBitmap succeeds with NaN dpiScale");
        }
        using (var sharedMenu = new ContextMenuStrip()) {
            var disposedWin = new LayeredSkinWindow(sharedMenu, true, false, 0.5, 0.5, "", 100);
            disposedWin.Dispose();
            disposedWin.ApplyViewState(minimal, snap, ApiConnectionState.Connected, "", "");
            disposedWin.ApplyWindowOptions(false, true, 80);
            disposedWin.ResetPositionAndUnlock();
            sharedMenu.Close();
            Check(disposedWin.IsDisposed, "disposed LayeredSkinWindow safely ignores post-dispose calls and unsubscribes shared menu Closed event");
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
                SkinName = "pro-telemetry-dock.json",
                ClickThrough = true,
                TopMost = true,
                OpacityPercent = 85
            });
            using (var ev = EventWaitHandle.OpenExisting(SkinPluginContext.ReloadEventName, EventWaitHandleRights.Modify)) {
                Check(ev.Set(), "signal ReloadEventName");
            }
            for (int i = 0; i < 40 && !String.Equals(curSettings.SkinName, "pro-telemetry-dock.json", StringComparison.OrdinalIgnoreCase); i++) {
                Thread.Sleep(25);
                Application.DoEvents();
            }
            Check(String.Equals(curSettings.SkinName, "pro-telemetry-dock.json", StringComparison.OrdinalIgnoreCase) && curSettings.TopMost && curSettings.OpacityPercent == 85,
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
            Check(File.ReadAllText(PluginExitState.PathName).Contains("host_exit"), "named host exit writes host_exit receipt");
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
                skinsSub.DropDownItems.Add(new ToolStripMenuItem("pro-telemetry-dock"));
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

            // Verify bounded settings probe (UTF-8 BOM, oversized >64KB rejection, retry after transient failure)
            string prevSettingsPath = PluginContextMenu.SettingsPathOverrideForTest;
            string probeFile = Path.Combine(outputDir, "plugin-ctx-settings-" + Guid.NewGuid().ToString("N") + ".json");
            try {
                PluginContextMenu.DarkOverrideForTest = null;
                PluginContextMenu.StyleOverrideForTest = null;
                PluginContextMenu.SettingsPathOverrideForTest = probeFile;
                PluginContextMenu.ResetSettingsCacheForTest();

                File.WriteAllText(probeFile, "{\"Theme\":\"light\",\"ThemeStyle\":\"amber\",\"FontSize\":\"large\"}", new UTF8Encoding(true));
                bool resolvedDark, resolvedLarge;
                var pal = PluginContextMenu.ResolvePalette(out resolvedDark, out resolvedLarge);
                // v2.3: the legacy v2.2 "amber" key migrates to the frozen "leica" theme (ThemeTokens6).
                Check(!resolvedDark && resolvedLarge && pal.Card.ToArgb() == MyFinder.SharedUi.ThemeTokens6.Get("leica", false).OpaqueSurface.ToArgb(),
                    "PluginContextMenu reads UTF-8 BOM theme/style/fontSize from settings file");

                // Oversized file (>64KB) must be rejected without clobbering previously valid cached theme
                File.WriteAllBytes(probeFile, new byte[70000]);
                File.SetLastWriteTimeUtc(probeFile, DateTime.UtcNow.AddSeconds(5));
                var palAfterOversize = PluginContextMenu.ResolvePalette(out resolvedDark, out resolvedLarge);
                Check(!resolvedDark && resolvedLarge && palAfterOversize.Card.ToArgb() == pal.Card.ToArgb(),
                    "PluginContextMenu rejects oversized >64KB settings file safely");

                // Omitted Theme/ThemeStyle keys reset cached style back to defaults instead of staying stale
                File.WriteAllText(probeFile, "{\"FontSize\":\"normal\"}", new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(probeFile, DateTime.UtcNow.AddSeconds(10));
                PluginContextMenu.DarkOverrideForTest = false;
                var palReset = PluginContextMenu.ResolvePalette(out resolvedDark, out resolvedLarge);
                Check(!resolvedLarge && palReset.Card.ToArgb() == Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF).ToArgb(),
                    "PluginContextMenu resets omitted ThemeStyle/FontSize to defaults");

                // Disposed ContextMenuStrip & null renderer event args do not throw
                var disposedMenu = new ContextMenuStrip();
                disposedMenu.Dispose();
                PluginContextMenu.Apply(disposedMenu);
                PluginContextMenu.SyncMenuTheme(disposedMenu);
                using (var nullArgMenu = new ContextMenuStrip()) {
                    PluginContextMenu.Apply(nullArgMenu);
                    var r = nullArgMenu.Renderer;
                    var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    foreach (string m in new[] {
                        "OnRenderToolStripBackground", "OnRenderToolStripBorder", "OnRenderMenuItemBackground",
                        "OnRenderItemText", "OnRenderItemCheck", "OnRenderSeparator", "OnRenderArrow"
                    }) {
                        r.GetType().GetMethod(m, flags).Invoke(r, new object[] { null });
                    }
                    Check(true, "PluginMenuRenderer overrides safely ignore null event args");
                }
            } finally {
                PluginContextMenu.SettingsPathOverrideForTest = prevSettingsPath;
                PluginContextMenu.ResetSettingsCacheForTest();
                try { if (File.Exists(probeFile)) File.Delete(probeFile); } catch (IOException ex) { Console.Error.WriteLine("probe cleanup: " + ex.Message); }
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
        Func<LoadedSkin, string, int> title = delegate(LoadedSkin s, string start) { return s.Document.Elements.FindIndex(delegate(SkinElement e) { return e.Type == "text" && (e.Text ?? "").StartsWith(start, StringComparison.Ordinal); }); };
        Func<LoadedSkin, string, int> badge = delegate(LoadedSkin s, string type) { return s.Document.Elements.FindIndex(delegate(SkinElement e) { return e.Type == type && String.Equals(e.Anchor, "topRight", StringComparison.OrdinalIgnoreCase); }); };
        int bentoTitle = title(bento, "外设"), bentoPill = badge(bento, "pill"), bentoSummary = badge(bento, "text"), rackTitle = title(rack, "PWR"), rackBadge = badge(rack, "rect");
        Check(bentoTitle >= 0 && bentoPill >= 0 && bentoSummary >= 0 && rackTitle >= 0 && rackBadge >= 0, "both headers still have a title and a right-hand badge");
        using (var probeBmp = new Bitmap(16, 16, PixelFormat.Format32bppArgb))
        using (var pg = Graphics.FromImage(probeBmp)) {
            Size bento1Sz = SkinRenderer.ComputeLogicalSize(bento.Document, oneDevSnap, ApiConnectionState.Connected);
            var bento1Plan = SkinRenderer.ResolveRootElementLayout(pg, bento.Document.Elements, bento1Sz, bento.Document.Canvas.Padding, oneDevSnap.Devices[0], oneDevSnap);
            Check(!bento1Plan[bentoTitle].Skip && bento1Plan[bentoPill].Skip && bento1Plan[bentoSummary].Skip, "bento-glass 1-device hides colliding right summary pill while keeping header title clean");

            Size bento2Sz = SkinRenderer.ComputeLogicalSize(bento.Document, twoDevSnap, ApiConnectionState.Connected);
            var bento2Plan = SkinRenderer.ResolveRootElementLayout(pg, bento.Document.Elements, bento2Sz, bento.Document.Canvas.Padding, twoDevSnap.Devices[0], twoDevSnap);
            Check(!bento2Plan[bentoTitle].Skip && !bento2Plan[bentoPill].Skip && !bento2Plan[bentoSummary].Skip && bento2Plan[bentoTitle].Rect.Right <= bento2Plan[bentoPill].Rect.Left - 5.5f, "bento-glass 2-device keeps both header title and right summary pill with clean gap");

            Size rack1Sz = SkinRenderer.ComputeLogicalSize(rack.Document, oneDevSnap, ApiConnectionState.Connected);
            var rack1Plan = SkinRenderer.ResolveRootElementLayout(pg, rack.Document.Elements, rack1Sz, rack.Document.Canvas.Padding, oneDevSnap.Devices[0], oneDevSnap);
            Check(!rack1Plan[rackTitle].Skip && !rack1Plan[rackBadge].Skip && rack1Plan[rackTitle].Rect.Right <= rack1Plan[rackBadge].Rect.Left - 5.5f, "analog-rack 1-device clamps left header title so it never collides with LIVE badge");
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

    static void VisualPreferencesAndMicroEventSse() {
        // 1. visualPreferences full, omitted enableMicroAnimations, and legacy snapshot backward compatibility
        string fullJson = "{\"schema\":1,\"generatedAtUtc\":\"2026-12-03T18:00:00Z\",\"appVersion\":\"1.4.2\",\"deviceCount\":1,"
            + "\"visualPreferences\":{\"style\":\"matrix\",\"semanticColorMode\":\"tricolor\",\"enableMicroAnimations\":false,\"taskbarSurfaceMode\":\"acrylic\",\"widgetSurfaceMode\":\"solid\"},"
            + "\"devices\":[{\"id\":\"m1\",\"name\":\"ATK\",\"kind\":\"mouse\",\"capability\":\"battery\",\"percent\":75,\"fresh\":true,\"online\":true}]}";
        ApiSnapshot fullSnap;
        Check(LocalApiClient.TryParseSnapshot(fullJson, out fullSnap) && fullSnap.VisualPreferences != null, "parses snapshot with full visualPreferences");
        Check(fullSnap.VisualPreferences.Style == "matrix"
            && fullSnap.VisualPreferences.SemanticColorMode == "tricolor"
            && !fullSnap.VisualPreferences.EnableMicroAnimations
            && fullSnap.VisualPreferences.TaskbarSurfaceMode == "acrylic"
            && fullSnap.VisualPreferences.WidgetSurfaceMode == "solid",
            "visualPreferences preserves all 5 fields accurately");

        string partialPrefsJson = "{\"schema\":1,\"deviceCount\":0,\"visualPreferences\":{\"style\":\"ring\",\"semanticColorMode\":\"MONO\"},\"devices\":[]}";
        ApiSnapshot partialSnap;
        Check(LocalApiClient.TryParseSnapshot(partialPrefsJson, out partialSnap) && partialSnap.VisualPreferences != null, "parses snapshot with partial visualPreferences");
        Check(partialSnap.VisualPreferences.EnableMicroAnimations
            && partialSnap.VisualPreferences.Style == "ring"
            && partialSnap.VisualPreferences.SemanticColorMode == "mono",
            "omitted enableMicroAnimations defaults to true and semanticColorMode normalizes case");

        string legacyJson = "{\"schema\":1,\"deviceCount\":0,\"devices\":[]}";
        ApiSnapshot legacySnap;
        Check(LocalApiClient.TryParseSnapshot(legacyJson, out legacySnap) && legacySnap.VisualPreferences != null, "legacy snapshot without visualPreferences parses cleanly");
        Check(legacySnap.VisualPreferences.EnableMicroAnimations
            && legacySnap.VisualPreferences.SemanticColorMode == "neutral"
            && legacySnap.VisualPreferences.Style == "native",
            "legacy snapshot without visualPreferences initializes safe defaults");

        ApiSnapshot english;
        Check(LocalApiClient.TryParseSnapshot("{\"schema\":1,\"visualPreferences\":{\"language\":\"en-US\"},\"devices\":[]}", out english),
            "host snapshot carries the plugin locale");
        try {
            PluginText.Apply(english.VisualPreferences);
            Check(AirPopRenderer.FormatPlaqueLabel(new AirPopPayload { EntitlementTier = "founder" }) == "Founder"
                && CompanionIds.Label(CompanionIds.AcousticConsole) == "Audio console"
                && ConsoleRenderer.ActiveOutputLabel(new ApiAudioState { ActiveOutput = "speaker" }) == "Speaker",
                "English Air-Pop and companion labels follow the host snapshot");
        } finally { PluginText.Apply(legacySnap.VisualPreferences); }
        Check(CompanionIds.Label(CompanionIds.AcousticConsole) == "声学微控台"
            && AirPopRenderer.FormatPlaqueLabel(new AirPopPayload { EntitlementTier = "coffee" }) == "咖啡会员",
            "a legacy host restores Chinese even after an English session");

        // 2. TryParseMicroEvent unit checks
        ApiMicroEvent badEv;
        Check(!LocalApiClient.TryParseMicroEvent("{\"schema\":1}", out badEv), "TryParseMicroEvent rejects missing type");
        Check(!LocalApiClient.TryParseMicroEvent("{broken", out badEv), "TryParseMicroEvent rejects malformed JSON");

        // 3. Live loopback SSE stream delivering snapshot + all 5 micro_event types
        string token = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(4);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        int myPid = Process.GetCurrentProcess().Id;
        string[] expectedTypes = { "charging_started", "battery_full", "device_connected", "device_disconnected", "first_adapted" };
        try {
            string sessionPath = Path.Combine(outputDir, "micro-event-session.json");
            WriteSession(sessionPath, port, myPid, token);
            var stopServer = new volatile_bool();
            var serverThread = new Thread((ThreadStart)delegate {
                while (!stopServer.Value) {
                    if (!listener.Pending()) { Thread.Sleep(15); continue; }
                    using (var client = listener.AcceptTcpClient())
                    using (var stream = client.GetStream()) {
                        stream.ReadTimeout = 3000;
                        byte[] buf = new byte[4096];
                        int n = stream.Read(buf, 0, buf.Length);
                        string req = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                        if (req.IndexOf("Authorization: Bearer " + token, StringComparison.Ordinal) < 0) continue;

                        byte[] hdr = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nCache-Control: no-store\r\n\r\n");
                        stream.Write(hdr, 0, hdr.Length);

                        var sb = new StringBuilder();
                        sb.Append("event: snapshot\ndata: ").Append(fullJson).Append("\n\n");
                        for (int i = 0; i < expectedTypes.Length; i++) {
                            string t = expectedTypes[i];
                            bool chg = t == "charging_started" || t == "battery_full";
                            int pct = t == "battery_full" ? 100 : 64;
                            sb.Append("event: micro_event\ndata: {\"schema\":1,\"type\":\"")
                                .Append(t).Append("\",\"deviceId\":\"dev-").Append(i)
                                .Append("\",\"name\":\"Mouse ").Append(i)
                                .Append("\",\"kind\":\"mouse\",\"percent\":").Append(pct)
                                .Append(",\"charging\":").Append(chg ? "true" : "false")
                                .Append(",\"timestampUtc\":\"2026-12-03T18:00:00Z\"}\n\n");
                        }
                        byte[] payload = Encoding.UTF8.GetBytes(sb.ToString());
                        stream.Write(payload, 0, payload.Length);
                        stream.Flush();

                        DateTime holdUntil = DateTime.UtcNow.AddSeconds(3);
                        while (!stopServer.Value && DateTime.UtcNow < holdUntil) Thread.Sleep(25);
                    }
                }
            }) { IsBackground = true };
            serverThread.Start();

            var receivedEvents = new List<ApiMicroEvent>();
            var allEventsDone = new ManualResetEventSlim(false);
            using (var client = new LocalApiClient(sessionPath)) {
                client.MicroEventReceived += delegate(ApiMicroEvent ev) {
                    lock (receivedEvents) {
                        receivedEvents.Add(ev);
                        if (receivedEvents.Count >= expectedTypes.Length) allEventsDone.Set();
                    }
                };
                client.Start();
                Check(allEventsDone.Wait(4000), "LocalApiClient parses and dispatches all 5 SSE micro_event frames");
            }
            stopServer.Value = true;
            serverThread.Join(1000);

            Check(receivedEvents.Count == expectedTypes.Length, "received exact count of 5 micro_event frames");
            for (int i = 0; i < expectedTypes.Length; i++) {
                var ev = receivedEvents[i];
                Check(ev.Schema == 1 && ev.Type == expectedTypes[i] && ev.DeviceId == ("dev-" + i) && ev.Kind == "mouse" && !String.IsNullOrEmpty(ev.TimestampUtc),
                    "SSE micro_event[" + i + "] (" + expectedTypes[i] + ") fields match FormatMicroEventJson schema");
            }
        } finally {
            listener.Stop();
        }
    }

    static Color SampleDominantPixel(Bitmap bmp, Rectangle area) {
        int bestScore = -1;
        Color best = Color.Empty;
        int x0 = Math.Max(0, area.Left);
        int y0 = Math.Max(0, area.Top);
        int x1 = Math.Min(bmp.Width - 1, area.Right);
        int y1 = Math.Min(bmp.Height - 1, area.Bottom);
        for (int y = y0; y <= y1; y++) {
            for (int x = x0; x <= x1; x++) {
                Color p = bmp.GetPixel(x, y);
                int chroma = Math.Max(p.R, Math.Max(p.G, p.B)) - Math.Min(p.R, Math.Min(p.G, p.B));
                int score = p.A * 2 + chroma * 3 + (p.R + p.G + p.B) / 4;
                if (p.A > 180 && score > bestScore) {
                    bestScore = score;
                    best = p;
                }
            }
        }
        return best;
    }

    static void SemanticColorModeDifferentiation() {
        LoadedSkin vbars;
        string err;
        Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, "vertical-bars-card.json"), out vbars, out err), "load vertical-bars-card for semantic color test");
        try {
            // Device 0: 80% normal, Device 1: 30% warning, Device 2: 12% low, Device 3: 55% charging
            Func<string, ApiSnapshot> makeSnap = delegate(string mode) {
                return new ApiSnapshot {
                    Schema = 1,
                    DeviceCount = 4,
                    VisualPreferences = new ApiVisualPreferences {
                        Style = "native",
                        SemanticColorMode = mode,
                        EnableMicroAnimations = false
                    },
                    Devices = new List<ApiDeviceSnapshot> {
                        new ApiDeviceSnapshot { Id = "d0", Name = "M0", Kind = "mouse", Capability = "battery", Percent = 80, Fresh = true, Online = true },
                        new ApiDeviceSnapshot { Id = "d1", Name = "M1", Kind = "mouse", Capability = "battery", Percent = 30, Fresh = true, Online = true },
                        new ApiDeviceSnapshot { Id = "d2", Name = "M2", Kind = "mouse", Capability = "battery", Percent = 12, Fresh = true, Low = true, Online = true },
                        new ApiDeviceSnapshot { Id = "d3", Name = "M3", Kind = "mouse", Capability = "battery", Percent = 55, Fresh = true, Charging = true, Online = true }
                    }
                };
            };

            // vertical-bars-card layout: pad=12, itemH=34, gap=8 -> device i starts at y = 12 + i * 42; bar at y+23..y+30, x=12..224; percent text at x=168..224, y..y+18
            Func<int, Rectangle> barRect = delegate(int idx) { return new Rectangle(16, 12 + idx * 42 + 24, 24, 5); };
            Func<int, Rectangle> textRect = delegate(int idx) { return new Rectangle(178, 12 + idx * 42 + 2, 46, 14); };

            var snapTri = makeSnap("tricolor");
            var snapNeu = makeSnap("neutral");
            var snapMono = makeSnap("mono");
            Size lsz = SkinRenderer.ComputeLogicalSize(vbars.Document, snapTri, ApiConnectionState.Connected);

            using (var bmpTri = DibLayeredSurface.RenderToBitmap(lsz, 1.0f, delegate(Graphics g, SizeF sz) {
                SkinRenderer.Paint(g, sz, vbars, snapTri, ApiConnectionState.Connected, "", false, false, "");
            }))
            using (var bmpNeu = DibLayeredSurface.RenderToBitmap(lsz, 1.0f, delegate(Graphics g, SizeF sz) {
                SkinRenderer.Paint(g, sz, vbars, snapNeu, ApiConnectionState.Connected, "", false, false, "");
            }))
            using (var bmpMono = DibLayeredSurface.RenderToBitmap(lsz, 1.0f, delegate(Graphics g, SizeF sz) {
                SkinRenderer.Paint(g, sz, vbars, snapMono, ApiConnectionState.Connected, "", false, false, "");
            })) {
                // Tricolor: 80% green, 30% amber, 12% red on BOTH bar and text
                Color triBar80 = bmpTri.GetPixel(barRect(0).X + 4, barRect(0).Y + 2);
                Color triBar30 = bmpTri.GetPixel(barRect(1).X + 4, barRect(1).Y + 2);
                Color triBar12 = bmpTri.GetPixel(barRect(2).X + 4, barRect(2).Y + 2);
                Color triTxt80 = SampleDominantPixel(bmpTri, textRect(0));
                Color triTxt30 = SampleDominantPixel(bmpTri, textRect(1));
                Check(triBar80.G > triBar80.R + 40 && triBar80.G > triBar80.B, "tricolor 80% bar is healthy green");
                Check(triBar30.R > triBar30.G + 30 && triBar30.G > triBar30.B + 40, "tricolor 30% bar is warning amber");
                Check(triBar12.R > triBar12.G + 60 && triBar12.R > triBar12.B + 60, "tricolor 12% bar is critical red");
                Check(triTxt80.G > triTxt80.R + 30, "tricolor 80% battery text is healthy green");
                Check(triTxt30.R > triTxt30.G + 20 && triTxt30.G > triTxt30.B + 30, "tricolor 30% battery text is warning amber");

                // Neutral: 80% & 30% neutral foreground (balanced R/G/B), 12% red, 55% charging emerald green
                Color neuBar80 = bmpNeu.GetPixel(barRect(0).X + 4, barRect(0).Y + 2);
                Color neuBar30 = bmpNeu.GetPixel(barRect(1).X + 4, barRect(1).Y + 2);
                Color neuBar12 = bmpNeu.GetPixel(barRect(2).X + 4, barRect(2).Y + 2);
                Color neuBarChg = bmpNeu.GetPixel(barRect(3).X + 4, barRect(3).Y + 2);
                Color neuTxt80 = SampleDominantPixel(bmpNeu, textRect(0));
                Check(Math.Abs(neuBar80.R - neuBar80.G) < 25 && Math.Abs(neuBar30.R - neuBar30.G) < 25, "neutral 80%/30% bar stays neutral without green/amber tint");
                Check(Math.Abs(neuTxt80.R - neuTxt80.G) < 20 && neuTxt80.R > 200, "neutral 80% battery text keeps skin foreground white");
                Check(neuBar12.R > neuBar12.G + 60, "neutral 12% bar highlights low red");
                Check(neuBarChg.G > neuBarChg.R + 40, "neutral charging bar highlights emerald green");

                // Mono: even 12% low and 55% charging stay pure monochrome skin foreground
                Color monoBar12 = bmpMono.GetPixel(barRect(2).X + 4, barRect(2).Y + 2);
                Color monoBarChg = bmpMono.GetPixel(barRect(3).X + 4, barRect(3).Y + 2);
                Color monoTxt12 = SampleDominantPixel(bmpMono, textRect(2));
                Check(Math.Abs(monoBar12.R - monoBar12.G) < 15 && Math.Abs(monoBar12.G - monoBar12.B) < 15 && monoBar12.R > 200, "mono 12% bar stays monochrome foreground");
                Check(Math.Abs(monoBarChg.R - monoBarChg.G) < 15 && Math.Abs(monoBarChg.G - monoBarChg.B) < 15 && monoBarChg.R > 200, "mono charging bar stays monochrome foreground");
                Check(Math.Abs(monoTxt12.R - monoTxt12.G) < 15 && monoTxt12.R > 200, "mono 12% text stays monochrome foreground");
            }
        } finally {
            vbars.Dispose();
        }
    }

    static void FiniteMicroAnimationsAndIdleZeroCpuTimer() {
        LoadedSkin bento;
        string err;
        Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, "bento-glass.json"), out bento, out err), "load bento-glass for micro-animation tests");

        Func<bool, bool, int, ApiSnapshot> buildSnap = delegate(bool animEnabled, bool charging, int pct) {
            return new ApiSnapshot {
                Schema = 1,
                DeviceCount = 1,
                VisualPreferences = new ApiVisualPreferences {
                    Style = "native",
                    SemanticColorMode = "neutral",
                    EnableMicroAnimations = animEnabled
                },
                Devices = new List<ApiDeviceSnapshot> {
                    new ApiDeviceSnapshot { Id = "m1", Name = "ATK A9", Kind = "mouse", Capability = "battery", Percent = pct, Fresh = true, Charging = charging, Online = true }
                }
            };
        };

        try {
            using (var menu = new ContextMenuStrip())
            using (var win = new LayeredSkinWindow(menu, false, false, 0.5, 0.5, "", 100)) {
                win.Show();
                DateTime t0 = new DateTime(2026, 12, 3, 18, 0, 0, DateTimeKind.Utc);
                win.ApplyViewState(bento, buildSnap(true, false, 70), ApiConnectionState.Connected, "", "", t0);
                Application.DoEvents();
                Check(!win.HasActiveAnimations && !win.IsAnimationTimerEnabled, "idle initial snapshot has HasActiveAnimations=false and stopped timer");

                // Verify all 5 micro_event finite durations & automatic timer stop
                var cases = new[] {
                    new { Type = "charging_started", MidMs = 900, EndMs = 1820 },
                    new { Type = "battery_full", MidMs = 1000, EndMs = 2020 },
                    new { Type = "device_connected", MidMs = 600, EndMs = 1220 },
                    new { Type = "device_disconnected", MidMs = 450, EndMs = 920 },
                    new { Type = "first_adapted", MidMs = 1100, EndMs = 2220 }
                };
                for (int i = 0; i < cases.Length; i++) {
                    var c = cases[i];
                    DateTime ts = t0.AddSeconds(i * 10);
                    win.ApplyMicroEvent(new ApiMicroEvent {
                        Schema = 1, Type = c.Type, DeviceId = "m1", Name = "ATK A9", Kind = "mouse", Percent = 80, Charging = c.Type == "charging_started"
                    }, ts);
                    Check(win.HasActiveAnimations && win.IsAnimationTimerEnabled, c.Type + " activates animation and starts 16ms timer");

                    win.StepAnimations(ts.AddMilliseconds(c.MidMs));
                    Check(win.HasActiveAnimations && win.IsAnimationTimerEnabled, c.Type + " stays active mid-duration (" + c.MidMs + "ms)");

                    win.StepAnimations(ts.AddMilliseconds(c.EndMs));
                    Check(!win.HasActiveAnimations && !win.IsAnimationTimerEnabled, c.Type + " converges after " + c.EndMs + "ms with HasActiveAnimations=false and timer stopped");
                }

                // Verify first_adapted sky-blue (#7DD3FC) border renders while active and disappears once settled
                var ctrl = new SkinAnimationController();
                DateTime tf = t0.AddSeconds(100);
                ctrl.TriggerFromEvent(new ApiMicroEvent { Schema = 1, Type = "first_adapted", DeviceId = "m1", Kind = "mouse", Percent = 70 }, tf);
                ctrl.Step(tf.AddMilliseconds(500));
                var activeFrame = ctrl.CaptureFrame();
                Size bsz = SkinRenderer.ComputeLogicalSize(bento.Document, buildSnap(true, false, 70), ApiConnectionState.Connected);
                // bento-glass tile 0 is at x=14..156, y=48..168
                using (var activeBmp = DibLayeredSurface.RenderToBitmap(bsz, 1.0f, delegate(Graphics g, SizeF sz) {
                    SkinRenderer.Paint(g, sz, bento, buildSnap(true, false, 70), ApiConnectionState.Connected, "", false, false, "", activeFrame);
                }))
                using (var settledBmp = DibLayeredSurface.RenderToBitmap(bsz, 1.0f, delegate(Graphics g, SizeF sz) {
                    SkinRenderer.Paint(g, sz, bento, buildSnap(true, false, 70), ApiConnectionState.Connected, "", false, false, "", null);
                })) {
                    Color borderActive = activeBmp.GetPixel(80, 48);
                    Color borderSettled = settledBmp.GetPixel(80, 48);
                    Check(borderActive.B > borderActive.R + 60 && borderActive.B != borderSettled.B, "first_adapted draws sky-blue (#7DD3FC) highlight border while active");
                }

                // Re-establish an online non-charging baseline cleanly after synthetic micro_event tests
                DateTime tSnap = t0.AddSeconds(200);
                win.ApplyViewState(bento, buildSnap(true, false, 95), ApiConnectionState.Connected, "", "", tSnap);
                win.StepAnimations(tSnap.AddMilliseconds(1250));
                win.ApplyViewState(bento, buildSnap(true, false, 95), ApiConnectionState.Connected, "", "", tSnap.AddMilliseconds(1400));
                Check(!win.HasActiveAnimations && !win.IsAnimationTimerEnabled, "baseline non-charging snapshot stays idle");

                win.ApplyViewState(bento, buildSnap(true, true, 95), ApiConnectionState.Connected, "", "", tSnap.AddMilliseconds(1500));
                Check(win.HasActiveAnimations && win.IsAnimationTimerEnabled, "snapshot transition to charging=true starts finite charging animation");
                win.StepAnimations(tSnap.AddMilliseconds(3350));
                Check(!win.HasActiveAnimations && !win.IsAnimationTimerEnabled, "snapshot charging animation converges and stops timer");

                win.ApplyViewState(bento, buildSnap(true, true, 96), ApiConnectionState.Connected, "", "", tSnap.AddMilliseconds(3500));
                Check(!win.HasActiveAnimations && !win.IsAnimationTimerEnabled, "subsequent snapshot while still charging does not re-trigger");

                win.ApplyViewState(bento, buildSnap(true, true, 100), ApiConnectionState.Connected, "", "", tSnap.AddMilliseconds(3600));
                Check(win.HasActiveAnimations && win.IsAnimationTimerEnabled, "snapshot transition to 100% starts finite battery_full animation");
                win.StepAnimations(tSnap.AddMilliseconds(5650));
                Check(!win.HasActiveAnimations && !win.IsAnimationTimerEnabled, "snapshot battery_full animation converges and stops timer");

                // Sleep -> Wake snapshot transition (Online: false -> true) starts 1200ms DeviceConnected animation
                var sleepSnap = buildSnap(true, false, 70);
                sleepSnap.Devices[0].Online = false;
                win.ApplyViewState(bento, sleepSnap, ApiConnectionState.Connected, "", "", tSnap.AddSeconds(6));
                win.ApplyViewState(bento, buildSnap(true, false, 70), ApiConnectionState.Connected, "", "", tSnap.AddSeconds(7));
                Check(win.HasActiveAnimations && win.IsAnimationTimerEnabled, "snapshot sleep -> wake starts finite DeviceConnected animation");
                win.StepAnimations(tSnap.AddSeconds(7).AddMilliseconds(600));
                Check(win.HasActiveAnimations && win.IsAnimationTimerEnabled, "sleep -> wake animation stays active mid-duration (600ms)");
                win.StepAnimations(tSnap.AddSeconds(7).AddMilliseconds(1250));
                Check(!win.HasActiveAnimations && !win.IsAnimationTimerEnabled, "sleep -> wake animation settles cleanly after 1200ms");

                // Window Hide() immediately stops timer even if animation is in flight
                win.ApplyMicroEvent(new ApiMicroEvent { Schema = 1, Type = "first_adapted", DeviceId = "m1" }, tSnap.AddSeconds(10));
                Check(win.IsAnimationTimerEnabled, "timer running before Hide()");
                win.Hide();
                Check(!win.IsAnimationTimerEnabled, "Hide() immediately stops animation timer");
                win.Show();

                // enableMicroAnimations == false cancels active animation & blocks new animations
                win.ApplyViewState(bento, buildSnap(false, false, 70), ApiConnectionState.Connected, "", "", tSnap.AddSeconds(20));
                Check(!win.HasActiveAnimations && !win.IsAnimationTimerEnabled, "switching enableMicroAnimations=false immediately clears active animations and stops timer");

                win.ApplyMicroEvent(new ApiMicroEvent { Schema = 1, Type = "charging_started", DeviceId = "m1" }, tSnap.AddSeconds(21));
                win.ApplyMicroEvent(new ApiMicroEvent { Schema = 1, Type = "first_adapted", DeviceId = "m1" }, tSnap.AddSeconds(22));
                win.ApplyViewState(bento, buildSnap(false, true, 100), ApiConnectionState.Connected, "", "", tSnap.AddSeconds(23));
                Check(!win.HasActiveAnimations && !win.IsAnimationTimerEnabled, "enableMicroAnimations=false prevents starting animations on micro_event or snapshot transitions");
            }
        } finally {
            bento.Dispose();
        }
    }

    static void SessionHardeningAndClientLifecycle() {
        // 1. Bearer token validation rejects CRLF/whitespace/control chars and oversized tokens
        Check(LocalApiClient.IsValidBearerToken("abcDEF0123456789-_."), "valid printable ASCII bearer token accepted");
        Check(!LocalApiClient.IsValidBearerToken("tok\r\nX-Injected: 1"), "CRLF header injection in bearer token rejected");
        Check(!LocalApiClient.IsValidBearerToken("tok\nnext"), "LF in bearer token rejected");
        Check(!LocalApiClient.IsValidBearerToken("tok with space"), "space in bearer token rejected");
        Check(!LocalApiClient.IsValidBearerToken(new string('a', 513)), "oversized bearer token (>512) rejected");

        // 2. Host validation allows loopback/omitted and rejects non-loopback hosts
        Check(LocalApiClient.IsAllowedLoopbackHost(null) && LocalApiClient.IsAllowedLoopbackHost(""), "omitted session host defaults safely to loopback");
        Check(LocalApiClient.IsAllowedLoopbackHost("127.0.0.1") && LocalApiClient.IsAllowedLoopbackHost("localhost"), "127.0.0.1 and localhost accepted");
        Check(!LocalApiClient.IsAllowedLoopbackHost("0.0.0.0") && !LocalApiClient.IsAllowedLoopbackHost("example.com"), "non-loopback hosts rejected");

        // 3. TryReadSessionFile rejects injected token & non-loopback host, accepts valid loopback session
        string badTokPath = Path.Combine(outputDir, "bad-token-session.json");
        File.WriteAllText(badTokPath, "{\"schema\":1,\"host\":\"127.0.0.1\",\"port\":18080,\"token\":\"abc\\r\\nEvil: 1\",\"pid\":1234}", new UTF8Encoding(false));
        ApiSessionInfo parsed;
        string err;
        Check(!LocalApiClient.TryReadSessionFile(badTokPath, out parsed, out err) && parsed == null && err != null && err.Contains("非法字符"), "TryReadSessionFile rejects CRLF token injection");

        string badHostPath = Path.Combine(outputDir, "bad-host-session.json");
        File.WriteAllText(badHostPath, "{\"schema\":1,\"host\":\"192.168.1.9\",\"port\":18080,\"token\":\"goodtoken123\",\"pid\":1234}", new UTF8Encoding(false));
        Check(!LocalApiClient.TryReadSessionFile(badHostPath, out parsed, out err) && parsed == null && err != null && err.Contains("回环"), "TryReadSessionFile rejects non-loopback host");

        string okSessionPath = Path.Combine(outputDir, "valid-localhost-session.json");
        File.WriteAllText(okSessionPath, "{\"schema\":1,\"host\":\"localhost\",\"port\":18080,\"token\":\"goodtoken123\",\"pid\":1234}", new UTF8Encoding(false));
        Check(LocalApiClient.TryReadSessionFile(okSessionPath, out parsed, out err) && parsed != null && parsed.Token == "goodtoken123", "TryReadSessionFile accepts valid localhost session");

        // 4. LocalApiClient concurrent/post-dispose TriggerReconnect & repeated Dispose never throw ObjectDisposedException
        string missingSession = Path.Combine(outputDir, "nonexistent-lifecycle-session.json");
        var client = new LocalApiClient(missingSession);
        client.Start();
        Thread.Sleep(50);
        client.TriggerReconnect();
        client.Dispose();
        client.Dispose();
        client.TriggerReconnect();
        Check(true, "LocalApiClient survives Start -> TriggerReconnect -> double Dispose -> post-dispose TriggerReconnect without ObjectDisposedException");

        // 5. SkinPluginContext.DisposeMenuItems disposes top-level and nested submenu items cleanly
        using (var ctxMenu = new ContextMenuStrip()) {
            var parent = new ToolStripMenuItem("Skins");
            var child1 = new ToolStripMenuItem("bento-glass");
            var child2 = new ToolStripMenuItem("glass-minimal");
            parent.DropDownItems.Add(child1);
            parent.DropDownItems.Add(child2);
            var sep = new ToolStripSeparator();
            var leaf = new ToolStripMenuItem("Exit");
            ctxMenu.Items.Add(parent);
            ctxMenu.Items.Add(sep);
            ctxMenu.Items.Add(leaf);

            SkinPluginContext.DisposeMenuItems(ctxMenu.Items);
            Check(ctxMenu.Items.Count == 0 && parent.IsDisposed && child1.IsDisposed && child2.IsDisposed && sep.IsDisposed && leaf.IsDisposed,
                "DisposeMenuItems clears collection and disposes top-level, separator, and nested submenu items");
        }
    }

    static void TwsBudsAndReadOnlyDpiSkinTokens() {
        string json =
            "{\"schema\":1,\"appVersion\":\"1.4.3-beta.6\",\"deviceCount\":3,\"devices\":[" +
            "{\"id\":\"m1\",\"name\":\"PRO X 2\",\"kind\":\"mouse\",\"transport\":\"2.4 GHz\",\"capability\":\"battery\",\"percent\":88,\"fresh\":true,\"charging\":false,\"online\":true,\"dpi\":{\"current\":1600}}," +
            "{\"id\":\"b1\",\"name\":\"AirPods Pro\",\"kind\":\"headset\",\"transport\":\"Bluetooth\",\"capability\":\"battery\",\"percent\":75,\"fresh\":true,\"charging\":false,\"online\":true,\"buds\":{\"left\":85,\"right\":75,\"case\":60,\"leftCharging\":true,\"rightCharging\":false,\"caseCharging\":false,\"leftInCase\":false,\"rightInCase\":false}}," +
            "{\"id\":\"k1\",\"name\":\"Rainy75\",\"kind\":\"keyboard\",\"transport\":\"2.4 GHz\",\"capability\":\"battery\",\"percent\":42,\"fresh\":true,\"charging\":false,\"online\":true}" +
            "]}";
        ApiSnapshot snap;
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json))) {
            var ser = new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(ApiSnapshot));
            snap = (ApiSnapshot)ser.ReadObject(ms);
        }
        Check(snap != null && snap.Devices != null && snap.Devices.Count == 3, "deserializes Contract A/B buds and read-only dpi.current cleanly");
        var mouse = snap.Devices[0];
        var buds = snap.Devices[1];
        var kb = snap.Devices[2];

        Check(mouse.Dpi != null && mouse.Dpi.Current == 1600 && mouse.Buds == null, "mouse carries read-only dpi.current without buds");
        Check(buds.Buds != null && buds.Buds.HasAnyReading && buds.Buds.Left == 85 && buds.Buds.Right == 75 && buds.Buds.Case == 60 && buds.Buds.LeftCharging, "TWS headset carries left/right/case battery and charging flags");
        Check(kb.Dpi == null && kb.Buds == null, "plain keyboard omits optional buds and dpi cleanly");

        Check(SkinTemplateEngine.Expand("{dpi}|{dpiText}|{detailLine}", mouse, snap, 0) == "1600|1600 DPI|2.4G · 1600 DPI", "DPI placeholders and detailLine expand for gaming mouse");
        Check(SkinTemplateEngine.Expand("{budsLeft}/{budsRight}/{budsCase}|{budsSummary}|{detailLine}", buds, snap, 1) == "85%/75%/60%|L85⚡ R75 C60|L85⚡ R75 C60", "TWS buds placeholders and detailLine expand accurately");
        Check(SkinTemplateEngine.Expand("{dpi}|{dpiText}|{budsLeft}|{budsSummary}|{detailLine}", kb, snap, 2) == "||--||2.4G · 在线", "fallback tokens stay clean when optional buds/dpi are absent");

        Check(SkinTemplateEngine.MatchesCondition("hasDpi", mouse) && !SkinTemplateEngine.MatchesCondition("noDpi", mouse), "hasDpi/noDpi match mouse with dpi.current");
        Check(SkinTemplateEngine.MatchesCondition("noBuds", mouse) && !SkinTemplateEngine.MatchesCondition("hasBuds", mouse), "hasBuds/noBuds match mouse without buds");
        Check(SkinTemplateEngine.MatchesCondition("hasBuds", buds) && !SkinTemplateEngine.MatchesCondition("noBuds", buds), "hasBuds/noBuds match TWS earbuds");
        Check(SkinTemplateEngine.MatchesCondition("noDpi", kb) && SkinTemplateEngine.MatchesCondition("noBuds", kb), "plain keyboard matches noDpi and noBuds");

        string[] telemetrySkins = { "pro-telemetry-dock.json", "tws-earbuds-studio.json", "obsidian-ultra-slim.json" };
        for (int si = 0; si < telemetrySkins.Length; si++) {
            string skinFile = telemetrySkins[si];
            LoadedSkin dockSkin;
            string err;
            Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, skinFile), out dockSkin, out err), skinFile + " loads cleanly: " + err);
            Check(dockSkin.Warnings.Count == 0, skinFile + " has zero schema warnings");
            try {
                Size logical = SkinRenderer.ComputeLogicalSize(dockSkin.Document, snap, ApiConnectionState.Connected);
                if (skinFile == "obsidian-ultra-slim.json") {
                    Check(logical.Width >= 360 && logical.Height >= 40 && logical.Height <= 72, skinFile + " horizontal strip produces compact single-row canvas bounds");
                } else {
                    Check(logical.Width >= 260 && logical.Height >= 210, skinFile + " logical canvas fits header and 3 vertical telemetry cards");
                }
                using (var bmp = new Bitmap(logical.Width, logical.Height, PixelFormat.Format32bppPArgb))
                using (var g = Graphics.FromImage(bmp)) {
                    SkinRenderer.Paint(g, logical, dockSkin, snap, ApiConnectionState.Connected, "", false, false, "");
                    int opaque = 0;
                    for (int y = 0; y < bmp.Height; y += 3) {
                        for (int x = 0; x < bmp.Width; x += 3) {
                            if (bmp.GetPixel(x, y).A > 40) opaque++;
                        }
                    }
                    Check(opaque > 200, skinFile + " renders visible anti-aliased pixels for mixed mouse/TWS/keyboard snapshot");
                }
            } finally {
                dockSkin.Dispose();
            }
        }
    }

    static void SkinRendererHardeningGuards() {
        // 1. SkinAnimationMath non-finite guards
        Check(SkinAnimationMath.Clamp01(Single.NaN) == 0f && SkinAnimationMath.Clamp01(Single.NegativeInfinity) == 0f && SkinAnimationMath.Clamp01(Single.PositiveInfinity) == 1f,
            "Clamp01 handles NaN and +/-Infinity without propagating NaN");
        Check(SkinAnimationMath.IsFinite(SkinAnimationMath.BellPulse(Single.NaN, Single.NaN))
            && SkinAnimationMath.IsFinite(SkinAnimationMath.HoldEnvelope(0.5f, Single.NaN, Single.PositiveInfinity)),
            "BellPulse and HoldEnvelope return finite values on non-finite inputs");

        // 2. SkinAnimationController.Step recovers from backward wall-clock rollback
        var anim = new SkinAnimationController();
        DateTime t0 = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        Check(anim.TriggerFromEvent(new ApiMicroEvent { Schema = 1, Type = "device_connected", DeviceId = "m1" }, t0), "trigger animation");
        DateTime rolledBack = t0.AddHours(-2);
        Check(anim.Step(rolledBack) && anim.HasActiveAnimations, "Step rebases StartUtc on backward clock jump");
        Check(anim.Step(rolledBack.AddMilliseconds(600)) && anim.HasActiveAnimations, "animation stays smoothly active mid-duration after clock rollback");
        Check(!anim.Step(rolledBack.AddMilliseconds(1250)) && !anim.HasActiveAnimations, "animation completes normally after clock rollback instead of freezing for 2 hours");

        // 3. RoundRect rejects non-finite coordinates without leaking GraphicsPath
        using (var p1 = SkinRenderer.RoundRect(Single.NaN, 0f, 100f, 50f, 8f))
        using (var p2 = SkinRenderer.RoundRect(0f, 0f, Single.PositiveInfinity, 50f, Single.NaN))
        using (var p3 = SkinRenderer.RoundRect(0f, 0f, 40f, 20f, Single.NaN)) {
            Check(p1.PointCount == 0 && p2.PointCount == 0 && p3.PointCount > 0, "RoundRect guards non-finite coords and sanitizes NaN radius");
        }

        // 4. ComputeLogicalSize caps absolute Width and avoids 32-bit int overflow
        var absDoc = new SkinDocument {
            Canvas = new SkinCanvas { Width = 999999, Height = 999999 },
            Layout = new SkinLayout { Mode = "absolute" }
        };
        Size absSize = SkinRenderer.ComputeLogicalSize(absDoc, null, ApiConnectionState.Connected);
        Check(absSize.Width <= SkinSecurity.MaxCanvasDimension && absSize.Height <= SkinSecurity.MaxCanvasDimension,
            "ComputeLogicalSize clamps absolute canvas width and height to MaxCanvasDimension");

        var overflowDoc = new SkinDocument {
            Canvas = new SkinCanvas { Padding = 1000000000 },
            Layout = new SkinLayout { Mode = "horizontal", ItemWidth = 1000000000, ItemHeight = 1000000000, Gap = 1000000000, MaxDevices = 4 }
        };
        var overflowSnap = new ApiSnapshot {
            Schema = 1,
            Devices = new List<ApiDeviceSnapshot> {
                new ApiDeviceSnapshot { Id = "a", Kind = "mouse", Capability = "battery", Percent = 50, Online = true },
                new ApiDeviceSnapshot { Id = "b", Kind = "mouse", Capability = "battery", Percent = 50, Online = true },
                new ApiDeviceSnapshot { Id = "c", Kind = "mouse", Capability = "battery", Percent = 50, Online = true }
            }
        };
        Size clampedSize = SkinRenderer.ComputeLogicalSize(overflowDoc, overflowSnap, ApiConnectionState.Connected);
        Check(clampedSize.Width == SkinSecurity.MaxCanvasDimension && clampedSize.Height == SkinSecurity.MaxCanvasDimension,
            "ComputeLogicalSize avoids signed 32-bit integer overflow");

        // 5. Paint tolerates null Graphics, non-finite canvas/element floats, huge ShadowOpacity, and negative SegmentGap
        var weirdDoc = new SkinDocument {
            Canvas = new SkinCanvas {
                Width = 240, Height = 80, Background = "#1E293B", BackgroundEnd = "#0F172A",
                BorderColor = "#FFFFFF", BorderWidth = Single.NaN, CornerRadius = Single.NaN,
                GradientAngle = Single.NaN, ShadowOpacity = Int32.MaxValue
            },
            Layout = new SkinLayout { Mode = "horizontal", ItemWidth = 100, ItemHeight = 40 },
            Elements = new List<SkinElement> {
                new SkinElement { Type = "text", Text = "Header", FontSize = Single.NaN, X = 8, Y = 4, Width = 80, Height = 16, Color = "#FFFFFF" },
                new SkinElement { Type = "text", Text = "Inf", FontSize = Single.PositiveInfinity, X = 100, Y = 4, Width = 80, Height = 16, Color = "#FFFFFF" }
            },
            DeviceTemplate = new List<SkinElement> {
                new SkinElement { Type = "bar", X = 4, Y = 10, Width = 80, Height = 8, Segments = 5, SegmentGap = -4f },
                new SkinElement { Type = "icon", Icon = "mouse", X = Single.NaN, Y = 4, Width = Single.NaN, Height = 16 }
            }
        };
        var loadedWeird = new LoadedSkin { Document = weirdDoc };
        SkinRenderer.Paint(null, new SizeF(240f, 80f), loadedWeird, overflowSnap, ApiConnectionState.Connected, "", false, false, "");
        using (var bmp = new Bitmap(240, 80, PixelFormat.Format32bppPArgb))
        using (var g = Graphics.FromImage(bmp)) {
            SkinRenderer.Paint(g, new SizeF(Single.NaN, 80f), loadedWeird, overflowSnap, ApiConnectionState.Connected, "", false, false, "");
            SkinRenderer.Paint(g, new SizeF(240f, 80f), loadedWeird, overflowSnap, ApiConnectionState.Connected, "", false, false, "");
        }
        Check(true, "SkinRenderer.Paint survives null Graphics, NaN/Infinity floats, ShadowOpacity overflow, and negative SegmentGap");
    }

    static void ExitStatePersistence() {
        PluginExitState.Clear();
        Check(PluginSettings.DefaultPath==Path.Combine(PluginExitState.DataRoot,"settings.json"),"skin settings honor isolated data root");
        string savedSkinRoot=Environment.GetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR");
        try {
            foreach(string badEnv in new[]{@"\\server\share\skin-dir",@"\skin-dir",@"C:skin-dir","relative\\skin-dir","bad|path\0name"}) {
                Environment.SetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR",badEnv);
                Check(Path.IsPathRooted(PluginExitState.DataRoot)&&!PluginExitState.DataRoot.EndsWith("skin-dir",StringComparison.OrdinalIgnoreCase),"invalid MYFINDER_SKIN_DATA_DIR falls back safely");
            }
        } finally {
            Environment.SetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR",savedSkinRoot);
        }
        foreach(string reason in new[]{"user_exit","host_exit"}) {
            PluginExitState.Write(reason);
            using(var stream=File.OpenRead(PluginExitState.PathName)) {
                var value=(PluginExitState)new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(PluginExitState)).ReadObject(stream);
                DateTime utc;
                Check(value.Reason==reason&&value.Pid==Process.GetCurrentProcess().Id&&DateTime.TryParse(value.Utc,out utc),"atomic exit state reason, pid and timestamp: "+reason);
            }
            Check(!File.Exists(PluginExitState.PathName+".tmp"),"atomic write consumes temporary file");
        }
        string savedHost=Environment.GetEnvironmentVariable("MYFINDER_HOST_PID");
        try {
            Environment.SetEnvironmentVariable("MYFINDER_HOST_PID","4242");
            PluginExitState.Write("host_exit");
            Check(File.ReadAllText(PluginExitState.PathName).Contains("\"hostPid\":4242"),"the exit receipt names the main app the plugin belonged to");
            foreach(string bad in new[]{null,"","-3","x"}) {
                Environment.SetEnvironmentVariable("MYFINDER_HOST_PID",bad);
                PluginExitState.Write("host_exit");
                Check(!File.ReadAllText(PluginExitState.PathName).Contains("hostPid"),"an unknown main app leaves the receipt untagged");
            }
        } finally {Environment.SetEnvironmentVariable("MYFINDER_HOST_PID",savedHost);}
        // Startup clears a previous deliberate exit so a new crash is not misclassified.
        using(var context=new SkinPluginContext(skinsDir,null,Path.Combine(outputDir,"exit-state-settings.json"),Path.Combine(outputDir,"absent-session.json"),null,false)) {
            Check(!File.Exists(PluginExitState.PathName),"plugin startup clears stale exit receipt");
            context.RequestExit("user_exit");
            Check(File.ReadAllText(PluginExitState.PathName).Contains("user_exit"),"user exit path writes user receipt before disposal");
        }
        PluginExitState.Clear();
    }

    static void SelfCloseAndLifecycleHardening() {
        // 1. RequestExit releases the single-instance mutex immediately BEFORE Dispose() joins
        //    and does not double-release on subsequent Dispose().
        int releaseCount = 0;
        string cfgPath = Path.Combine(outputDir, "lifecycle-settings.json");
        string absentSession = Path.Combine(outputDir, "lifecycle-absent-session.json");
        using (var context = new SkinPluginContext(skinsDir, null, cfgPath, absentSession, null, false, delegate { releaseCount++; })) {
            Check(releaseCount == 0, "single-instance mutex stays held while plugin context is active");
            try {
                PluginText.Apply(new ApiVisualPreferences { Language = "en-US" });
                var build = typeof(SkinPluginContext).GetMethod("BuildAppearanceMenu", BindingFlags.NonPublic | BindingFlags.Instance);
                using (var appearance = (ToolStripMenuItem)build.Invoke(context, null)) {
                    Check(appearance.Text == "Appearance and opacity" && appearance.DropDownItems[1].Text == "Always light",
                        "native appearance menu and submenu switch to English");
                }
            } finally { PluginText.Apply(null); }
            context.RequestExit("host_exit");
            Check(releaseCount == 1, "RequestExit releases single-instance mutex before blocking Dispose()");
        }
        Check(releaseCount == 1, "Dispose after RequestExit releases single-instance mutex at most once");
        PluginExitState.Clear();

        // 2. LayeredSkinWindow blocks unexpected CloseReason.UserClosing (Alt+F4 / external WM_CLOSE)
        //    until AllowClose() is called explicitly.
        using (var dummyMenu = new ContextMenuStrip())
        using (var win = new LayeredSkinWindow(dummyMenu, false, false, 0.5, 0.5, "", 100)) {
            win.Show();
            Application.DoEvents();
            win.Close();
            Application.DoEvents();
            Check(!win.IsDisposed && win.Visible, "LayeredSkinWindow cancels unexpected UserClosing instead of dying silently");
            win.AllowClose();
            win.Close();
            Application.DoEvents();
            Check(win.IsDisposed, "LayeredSkinWindow closes cleanly once AllowClose() is granted");
        }

        // 3. Startup constructor survives a transient settings.json sharing violation without crashing,
        //    and PluginSettings.Load shares FileShare.ReadWrite | FileShare.Delete cleanly.
        string lockedPath = Path.Combine(outputDir, "locked-settings.json");
        PluginSettings.SaveAtomic(lockedPath, new PluginSettings { SkinName = "analog-rack.json", OpacityPercent = 77 });
        using (var readerLock = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) {
            var loaded = PluginSettings.Load(lockedPath);
            Check(loaded.SkinName == "analog-rack.json" && loaded.OpacityPercent == 77,
                "PluginSettings.Load reads cleanly while another process holds ReadWrite|Delete share");
        }
        using (var writeBlocker = new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            using (var context = new SkinPluginContext(skinsDir, null, lockedPath, absentSession, "bento-glass.json", true)) {
                Check(true, "SkinPluginContext constructor survives locked settings.json without uncaught startup crash");
                context.RequestExit("host_exit");
            }
        }
        PluginExitState.Clear();

        // 4. LocalApiClient.RunLoop catches unexpected exceptions on its background thread and keeps running.
        using (var secondHit = new ManualResetEventSlim(false))
        using (var client = new LocalApiClient(absentSession)) {
            int calls = 0;
            client.StateChanged += delegate(ApiConnectionState st, string msg) {
                int c = Interlocked.Increment(ref calls);
                if (c == 1) throw new InvalidOperationException("simulated listener error");
                if (c >= 2) secondHit.Set();
            };
            client.Start();
            bool recovered = secondHit.Wait(4000);
            client.Dispose();
            Check(recovered && calls >= 2, "LocalApiClient.RunLoop survives unexpected background exception and stays alive");
        }
    }

    static void AllSkinsFit100PercentWithoutEllipsis() {
        string[] skinFiles = Directory.GetFiles(skinsDir, "*.json");
        int tested = 0;
        foreach (string sf in skinFiles) {
            if (String.Equals(Path.GetFileName(sf), "skin.schema.json", StringComparison.OrdinalIgnoreCase)) continue;
            LoadedSkin sk;
            string err;
            Check(SkinLoader.TryLoadFromFile(sf, out sk, out err) && sk != null, "#3793 loads skin " + Path.GetFileName(sf) + ": " + err);
            if (sk == null) continue;
            tested++;
            foreach (bool charging in new[] { false, true }) {
                var snap = new ApiSnapshot {
                    Schema = 1,
                    DeviceCount = 2,
                    Devices = new List<ApiDeviceSnapshot> {
                        new ApiDeviceSnapshot { Id = "m1", Name = "ATK A9", Kind = "mouse", Capability = "battery", Online = true, Percent = 100, Charging = charging, Transport = "2.4G" },
                        new ApiDeviceSnapshot { Id = "k1", Name = "INFI 75", Kind = "keyboard", Capability = "battery", Online = true, Percent = 100, Charging = charging, Transport = "2.4G" }
                    }
                };
                Size lsz = SkinRenderer.ComputeLogicalSize(sk.Document, snap, ApiConnectionState.Connected);
                foreach (bool dark in new[] { false, true }) {
                    using (var bmp = DibLayeredSurface.RenderToBitmap(lsz, 1.0f, delegate(Graphics rg, SizeF sz) {
                        SkinRenderer.Paint(rg, sz, sk, snap, ApiConnectionState.Connected, "", false, false, "", null, null, null, new PluginAppearance(dark, false));
                    })) {
                        Check(bmp != null && bmp.Width > 0 && bmp.Height > 0, "#3793 renders " + Path.GetFileName(sf) + " charging=" + charging + " dark=" + dark);
                    }
                }
                using (var measBmp = new Bitmap(16, 16))
                using (var g = Graphics.FromImage(measBmp))
                using (var fmt = (StringFormat)StringFormat.GenericTypographic.Clone()) {
                    fmt.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
                    var all = new List<SkinElement>();
                    if (sk.Document.Elements != null) all.AddRange(sk.Document.Elements);
                    if (sk.Document.DeviceTemplate != null) all.AddRange(sk.Document.DeviceTemplate);
                    foreach (var el in all) {
                        if (el == null || !String.Equals(el.Type, "text", StringComparison.OrdinalIgnoreCase)) continue;
                        string expanded = SkinTemplateEngine.Expand(el.Text, snap.Devices[0], snap, 0);
                        if (!SkinRenderer.ShouldFitWithoutEllipsis(el, expanded)) continue;
                        if (el.Width <= 2f) continue;
                        float fitted = SkinRenderer.ComputeFittedFontPx(g, expanded, el.FontFamily, el.FontSize, el.Bold, el.Width);
                        using (var font = SkinRenderer.CreateFontSafe(el.FontFamily, fitted, el.Bold)) {
                            float w = g.MeasureString(expanded, font, 2000, fmt).Width;
                            Check(w <= el.Width + 0.5f, "#3793 skin " + Path.GetFileName(sf) + " '" + expanded + "' fits width " + el.Width + " (fitted=" + fitted + "px, w=" + w.ToString("0.0") + ")");
                        }
                    }
                }
            }
        }
        Check(tested == 24, "#3793 audited all 24 built-in skins (count=" + tested + ")");
    }

    static LoadedSkin SkinFromJson(string json, out string error) {
        LoadedSkin skin;
        SkinLoader.TryLoadFromBytes(Encoding.UTF8.GetBytes(json), "probe.json", outputDir, out skin, out error);
        return skin;
    }

    static string ProbeSkin(string version, string blocks, string canvas, string element) {
        return "{\"schema\":1,\"schemaVersion\":\"" + version + "\",\"id\":\"probe\",\"name\":\"Probe\"," + blocks
            + "\"canvas\":{\"background\":\"$surface\",\"cornerRadius\":0" + canvas + "},\"layout\":{\"mode\":\"vertical\",\"itemWidth\":200,\"itemHeight\":60},"
            + "\"deviceTemplate\":[" + element + "]}";
    }

    static void SchemaV13RulesAndCascade() {
        string err;
        string text = "{\"type\":\"text\",\"x\":4,\"y\":4,\"width\":100,\"height\":20,\"text\":\"{name}\",\"color\":\"$textPrimary\"}";
        string blocks = "\"tokens\":{\"surface\":\"#101010FF\",\"accent\":\"#FF0000FF\"},\"lightTokens\":{\"surface\":\"#FFFFFFFF\"},\"darkTokens\":{\"track\":\"#11223344\"},";
        using (var skin = SkinFromJson(ProbeSkin("1.3", blocks, "", text), out err)) {
            Check(skin != null && skin.Warnings.Count == 0 && skin.Document.IsAdaptive, "a v1.3 skin with tone tokens loads cleanly: " + err);
            var day = skin.Document.EffectiveTokens(false);
            var night = skin.Document.EffectiveTokens(true);
            Check(day.Surface == "#FFFFFFFF" && night.Surface == "#101010FF" && day.Accent == "#FF0000FF" && night.Accent == "#FF0000FF", "a tone block overrides the shared tokens one by one");
            Check(night.Track == "#11223344" && day.Track == "#0F172A1A" && day.Halo == "#FFFFFFD8" && night.Halo == "#020617C8", "track and halo have a default for each tone");
        }

        string bar = "{\"type\":\"bar\",\"x\":4,\"y\":30,\"width\":100,\"height\":8,\"trackColor\":\"$track\",\"barStyle\":\"tube\",\"valueSource\":\"budsLeft\",\"lip\":true,\"innerShadow\":{\"blur\":4}}";
        string haze = "{\"type\":\"haze\",\"x\":0,\"y\":0,\"width\":80,\"height\":60,\"color\":\"#FF000080\"}";
        string ring = ",\"borderGradient\":{\"stops\":[{\"at\":0,\"color\":\"#FFFFFF80\"},{\"at\":100,\"color\":\"#FFFFFF10\"}]}";
        using (var skin = SkinFromJson(ProbeSkin("1.3", "", ring, bar + "," + haze), out err)) {
            Check(skin != null && skin.Warnings.Count == 0, "every v1.3 addition loads: " + err);
            var el = skin.Document.DeviceTemplate[0];
            Check(el.BarStyle == "tube" && el.Lip && el.InnerShadow != null && skin.Document.DeviceTemplate[1].Type == "haze" && skin.Document.Canvas.BorderGradient != null, "v1.3 fields reach the renderer");
        }
        // The same document marked v1.2 behaves as it did before v1.3 existed.
        Check(SkinFromJson(ProbeSkin("1.2", "", "", bar), out err) == null, "$track is still an unknown token in v1.2");
        using (var skin = SkinFromJson(ProbeSkin("1.2", blocks, ring, bar.Replace("$track", "#FFFFFF20") + "," + haze), out err)) {
            var el = skin.Document.DeviceTemplate[0];
            Check(!skin.Document.IsAdaptive && el.BarStyle == null && !el.Lip && el.InnerShadow == null && skin.Document.Canvas.BorderGradient == null && skin.Document.DeviceTemplate[1].Type == "noop",
                "v1.2 ignores every v1.3 field");
            Check(skin.Document.EffectiveTokens(false).Surface == "#101010FF", "v1.2 ignores tone tokens");
        }
        foreach (string stops in new[] { "", "{\"at\":0,\"color\":\"#FFFFFF80\"}", "{\"at\":0,\"color\":\"#FFFFFF80\"},{\"at\":90,\"color\":\"#FFFFFF10\"}", "{\"at\":0,\"color\":\"#FFFFFF80\"},{\"at\":60,\"color\":\"#FFFFFF80\"},{\"at\":60,\"color\":\"#FFFFFF80\"},{\"at\":100,\"color\":\"#FFFFFF10\"}" }) {
            Check(SkinFromJson(ProbeSkin("1.3", "", ",\"borderGradient\":{\"stops\":[" + stops + "]}", text), out err) == null && !String.IsNullOrEmpty(err), "a malformed border gradient is refused");
        }

        // One earbud, not the average, drives a bar with a value source; charging uses the charging colour.
        string gauge = "{\"type\":\"bar\",\"x\":0,\"y\":20,\"width\":200,\"height\":20,\"trackColor\":\"#000000FF\",\"fill\":\"#0000FFFF\",\"fillEnd\":\"#0000FFFF\",\"chargingColor\":\"#00FF00FF\",\"valueSource\":\"budsLeft\"}";
        using (var skin = SkinFromJson(ProbeSkin("1.3", "", "", gauge), out err)) {
            Check(skin != null, "gauge probe loads: " + err);
            foreach (bool charging in new[] { false, true }) {
                var snap = new ApiSnapshot { Schema = 1, DeviceCount = 1, Devices = new List<ApiDeviceSnapshot> { new ApiDeviceSnapshot {
                    Id = "b", Name = "Buds", Kind = "earbuds", Capability = "battery", Percent = 20, Online = true, Buds = new ApiBudsSnapshot { Left = 80, Right = 20, LeftCharging = charging } } } };
                Size size = SkinRenderer.ComputeLogicalSize(skin.Document, snap, ApiConnectionState.Connected);
                using (var shot = DibLayeredSurface.RenderToBitmap(size, 1f, delegate(Graphics g, SizeF sz) { SkinRenderer.Paint(g, sz, skin, snap, ApiConnectionState.Connected, "", false, false, ""); })) {
                    int pad = skin.Document.Canvas.Padding;
                    Color filled = shot.GetPixel(pad + 100, pad + 30), empty = shot.GetPixel(pad + 185, pad + 30);
                    Check((charging ? filled.G : filled.B) > 200 && empty.G < 60 && empty.B < 60, "a left-earbud bar shows 80%, charging=" + charging + " (" + filled + ")");
                }
            }
        }
        var kinds = new ApiSnapshot { Schema = 1, Devices = new List<ApiDeviceSnapshot>() };
        Check(SkinTemplateEngine.Expand("{kindLabel}/{kindUpper}", new ApiDeviceSnapshot { Kind = "earbuds" }, kinds, 0) == "\u8033\u673a/BUDS"
            && SkinTemplateEngine.Expand("{kindLabel}/{kindUpper}", new ApiDeviceSnapshot { Kind = "mic" }, kinds, 0) == "\u9ea6\u514b\u98ce/MIC", "earbuds and microphones have their own labels");

        // Noise must not line up in columns: with the low bits of the generator every column was one shade.
        using (var tile = SkinTextureCache.BuildTileBitmap("noise", 80, false)) {
            Check(tile.Width == SkinTextureCache.TextureTile && tile.Height == SkinTextureCache.TextureTile, "noise uses a 128 px tile");
            int[] perColumn = new int[tile.Width];
            int painted = 0;
            for (int x = 0; x < tile.Width; x++) for (int y = 0; y < tile.Height; y++) if (tile.GetPixel(x, y).A > 0) { perColumn[x]++; painted++; }
            double mean = painted / (double)tile.Width, spread = 0;
            foreach (int n in perColumn) spread += (n - mean) * (n - mean);
            spread = Math.Sqrt(spread / tile.Width);
            Check(painted > 500 && spread < mean * 0.5, "noise is spread evenly over the columns (mean " + mean.ToString("0.0") + ", deviation " + spread.ToString("0.0") + ")");
        }
    }

    static ApiSnapshot FourDevices(DateTime now) {
        return new ApiSnapshot {
            Schema = 1, DeviceCount = 4, VisualPreferences = new ApiVisualPreferences(),
            Devices = new List<ApiDeviceSnapshot> {
                new ApiDeviceSnapshot { Id = "m", Name = "ATK A9 Air+", Kind = "mouse", Transport = "2.4G", Capability = "battery", Percent = 100, Online = true, Dpi = new ApiDpiSnapshot { Current = 1600 } },
                new ApiDeviceSnapshot { Id = "b", Name = "TWS Pro", Kind = "earbuds", Transport = "BLE", Capability = "battery", Percent = 58, Online = true, Buds = new ApiBudsSnapshot { Left = 100, Right = 58, Case = 36, CaseCharging = true } },
                new ApiDeviceSnapshot { Id = "k", Name = "INFI 75", Kind = "keyboard", Transport = "2.4G", Capability = "battery", Percent = 46, Online = true, Charging = true },
                new ApiDeviceSnapshot { Id = "c", Name = "Desk Mic", Kind = "mic", Transport = "USB", Capability = "battery", Percent = 8, Low = true, Online = true }
            },
            SupporterSession = new ApiSupporterSession {
                Tier = "founder", Ticket = new string('a', 32), Pid = 1234, VerifiedServerPid = 1234, HostVerified = true, RemainingSeconds = 300,
                ExpiresAtUtc = now.AddSeconds(300).ToString("o"), ReceivedAtUtc = now
            }
        };
    }

    static void AllSkinsDayAndNight() {
        DateTime now = new DateTime(2026, 5, 20, 2, 0, 0, DateTimeKind.Utc);
        var snap = FourDevices(now);
        int tested = 0;
        foreach (string path in Directory.GetFiles(skinsDir, "*.json")) {
            string name = Path.GetFileName(path);
            if (name == "skin.schema.json") continue;
            LoadedSkin skin;
            string err;
            Check(SkinLoader.TryLoadFromFile(path, out skin, out err), name + " loads: " + err);
            using (skin) {
                var doc = skin.Document;
                Check(doc.SchemaVersion == "1.3" && doc.IsAdaptive && doc.LightTokens != null && doc.DarkTokens != null, name + " is a v1.3 skin with day and night tokens");
                Size size = SkinRenderer.ComputeLogicalSize(doc, snap, ApiConnectionState.Connected);
                foreach (var el in doc.DeviceTemplate) {
                    // A glow is clipped to the card, and a line may be the divider that stands in the gap between two tiles.
                    if (el.Type == "haze" || el.Type == "line") continue;
                    bool right = (el.Anchor ?? "").EndsWith("Right", StringComparison.OrdinalIgnoreCase);
                    float edge = Math.Max(0f, el.X) + el.Width;
                    Check(edge <= doc.Layout.ItemWidth + 3f && (right || el.X >= -2f) && el.Y + el.Height <= doc.Layout.ItemHeight + 3f,
                        name + ": '" + el.Type + " " + (el.Text ?? "") + "' stays inside its tile");
                }
                var shots = new Bitmap[2];
                try {
                    foreach (bool dark in new[] { false, true }) {
                        var look = new PluginAppearance(dark, false);
                        Action<Graphics, SizeF, ChassisCache> paint = delegate(Graphics g, SizeF sz, ChassisCache cache) {
                            SkinRenderer.Paint(g, sz, skin, snap, ApiConnectionState.Connected, "", false, false, "", null, null, now, look, cache);
                        };
                        var direct = DibLayeredSurface.RenderToBitmap(size, 1f, delegate(Graphics g, SizeF sz) { paint(g, sz, null); });
                        shots[dark ? 1 : 0] = direct;
                        using (var cache = new ChassisCache())
                        using (var first = DibLayeredSurface.RenderToBitmap(size, 1f, delegate(Graphics g, SizeF sz) { paint(g, sz, cache); }))
                        using (var second = DibLayeredSurface.RenderToBitmap(size, 1f, delegate(Graphics g, SizeF sz) { paint(g, sz, cache); })) {
                            Check(cache.BuildCount == 1 && PixelDifferences(first, second) == 0, name + " reuses one chassis for the next frame, dark=" + dark);
                        }
                        // Nothing may be cut off at the window edge except the card itself: a see-through skin keeps its border clear.
                        Color corner = direct.GetPixel(0, 0);
                        Check(corner.A < 255, name + " keeps its corner free, dark=" + dark);
                        if (doc.Canvas.Background == "transparent") {
                            int touched = 0;
                            for (int x = 0; x < direct.Width; x++) if (direct.GetPixel(x, 0).A > 24 || direct.GetPixel(x, direct.Height - 1).A > 24) touched++;
                            for (int y = 0; y < direct.Height; y++) if (direct.GetPixel(0, y).A > 24 || direct.GetPixel(direct.Width - 1, y).A > 24) touched++;
                            Check(touched == 0, name + " draws nothing across the window edge, dark=" + dark + " (" + touched + " px)");
                        }
                    }
                    Check(PixelDifferences(shots[0], shots[1]) > 200, name + " looks different in Day and Night");
                } finally {
                    foreach (var shot in shots) if (shot != null) shot.Dispose();
                }
            }
            tested++;
        }
        Check(tested == 24, "all 24 skins were rendered in both tones (" + tested + ")");
    }

    static void LegacySkinAliasRedirect() {
        string user = Path.Combine(outputDir, "alias-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        string absentSession = Path.Combine(user, "no-session.json");
        Directory.CreateDirectory(user);
        try {
            var field = typeof(SkinPluginContext).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic);
            string[] old = { "ice-neumorph.json", "daylight-glass.json" }, target = { "ink-crystal.json", "pro-telemetry-dock.json" };
            for (int i = 0; i < old.Length; i++) {
                Check(!File.Exists(Path.Combine(skinsDir, old[i])) && File.Exists(Path.Combine(skinsDir, target[i])), old[i] + " was merged into " + target[i]);
                Check(SkinPluginContext.CanonicalSkinName(old[i], user, skinsDir) == target[i] && SkinPluginContext.CanonicalSkinName(old[i].ToUpperInvariant(), user, skinsDir) == target[i], old[i] + " redirects");
                string config = Path.Combine(user, "settings-" + i + ".cfg");
                PluginSettings.SaveAtomic(config, new PluginSettings { SkinName = old[i] });
                using (var ctx = new SkinPluginContext(skinsDir, user, config, absentSession, null, false)) {
                    Check(((PluginSettings)field.GetValue(ctx)).SkinName == target[i], "saved settings that name " + old[i] + " open " + target[i]);
                    ctx.RequestExit("host_exit");
                }
                File.Copy(Path.Combine(skinsDir, "bento-glass.json"), Path.Combine(user, old[i]));
                Check(SkinPluginContext.CanonicalSkinName(old[i], user, skinsDir) == old[i], "a user's own " + old[i] + " wins over the redirect");
            }
            Check(SkinPluginContext.CanonicalSkinName("bento-glass.json", user, skinsDir) == "bento-glass.json" && SkinPluginContext.CanonicalSkinName(null, user, skinsDir) == null, "other names pass through");
        } finally {
            PluginExitState.Clear();
            Directory.Delete(user, true);
        }
    }

    static void AppearanceCommitAndRestingTimers() {
        var savedOffline = PluginThemeResolver.OfflineDarkOverrideForTest;
        try {
            // Order: this plugin's own setting, the connected main app, then the offline answer.
            var host = new ApiSnapshot { VisualPreferences = new ApiVisualPreferences { ResolvedTheme = "light" } };
            PluginThemeResolver.OfflineDarkOverrideForTest = true;
            Check(!PluginThemeResolver.ResolveIsDark(new PluginSettings(), host, ApiConnectionState.Connected), "a connected main app decides the tone");
            Check(PluginThemeResolver.ResolveIsDark(new PluginSettings(), host, ApiConnectionState.Offline), "a stale snapshot does not");
            Check(PluginThemeResolver.ResolveIsDark(new PluginSettings { ThemeOverride = "dark" }, host, ApiConnectionState.Connected)
                && !PluginThemeResolver.ResolveIsDark(new PluginSettings { ThemeOverride = "light" }, null, ApiConnectionState.Offline), "the user's own choice beats both");
            host.VisualPreferences.ResolvedTheme = "sepia";
            Check(PluginThemeResolver.ResolveIsDark(new PluginSettings { ThemeOverride = "nonsense" }, host, ApiConnectionState.Connected), "unknown values fall through to the offline answer");

            DateTime now = DateTime.UtcNow;
            LoadedSkin skin;
            string err;
            Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, "ink-crystal.json"), out skin, out err), "ink-crystal loads: " + err);
            using (skin)
            using (var window = new LayeredSkinWindow(null, false, false, 0.5, 0.5, "", 100)) {
                bool dark = true;
                window.AppearanceSource = delegate { return new PluginAppearance(dark, false); };
                window.Show();
                window.ApplyViewState(skin, FourDevices(now), ApiConnectionState.Connected, "", "");
                PumpUntil(delegate { return !window.IsAnimationTimerEnabled; }, 3000);
                int renders = window.RenderCount, builds = window.ChassisBuilds;
                Check(renders > 0 && builds == 1, "the skin is on screen from one chassis build");
                foreach (int message in new[] { 0x001A, 0x031A }) SendMessage(window.Handle, message, IntPtr.Zero, IntPtr.Zero);
                Check(window.RenderCount == renders, "a settings message without a tone change costs no repaint");
                dark = false;
                SendMessage(window.Handle, 0x001A, IntPtr.Zero, IntPtr.Zero);
                Check(window.RenderCount == renders + 1 && window.ChassisBuilds == builds + 1 && !window.Appearance.Dark, "WM_SETTINGCHANGE repaints once when the tone changed");
                dark = true;
                SendMessage(window.Handle, 0x031A, IntPtr.Zero, IntPtr.Zero);
                Check(window.RenderCount == renders + 2 && window.Appearance.Dark, "WM_THEMECHANGED does the same");

                // Ordinary windows rest with zero timers; click-through windows arm a 250 ms Ctrl+LeftAlt watcher (0.0% idle CPU)
                // and tighten to 50 ms during active temporary unlock or context menu interaction.
                Check(!window.IsUnlockWatchTimerEnabled && !window.IsAnimationTimerEnabled && !window.IsCommitRetryPending, "an ordinary skin window rests with zero timers");
                renders = window.RenderCount;
                PumpFor(300);
                Check(window.RenderCount == renders, "an idle skin window does not repaint");
                var restingWatch = (System.Windows.Forms.Timer)window.GetType().GetField("unlockWatchTimer", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(window);
                window.ApplyWindowOptions(true, false, 100);
                Check(window.IsUnlockWatchTimerEnabled && restingWatch.Interval == 250, "idle click-through window keeps Ctrl+LeftAlt wake watcher armed at 250 ms");
                window.EvaluateTempUnlockTick(true);
                Check(window.IsTempUnlocked && window.IsUnlockWatchTimerEnabled && restingWatch.Interval == 50, "active temporary unlock tightens the watcher to 50 ms");
                window.EvaluateTempUnlockTick(false);
                Check(!window.IsTempUnlocked && window.IsUnlockWatchTimerEnabled && restingWatch.Interval == 250, "exiting temporary unlock relaxes the watcher back to 250 ms");
                window.EvaluateTempUnlockTick(true);
                window.Hide();
                Check(!window.IsUnlockWatchTimerEnabled, "a hidden window stops the watcher immediately");
                window.Show();
                window.EvaluateTempUnlockTick(true);
                window.ApplyWindowOptions(false, false, 100);
                Check(!window.IsUnlockWatchTimerEnabled, "turning click-through off stops the watcher at once");

                // A frame Windows refuses is retried a few times and never counts as shown.
                bool accept = false;
                int asked = 0;
                window.CommitResultForTest = delegate { asked++; return accept; };
                renders = window.RenderCount;
                Rectangle bounds = window.CurrentPhysicalBounds;
                window.ResetPositionAndUnlock();
                Check(asked == 1 && window.RenderCount == renders && window.CurrentPhysicalBounds == bounds && window.IsCommitRetryPending, "a refused frame keeps the old bounds and schedules a retry");
                PumpUntil(delegate { return !window.IsCommitRetryPending && asked >= 1 + CommitRetry.MaxAttempts; }, 4000);
                PumpFor(500);
                Check(asked == 1 + CommitRetry.MaxAttempts && !window.IsCommitRetryPending, "retries stop after " + CommitRetry.MaxAttempts + " (" + asked + ")");
                window.RenderNow();
                Check(window.IsCommitRetryPending, "the next real update starts over");
                accept = true;
                PumpUntil(delegate { return window.RenderCount > renders; }, 2000);
                Check(window.RenderCount == renders + 1 && window.CurrentPhysicalBounds != bounds && !window.IsCommitRetryPending, "an accepted retry commits the new bounds and rests");
                window.AllowClose();
            }

            // A paid ticket ends on its own; the reminder is a one-shot that exists only while a ticket can expire.
            Check(!SkinEntitlementGate.MillisecondsToExpiry(new ApiSnapshot(), now).HasValue && !SkinEntitlementGate.MillisecondsToExpiry(null, now).HasValue, "without a ticket there is nothing to wait for");
            int? left = SkinEntitlementGate.MillisecondsToExpiry(FourDevices(now), now);
            Check(left.HasValue && left.Value > 290000 && left.Value <= 300100, "a fresh ticket is due when it says (" + left + " ms)");
        } finally {
            PluginThemeResolver.OfflineDarkOverrideForTest = savedOffline;
        }
    }

    static void ThemeSwitchHandleSafety() {
        DateTime now = DateTime.UtcNow;
        var self = Process.GetCurrentProcess();
        IntPtr process = self.Handle;
        LoadedSkin skin;
        string err;
        Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, "pro-telemetry-dock.json"), out skin, out err), "pro-telemetry-dock loads: " + err);
        bool dark = false;
        Func<PluginAppearance> source = delegate { return new PluginAppearance(dark, false); };
        var companions = new List<CompanionWindow>();
        using (skin)
        using (var window = new LayeredSkinWindow(null, false, false, 0.5, 0.5, "", 100))
        using (var air = new AirPopWindow { AppearanceSource = source }) {
            try {
                window.AppearanceSource = source;
                window.Show();
                window.ApplyViewState(skin, FourDevices(now), ApiConnectionState.Connected, "", "");
                foreach (string id in CompanionIds.All) {
                    var companion = CompanionHost.Create(null, new CompanionSettings { Id = id, AnchorXRatio = 0.5, AnchorYRatio = 0.5 });
                    companion.AppearanceSource = source;
                    companion.UpdateState(CompanionState("founder"));
                    companion.Show();
                    companions.Add(companion);
                }
                Action flip = delegate {
                    dark = !dark;
                    window.SyncAppearance();
                    air.SyncAppearance();
                    foreach (var companion in companions) companion.SyncAppearance();
                    Application.DoEvents();
                };
                for (int i = 0; i < 4; i++) flip();
                GC.Collect(); GC.WaitForPendingFinalizers(); Application.DoEvents();
                int gdi = GetGuiResources(process, 0), users = GetGuiResources(process, 1), renders = window.RenderCount;
                var counts = companions.ConvertAll(delegate(CompanionWindow c) { return c.RenderCount; });
                for (int i = 0; i < 48; i++) flip();
                Check(window.RenderCount >= renders + 48 && window.Appearance.Dark == dark, "every switch repaints the skin");
                for (int i = 0; i < companions.Count; i++) Check(companions[i].RenderCount >= counts[i] + 48, companions[i].Config.Id + " repaints on every switch");
                GC.Collect(); GC.WaitForPendingFinalizers(); Application.DoEvents();
                int gdiAfter = GetGuiResources(process, 0), usersAfter = GetGuiResources(process, 1);
                GC.KeepAlive(self);
                Check(gdi > 0 && gdiAfter - gdi <= 8 && usersAfter - users <= 8, "48 day/night switches leak no handles (GDI " + gdi + "->" + gdiAfter + ", USER " + users + "->" + usersAfter + ")");
                Console.WriteLine("  theme switches: GDI " + gdi + "->" + gdiAfter + ", USER " + users + "->" + usersAfter);
            } finally {
                foreach (var companion in companions) { companion.AllowClose(); companion.Dispose(); }
                window.AllowClose();
            }
        }
    }

    static void SchemaV12TokensForwardDegradeAndAntiRenameGate() {
        // 1. All 24 built-in skins load with zero warnings (14 free + 10 supporter)
        string[] allFiles = Directory.GetFiles(skinsDir, "*.json", SearchOption.TopDirectoryOnly);
        int freeCount = 0, supporterCount = 0;
        for (int i = 0; i < allFiles.Length; i++) {
            string fn = Path.GetFileName(allFiles[i]);
            if (String.Equals(fn, "skin.schema.json", StringComparison.OrdinalIgnoreCase)) continue;
            LoadedSkin sk;
            string err;
            Check(SkinLoader.TryLoadFromFile(allFiles[i], out sk, out err) && sk != null, "v1.2 built-in skin loads cleanly (" + fn + "): " + err);
            Check(sk.Warnings.Count == 0, "v1.2 built-in skin has zero warnings (" + fn + ")");
            if (fn.StartsWith("supporter-", StringComparison.OrdinalIgnoreCase)) {
                supporterCount++;
                Check(SkinEntitlementGate.SkinRequestsCollectorEntitlement(sk), "supporter skin requests collector entitlement: " + fn);
            } else {
                freeCount++;
                Check(!SkinEntitlementGate.SkinRequestsCollectorEntitlement(sk), "free skin does not require collector entitlement: " + fn);
            }
            sk.Dispose();
        }
        Check(freeCount == 14 && supporterCount == 10, "exact 24 built-in skins: 14 free + 10 supporter (actual " + freeCount + "+" + supporterCount + ")");

        // 2. Schema v1.2 OpenUI tokens + forward-compatible degradation (unknown future element/field/texture/effect + clamped values)
        string tmpDir = Path.Combine(outputDir, "wp08-v12");
        Directory.CreateDirectory(tmpDir);
        string forwardJson = "{"
            + "\"schema\":1,\"schemaVersion\":\"1.2\",\"id\":\"future-test\",\"name\":\"Future v1.2\",\"futureTopLevelField\":{\"nested\":true},"
            + "\"tokens\":{\"surface\":\"#101828E0\",\"accent\":\"#38BDF8FF\",\"textPrimary\":\"#F8FAFCFF\"},"
            + "\"canvas\":{\"padding\":120,\"cornerRadius\":500,\"background\":\"$surface\",\"borderColor\":\"$accent\",\"borderWidth\":40,\"texture\":\"quantumMesh\",\"effect\":\"hyperGlow\",\"textureOpacity\":9.9},"
            + "\"layout\":{\"mode\":\"vertical\",\"itemWidth\":220,\"itemHeight\":48,\"maxDevices\":4},"
            + "\"elements\":[{\"type\":\"futureHoloChart\",\"x\":0,\"y\":0,\"width\":100,\"height\":40}],"
            + "\"deviceTemplate\":["
            + "{\"type\":\"rect\",\"x\":0,\"y\":0,\"width\":220,\"height\":48,\"cornerRadius\":999,\"fill\":\"$surface\",\"opacity\":5.5},"
            + "{\"type\":\"text\",\"x\":10,\"y\":10,\"width\":180,\"height\":24,\"text\":\"{name} {percentText}\",\"color\":\"$textPrimary\"}"
            + "]}";
        LoadedSkin fwdSkin;
        string fwdErr;
        Check(SkinLoader.TryLoadFromBytes(Encoding.UTF8.GetBytes(forwardJson), "future.json", tmpDir, out fwdSkin, out fwdErr) && fwdSkin != null,
            "Schema v1.2 gracefully loads unknown future fields/types/effects and clamps out-of-range metrics: " + fwdErr);
        Check(fwdSkin.Warnings.Count >= 3, "forward degradation records non-fatal warnings");
        Check(fwdSkin.Document.Canvas.Padding == 64 && fwdSkin.Document.Canvas.CornerRadius == 128f && fwdSkin.Document.Canvas.BorderWidth == 8f && fwdSkin.Document.Canvas.TextureOpacity <= 0.65f,
            "out-of-range canvas metrics safely clamped");
        Check(fwdSkin.Document.Elements[0].Type == "noop" && fwdSkin.Document.DeviceTemplate[0].Opacity == 1f,
            "unknown future element degrades to noop and element opacity clamps to 1.0");
        var snap = new ApiSnapshot {
            Schema = 1, DeviceCount = 1,
            Devices = new List<ApiDeviceSnapshot> { new ApiDeviceSnapshot { Id = "m1", Name = "ATK A9", Kind = "mouse", Capability = "battery", Percent = 86, Online = true, Fresh = true } }
        };
        using (var bmp = DibLayeredSurface.RenderToBitmap(SkinRenderer.ComputeLogicalSize(fwdSkin.Document, snap, ApiConnectionState.Connected), 1f, delegate(Graphics g, SizeF sz) {
            SkinRenderer.Paint(g, sz, fwdSkin, snap, ApiConnectionState.Connected, "", false, false, "");
        })) {
            Check(bmp.GetPixel(bmp.Width / 2, bmp.Height / 2).A > 150, "forward-degraded Schema v1.2 skin renders cleanly with resolved $tokens");
        }
        fwdSkin.Dispose();

        // 3. Static pre-composited texture cache avoids per-frame allocations
        SkinTextureCache.Clear();
        var b1 = SkinTextureCache.GetOrCreate("carbon", 0.24f, false);
        var b2 = SkinTextureCache.GetOrCreate("carbon", 0.24f, false);
        Check(b1 != null && Object.ReferenceEquals(b1, b2) && SkinTextureCache.CachedCount == 1, "SkinTextureCache reuses pre-composited brush without re-allocating per frame");

        // 4. Anti-rename entitlement gate: copying supporter-obsidian-carbon.json as stolen-carbon.json without ticket auto-downgrades to static glass
        string carbonRaw = File.ReadAllText(Path.Combine(skinsDir, "supporter-obsidian-carbon.json"), Encoding.UTF8);
        string strippedRename = carbonRaw.Replace("\"tier\": \"supporter\",", "").Replace("supporter-obsidian-carbon", "stolen-carbon");
        string stolenPath = Path.Combine(tmpDir, "stolen-carbon.json");
        File.WriteAllText(stolenPath, strippedRename, new UTF8Encoding(false));
        LoadedSkin stolenSkin;
        Check(SkinLoader.TryLoadFromFile(stolenPath, out stolenSkin, out fwdErr) && stolenSkin != null, "renamed collector skin parses for gate check");
        DateTime now = new DateTime(2026, 12, 25, 1, 0, 0, DateTimeKind.Utc);

        var freeDecision = SkinEntitlementGate.Evaluate(stolenSkin, snap, ApiConnectionState.Connected, now);
        Check(freeDecision.RequiresCollectorEntitlement && freeDecision.DowngradedToStaticGlass && !freeDecision.CollectorFeaturesActive,
            "renamed collector skin with stripped tier still requires entitlement (carbon/champagneGold) and auto-downgrades without memory ticket");

        var trialSnap = new ApiSnapshot {
            Schema = 1, DeviceCount = 1, Devices = snap.Devices,
            SupporterSession = new ApiSupporterSession {
                Tier = "trial", Ticket = "0123456789abcdef0123456789abcdef", Pid = 4242, VerifiedServerPid = 4242, HostVerified = true, RemainingSeconds = 275,
                ExpiresAtUtc = now.AddSeconds(275).ToString("o", CultureInfo.InvariantCulture),
                ReceivedAtUtc = now
            }
        };
        var trialDecision = SkinEntitlementGate.Evaluate(stolenSkin, trialSnap, ApiConnectionState.Connected, now.AddSeconds(10));
        Check(trialDecision.CollectorFeaturesActive && !trialDecision.DowngradedToStaticGlass && trialDecision.EffectiveTier == "trial" && trialDecision.TrialBadgeText == "典藏试装 · 04:25",
            "valid memory trial ticket unlocks collector effects and formats 典藏试装 · MM:SS badge (" + trialDecision.TrialBadgeText + ")");

        var expiredDecision = SkinEntitlementGate.Evaluate(stolenSkin, trialSnap, ApiConnectionState.Connected, now.AddSeconds(300));
        Check(expiredDecision.DowngradedToStaticGlass && !expiredDecision.CollectorFeaturesActive,
            "expired trial ticket immediately downgrades collector skin back to static glass");

        // P1-2: trial without PID / mismatched PID / unverified host fails closed
        var badTrialPid = new ApiSnapshot {
            Schema = 1, DeviceCount = 1, Devices = snap.Devices,
            SupporterSession = new ApiSupporterSession {
                Tier = "trial", Ticket = "0123456789abcdef0123456789abcdef", Pid = 0, VerifiedServerPid = 4242, HostVerified = true, RemainingSeconds = 275,
                ExpiresAtUtc = now.AddSeconds(275).ToString("o", CultureInfo.InvariantCulture), ReceivedAtUtc = now
            }
        };
        Check(SkinEntitlementGate.Evaluate(stolenSkin, badTrialPid, ApiConnectionState.Connected, now).DowngradedToStaticGlass,
            "P1-2 trial with Pid=0 fails closed");

        // Red-team P1-01/P1-02: missing expiresAtUtc fails closed; spoofed user classic ID cannot elevate nodes
        var missingExpSnap = new ApiSnapshot {
            Schema = 1, DeviceCount = 1, Devices = snap.Devices,
            SupporterSession = new ApiSupporterSession {
                Tier = "founder", TierRank = 3, Ticket = "fedcba9876543210fedcba9876543210", Pid = 4242, VerifiedServerPid = 4242, HostVerified = true, ExpiresAtUtc = ""
            }
        };
        Check(SkinEntitlementGate.Evaluate(stolenSkin, missingExpSnap, ApiConnectionState.Connected, now).DowngradedToStaticGlass,
            "missing expiresAtUtc fails closed to free even for founder claim");

        // P1-2: monotonic Stopwatch cap defeats system clock rollback for paid tier, and zero 5-minute grace margin
        var prevSw = SkinEntitlementGate.StopwatchTimestampProvider;
        try {
            long baseTicks = 1000000L;
            SkinEntitlementGate.StopwatchTimestampProvider = delegate { return baseTicks; };
            var monoSnap = new ApiSnapshot {
                Schema = 1, DeviceCount = 1, Devices = snap.Devices,
                SupporterSession = new ApiSupporterSession {
                    Tier = "founder", TierRank = 3, Ticket = "fedcba9876543210fedcba9876543210", Pid = 4242, VerifiedServerPid = 4242, HostVerified = true,
                    ExpiresAtUtc = now.AddHours(6).ToString("o", CultureInfo.InvariantCulture),
                    ReceivedAtUtc = now,
                    ReceivedAtStopwatch = baseTicks
                }
            };
            Check(!SkinEntitlementGate.Evaluate(stolenSkin, monoSnap, ApiConnectionState.Connected, now).DowngradedToStaticGlass,
                "P1-2 verified paid ticket unlocks while within monotonic and wall-clock lifetime");
            Check(SkinEntitlementGate.Evaluate(stolenSkin, monoSnap, ApiConnectionState.Connected, now.AddHours(6).AddSeconds(1)).DowngradedToStaticGlass,
                "P1-2 paid ticket expires immediately past expiresAtUtc (no 5-minute grace margin)");
            // Advance monotonic clock by 7 hours while rolling wall clock backwards by 2 hours
            SkinEntitlementGate.StopwatchTimestampProvider = delegate { return baseTicks + (long)(7.0 * 3600.0 * Stopwatch.Frequency); };
            Check(SkinEntitlementGate.Evaluate(stolenSkin, monoSnap, ApiConnectionState.Connected, now.AddHours(-2)).DowngradedToStaticGlass,
                "P1-2 monotonic Stopwatch lifetime cap blocks wall-clock rollback extension");
        } finally {
            SkinEntitlementGate.StopwatchTimestampProvider = prevSw;
        }
        LoadedSkin spoofClassic;
        string spoofJson = carbonRaw.Replace("\"effect\": \"hudReticle\"", "\"effect\": \"holoPrism\"");
        string spoofPath = Path.Combine(tmpDir, "supporter-obsidian-carbon.json");
        File.WriteAllText(spoofPath, spoofJson, new UTF8Encoding(false));
        if (SkinLoader.TryLoadFromFile(spoofPath, out spoofClassic, out fwdErr) && spoofClassic != null) {
            spoofClassic.IsBuiltIn = false;
            Check(SkinEntitlementGate.RequiredRankForSkin(spoofClassic) >= 2,
                "user custom skin spoofing classic ID never drops coffee/founder node requirements to supporter");
            spoofClassic.Dispose();
        }
        // Red-team P2-10: slide offset stays strictly inside work area
        var waTest = new Rectangle(0, 0, 1920, 1040);
        var slideTarget = new Rectangle(1920 - 300 - 16, 800, 300, 100);
        var clampedPos = AirPopPlacement.ApplySlideOffset(slideTarget, AirPopEdge.RightBottom, 0f, 36, waTest);
        Check(clampedPos.X + 300 <= waTest.Right && clampedPos.X >= waTest.Left,
            "Air-Pop slide animation stays strictly clamped inside target workArea");

        var supporterSnap = new ApiSnapshot {
            Schema = 1, DeviceCount = 1, Devices = snap.Devices,
            SupporterSession = new ApiSupporterSession {
                Tier = "founder", TierRank = 3, Ticket = "fedcba9876543210fedcba9876543210", MemberNo = "NO.001", Pid = 4242, VerifiedServerPid = 4242, HostVerified = true,
                ExpiresAtUtc = now.AddHours(6).ToString("o", CultureInfo.InvariantCulture),
                ReceivedAtUtc = now
            }
        };
        Size csz = SkinRenderer.ComputeLogicalSize(stolenSkin.Document, supporterSnap, ApiConnectionState.Connected);
        using (var bmpFree = DibLayeredSurface.RenderToBitmap(csz, 1f, delegate(Graphics g, SizeF sz) {
            SkinRenderer.Paint(g, sz, stolenSkin, snap, ApiConnectionState.Connected, "", false, false, "", null, null, now);
        }))
        using (var bmpSup = DibLayeredSurface.RenderToBitmap(csz, 1f, delegate(Graphics g, SizeF sz) {
            SkinRenderer.Paint(g, sz, stolenSkin, supporterSnap, ApiConnectionState.Connected, "", false, false, "", null, null, now);
        }))
        using (var bmpTrial = DibLayeredSurface.RenderToBitmap(csz, 1f, delegate(Graphics g, SizeF sz) {
            SkinRenderer.Paint(g, sz, stolenSkin, trialSnap, ApiConnectionState.Connected, "", false, false, "", null, null, now);
        })) {
            int diffFreeVsSup = 0;
            int diffTrialVsSup = 0;
            for (int y = 2; y < csz.Height - 2; y += 2) {
                for (int x = 2; x < csz.Width - 2; x += 2) {
                    if (bmpFree.GetPixel(x, y) != bmpSup.GetPixel(x, y)) diffFreeVsSup++;
                    if (bmpTrial.GetPixel(x, y) != bmpSup.GetPixel(x, y)) diffTrialVsSup++;
                }
            }
            Check(diffFreeVsSup > 200, "unticketed downgraded static glass differs visibly from unlocked collector finish (diff=" + diffFreeVsSup + ")");
            Check(diffTrialVsSup > 30, "trial render draws 典藏试装 badge plaque over collector finish (diff=" + diffTrialVsSup + ")");
        }
        stolenSkin.Dispose();

        // 5. P3-Skins-24 regression: exact 24 IDs/tiers, zero haze/prismBorder/starPetals/prismSweep, layout diversity & polish
        var expectedTierById = new Dictionary<string, string>(StringComparer.Ordinal) {
            { "analog-rack", "free" }, { "bento-glass", "free" }, { "braun-ceramic", "free" }, { "cyber-telemetry", "free" },
            { "desktop-corner-grid", "free" }, { "glass-minimal", "free" }, { "ink-crystal", "free" }, { "mond-minimal", "free" },
            { "neon-hud-rings", "free" }, { "nothing-matrix", "free" }, { "obsidian-ultra-slim", "free" }, { "pro-telemetry-dock", "free" },
            { "tws-earbuds-studio", "free" }, { "vertical-bars-card", "free" },
            { "supporter-obsidian-carbon", "supporter" }, { "supporter-amber-glass", "supporter" }, { "supporter-aurora-pulse", "supporter" },
            { "supporter-cyber-hud", "supporter" }, { "supporter-sakura-bloom", "supporter" }, { "supporter-starlit-ink", "supporter" },
            { "supporter-split-flap", "coffee" }, { "supporter-neo-brutal", "coffee" },
            { "supporter-champagne-acoustic", "founder" }, { "supporter-holo-prism", "founder" }
        };
        int legacyCloneCount = 0;
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < allFiles.Length; i++) {
            string fn = Path.GetFileName(allFiles[i]);
            if (String.Equals(fn, "skin.schema.json", StringComparison.OrdinalIgnoreCase)) continue;
            LoadedSkin sk;
            string e3;
            Check(SkinLoader.TryLoadFromFile(allFiles[i], out sk, out e3) && sk != null, "P3 reload skin: " + fn);
            using (sk) {
                sk.IsBuiltIn = true;
                var d = sk.Document;
                seenIds.Add(d.Id);
                string expTier;
                Check(expectedTierById.TryGetValue(d.Id, out expTier) && d.MinTier == expTier && d.SchemaVersion == "1.3",
                    "P3 exact ID & minTier preserved: " + d.Id + " (" + d.MinTier + ")");
                Check(!d.Canvas.PrismBorder && d.Canvas.Effect != "starpetals" && d.Canvas.Effect != "prismsweep",
                    "P3 retired prismBorder/starPetals/prismSweep in " + d.Id);
                bool hasHaze = false;
                if (d.Elements != null) {
                    for (int k = 0; k < d.Elements.Count; k++) if (d.Elements[k] != null && d.Elements[k].Type == "haze") hasHaze = true;
                }
                if (d.DeviceTemplate != null) {
                    for (int k = 0; k < d.DeviceTemplate.Count; k++) if (d.DeviceTemplate[k] != null && d.DeviceTemplate[k].Type == "haze") hasHaze = true;
                }
                Check(!hasHaze, "P3 removed muddy haze element in " + d.Id);
                if (d.Id.StartsWith("supporter-", StringComparison.Ordinal) && d.Layout.Mode == "vertical" && d.Layout.ItemWidth == 270 && d.Layout.ItemHeight == 58) {
                    legacyCloneCount++;
                }
                if (d.Id == "nothing-matrix") {
                    Check(d.LightTokens.Accent == "#111317FF" && d.DarkTokens.Accent == "#F5F7FAFF", "nothing-matrix uses monochrome ink accent with red dot only");
                }
                if (d.Id == "tws-earbuds-studio") {
                    int budRings = 0;
                    for (int k = 0; k < d.DeviceTemplate.Count; k++) {
                        var el = d.DeviceTemplate[k];
                        if (el != null && el.Type == "ring" && el.Width == 36f && el.Height == 36f && (el.ValueSource == "budsleft" || el.ValueSource == "budsright" || el.ValueSource == "budscase")) budRings++;
                    }
                    Check(budRings == 3, "tws-earbuds-studio defines 36px precision triple rings for L/R/Case");
                }
                if (d.Category == "compact") {
                    Check(!String.IsNullOrWhiteSpace(d.LightTokens.Track) && !String.IsNullOrWhiteSpace(d.DarkTokens.Track)
                        && !String.IsNullOrWhiteSpace(d.LightTokens.Halo) && !String.IsNullOrWhiteSpace(d.DarkTokens.Halo),
                        "compact skin defines explicit $track and $halo tokens for complex wallpapers: " + d.Id);
                }
            }
        }
        Check(seenIds.Count == 24 && legacyCloneCount == 0, "P3 preserves all 24 exact IDs and eliminates legacy 270x58 supporter clones");

        // 5b. 4-tier minTier distribution (14 free + 6 supporter + 2 coffee + 2 founder) & cross-tier downgrade checks
        int tFree = 0, tSup = 0, tCoffee = 0, tFounder = 0;
        for (int i = 0; i < allFiles.Length; i++) {
            string fn = Path.GetFileName(allFiles[i]);
            if (String.Equals(fn, "skin.schema.json", StringComparison.OrdinalIgnoreCase)) continue;
            LoadedSkin sk;
            string e2;
            Check(SkinLoader.TryLoadFromFile(allFiles[i], out sk, out e2) && sk != null, "reload skin for minTier audit: " + fn);
            sk.IsBuiltIn = true;
            int r = SkinEntitlementGate.RequiredRankForSkin(sk);
            if (r == 0) tFree++;
            else if (r == 1) tSup++;
            else if (r == 2) tCoffee++;
            else tFounder++;
            sk.Dispose();
        }
        Check(tFree == 14 && tSup == 6 && tCoffee == 2 && tFounder == 2,
            "4-tier skin distribution is 14 free + 6 supporter + 2 coffee + 2 founder (actual " + tFree + "/" + tSup + "/" + tCoffee + "/" + tFounder + ")");

        Func<string, ApiSnapshot> makeTierSnap = delegate(string tierName) {
            return new ApiSnapshot {
                Schema = 1, DeviceCount = 1, Devices = snap.Devices,
                SupporterSession = new ApiSupporterSession {
                    Tier = tierName, TierRank = SkinEntitlementGate.TierRank(tierName),
                    Ticket = "0123456789abcdef0123456789abcdef", MemberNo = "NO.042", Pid = 4242, VerifiedServerPid = 4242, HostVerified = true,
                    ExpiresAtUtc = now.AddHours(6).ToString("o", CultureInfo.InvariantCulture), ReceivedAtUtc = now
                }
            };
        };

        LoadedSkin classicCarbon, coffeeFlap, founderHolo;
        Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, "supporter-obsidian-carbon.json"), out classicCarbon, out fwdErr), "load classic supporter-obsidian-carbon");
        classicCarbon.IsBuiltIn = true;
        Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, "supporter-split-flap.json"), out coffeeFlap, out fwdErr), "load coffee supporter-split-flap");
        coffeeFlap.IsBuiltIn = true;
        Check(SkinLoader.TryLoadFromFile(Path.Combine(skinsDir, "supporter-holo-prism.json"), out founderHolo, out fwdErr), "load founder supporter-holo-prism");
        founderHolo.IsBuiltIn = true;
        try {
            var supSnap = makeTierSnap("supporter");
            var cofSnap = makeTierSnap("coffee");
            var fndSnap = makeTierSnap("founder");

            // Legacy supporter keeps all 6 classics intact, but downgrades coffee/founder skins
            Check(!SkinEntitlementGate.Evaluate(classicCarbon, supSnap, ApiConnectionState.Connected, now).DowngradedToStaticGlass,
                "supporter tier keeps legacy classic 6 skins 100% unlocked");
            Check(SkinEntitlementGate.Evaluate(coffeeFlap, supSnap, ApiConnectionState.Connected, now).DowngradedToStaticGlass,
                "supporter tier auto-downgrades coffee skin supporter-split-flap");
            Check(SkinEntitlementGate.Evaluate(founderHolo, supSnap, ApiConnectionState.Connected, now).DowngradedToStaticGlass,
                "supporter tier auto-downgrades founder skin supporter-holo-prism");

            // Coffee unlocks coffee + supporter skins, but downgrades founder skin
            Check(!SkinEntitlementGate.Evaluate(coffeeFlap, cofSnap, ApiConnectionState.Connected, now).DowngradedToStaticGlass,
                "coffee tier unlocks supporter-split-flap");
            Check(SkinEntitlementGate.Evaluate(founderHolo, cofSnap, ApiConnectionState.Connected, now).DowngradedToStaticGlass,
                "coffee tier auto-downgrades founder skin supporter-holo-prism");

            // Founder unlocks everything
            Check(!SkinEntitlementGate.Evaluate(founderHolo, fndSnap, ApiConnectionState.Connected, now).DowngradedToStaticGlass,
                "founder tier unlocks supporter-holo-prism");

            // Stripping minTier + renaming founder skin to local custom file still downgrades on coffee tier
            string strippedFounder = File.ReadAllText(Path.Combine(skinsDir, "supporter-holo-prism.json"), Encoding.UTF8)
                .Replace("\"minTier\": \"founder\",", "")
                .Replace("\"tier\": \"founder\",", "")
                .Replace("supporter-holo-prism", "renamed-holo");
            string renamedFounderPath = Path.Combine(tmpDir, "renamed-holo.json");
            File.WriteAllText(renamedFounderPath, strippedFounder, new UTF8Encoding(false));
            LoadedSkin renamedFounder;
            Check(SkinLoader.TryLoadFromFile(renamedFounderPath, out renamedFounder, out fwdErr) && renamedFounder != null, "renamed founder skin loads for gate check");
            Check(SkinEntitlementGate.Evaluate(renamedFounder, cofSnap, ApiConnectionState.Connected, now).DowngradedToStaticGlass,
                "renamed founder skin with stripped minTier still downgrades on coffee tier (holoPrism/prismBorder node gate)");
            Check(!SkinEntitlementGate.Evaluate(renamedFounder, fndSnap, ApiConnectionState.Connected, now).DowngradedToStaticGlass,
                "renamed founder skin unlocks cleanly on founder tier");
            renamedFounder.Dispose();
        } finally {
            classicCarbon.Dispose();
            coffeeFlap.Dispose();
            founderHolo.Dispose();
        }
    }

    static void AirPopPlacementHoverPauseAndTwsRender() {
        // 1. W3C open-ui Collision Flip & Shift on multi-monitor negative coordinates + MyDockFinder avoid zone
        AirPopEdge resolved;
        Rectangle negWork = new Rectangle(-1920, 0, 1920, 1040);
        Rectangle rNeg = AirPopPlacement.ComputeSafeRect(new Size(302, 86), negWork, null, AirPopEdge.RightBottom, out resolved);
        Check(rNeg.Left >= negWork.Left && rNeg.Right <= negWork.Right && rNeg.Top >= negWork.Top && rNeg.Bottom <= negWork.Bottom && resolved == AirPopEdge.RightBottom,
            "AirPopPlacement clamps cleanly inside negative-coordinate secondary monitor");

        Rectangle primaryWork = new Rectangle(0, 0, 1920, 1040);
        Rectangle dockRightBottom = new Rectangle(1500, 920, 420, 120);
        Rectangle rFlipped = AirPopPlacement.ComputeSafeRect(new Size(302, 86), primaryWork, new[] { dockRightBottom }, AirPopEdge.RightBottom, out resolved);
        Check(!rFlipped.IntersectsWith(dockRightBottom) && primaryWork.Contains(rFlipped) && resolved == AirPopEdge.LeftBottom,
            "AirPopPlacement flips to LeftBottom when RightBottom collides with dock/avoid zone");

        Rectangle bottomDockFullWidth = new Rectangle(0, 960, 1920, 80);
        Rectangle rShifted = AirPopPlacement.ComputeSafeRect(new Size(302, 86), primaryWork, new[] { bottomDockFullWidth }, AirPopEdge.RightBottom, out resolved);
        Check(!rShifted.IntersectsWith(bottomDockFullWidth) && primaryWork.Contains(rShifted),
            "AirPopPlacement shifts/flips away from full-width bottom MyDockFinder dock bar");

        // 2. Deterministic AirPopStateMachine: 3.5s auto-dismiss, Pause-on-Hover + 1.2s leave grace, manual close, 0-timer when hidden
        var sm = new AirPopStateMachine();
        Check(!sm.NeedsTimer && sm.Phase == AirPopPhase.Hidden, "AirPopStateMachine starts Hidden with zero timer wakeup");
        Check(AirPopStateMachine.ShouldTriggerForMicroEvent("device_connected") && AirPopStateMachine.ShouldTriggerForMicroEvent("charging_started") && !AirPopStateMachine.ShouldTriggerForMicroEvent("device_disconnected"),
            "AirPop triggers only on connect / plug-in micro events");

        DateTime t0 = new DateTime(2026, 12, 25, 2, 0, 0, DateTimeKind.Utc);
        var twsPayload = new AirPopPayload {
            EventType = "device_connected", DeviceId = "pods1", DeviceName = "AirPods Pro 2", DeviceKind = "earbuds",
            Percent = 82, Charging = true, EntitlementTier = "trial", TrialRemainingSeconds = 260, TrialBadgeText = "典藏试装 · 04:20",
            Buds = new ApiBudsSnapshot { Left = 85, Right = 82, Case = 96, LeftCharging = false, RightCharging = false, CaseCharging = true }
        };
        sm.Show(twsPayload, t0);
        Check(sm.NeedsTimer && sm.Phase == AirPopPhase.Entering, "Show transitions to Entering and requests timer");
        sm.Step(t0.AddMilliseconds(250));
        Check(sm.Phase == AirPopPhase.Visible && sm.SlideProgress == 1f, "Entering finishes into Visible state");

        // Pause-on-Hover keeps card open indefinitely while hovered
        sm.SetHovered(true, t0.AddMilliseconds(1000));
        sm.Step(t0.AddSeconds(12));
        Check(sm.Phase == AirPopPhase.Visible && sm.IsHovered, "Pause-on-Hover freezes 3.5s countdown while cursor stays over card");

        // Mouse leave starts 1.2s grace countdown
        sm.SetHovered(false, t0.AddSeconds(12));
        sm.Step(t0.AddSeconds(12).AddMilliseconds(900));
        Check(sm.Phase == AirPopPhase.Visible, "Air-Pop stays visible within 1.2s hover-leave grace");
        sm.Step(t0.AddSeconds(12).AddMilliseconds(1250));
        Check(sm.Phase == AirPopPhase.Exiting, "Air-Pop starts Exiting after 1.2s hover-leave grace");
        sm.Step(t0.AddSeconds(12).AddMilliseconds(1500));
        Check(sm.Phase == AirPopPhase.Hidden && !sm.NeedsTimer, "Air-Pop returns to Hidden and disables timer (0% idle CPU)");

        // Manual close button ('x') dismisses immediately
        sm.Show(twsPayload, t0.AddSeconds(20));
        sm.Step(t0.AddSeconds(20).AddMilliseconds(250));
        sm.DismissNow(t0.AddSeconds(20).AddMilliseconds(300));
        Check(sm.Phase == AirPopPhase.Exiting, "DismissNow transitions directly to Exiting");
        sm.Step(t0.AddSeconds(20).AddMilliseconds(550));
        Check(sm.Phase == AirPopPhase.Hidden && !sm.NeedsTimer, "Manual close reaches Hidden cleanly");

        // 3. AirPopRenderer paints TWS triple rings + Free vs Collector/Trial styling + close hotspot cleanly
        Size szTws = AirPopRenderer.ComputeLogicalSize(twsPayload);
        Check(szTws.Height >= 110 && AirPopRenderer.GetCloseButtonRect(szTws).Width >= 14f, "TWS Air-Pop allocates triple-ring height and close hotspot");
        var freePayload = new AirPopPayload {
            EventType = "charging_started", DeviceId = "m1", DeviceName = "ATK A9 Air+", DeviceKind = "mouse",
            Percent = 64, Charging = true, EntitlementTier = "free"
        };
        using (var twsBmp = DibLayeredSurface.RenderToBitmap(szTws, 1f, delegate(Graphics g, SizeF sz) {
            AirPopRenderer.Paint(g, sz, twsPayload, true, 0.35f);
        }))
        using (var freeBmp = DibLayeredSurface.RenderToBitmap(AirPopRenderer.ComputeLogicalSize(freePayload), 1f, delegate(Graphics g, SizeF sz) {
            AirPopRenderer.Paint(g, sz, freePayload, false, 0.2f);
        })) {
            Check(twsBmp.GetPixel(szTws.Width / 2, szTws.Height / 2).A > 180 && freeBmp.GetPixel(60, 40).A > 180,
                "AirPopRenderer produces crisp opaque anti-aliased pixels for TWS trial and free single-device cards");
        }

        // 4. Air-Pop 4-tier visual evolution plaques & distinct renders (free / supporter / coffee / founder / trial)
        var pFree = new AirPopPayload { EventType = "device_connected", DeviceId = "m1", DeviceName = "ATK A9", DeviceKind = "mouse", Percent = 80, EntitlementTier = "free" };
        var pSup = new AirPopPayload { EventType = "device_connected", DeviceId = "m1", DeviceName = "ATK A9", DeviceKind = "mouse", Percent = 80, EntitlementTier = "supporter", MemberNo = "NO.012" };
        var pCof = new AirPopPayload { EventType = "device_connected", DeviceId = "m1", DeviceName = "ATK A9", DeviceKind = "mouse", Percent = 80, EntitlementTier = "coffee", MemberNo = "NO.088" };
        var pFnd = new AirPopPayload { EventType = "charging_started", DeviceId = "m1", DeviceName = "ATK A9", DeviceKind = "mouse", Percent = 80, Charging = true, EntitlementTier = "founder", MemberNo = "NO.007" };
        Check(AirPopRenderer.FormatTierPlaqueText(pFree) == "", "Air-Pop free tier renders no collector plaque");
        Check(AirPopRenderer.FormatTierPlaqueText(pSup) == "支持者", "Air-Pop supporter tier renders 支持者 plaque");
        Check(AirPopRenderer.FormatTierPlaqueText(pCof) == "NO.088", "Air-Pop coffee tier renders NO.xxx owner plaque");
        Check(AirPopRenderer.FormatTierPlaqueText(pFnd) == "FOUNDER NO.007", "Air-Pop founder tier renders FOUNDER NO.xxx plaque");
        Check(AirPopRenderer.FormatTierPlaqueText(twsPayload) == "典藏试装 · 04:20", "Air-Pop trial tier renders 典藏试装 · MM:SS watermark");

        Size sSingle = AirPopRenderer.ComputeLogicalSize(pFree);
        using (var bFree = DibLayeredSurface.RenderToBitmap(sSingle, 1f, delegate(Graphics g, SizeF sz) { AirPopRenderer.Paint(g, sz, pFree, false, 0.25f); }))
        using (var bSup = DibLayeredSurface.RenderToBitmap(sSingle, 1f, delegate(Graphics g, SizeF sz) { AirPopRenderer.Paint(g, sz, pSup, false, 0.25f); }))
        using (var bCof = DibLayeredSurface.RenderToBitmap(sSingle, 1f, delegate(Graphics g, SizeF sz) { AirPopRenderer.Paint(g, sz, pCof, false, 0.25f); }))
        using (var bFnd = DibLayeredSurface.RenderToBitmap(sSingle, 1f, delegate(Graphics g, SizeF sz) { AirPopRenderer.Paint(g, sz, pFnd, false, 0.25f); })) {
            Func<Bitmap, Bitmap, int> countDiff = delegate(Bitmap a, Bitmap b) {
                int diff = 0;
                for (int y = 0; y < sSingle.Height; y += 2)
                    for (int x = 0; x < sSingle.Width; x += 2)
                        if (a.GetPixel(x, y) != b.GetPixel(x, y)) diff++;
                return diff;
            };
            Check(countDiff(bFree, bSup) > 40 && countDiff(bSup, bCof) > 80 && countDiff(bCof, bFnd) > 150,
                "Air-Pop 4 tiers (free/supporter/coffee/founder) render visibly distinct visual evolutions");
        }

        // 5. Air-Pop gamepad vector glyph renders non-empty pixels distinct from generic device glyph
        using (var padBmp = new Bitmap(32, 32, PixelFormat.Format32bppPArgb))
        using (var devBmp = new Bitmap(32, 32, PixelFormat.Format32bppPArgb)) {
            using (var g1 = Graphics.FromImage(padBmp)) AirPopRenderer.DrawDeviceGlyph(g1, "gamepad", new RectangleF(2, 2, 28, 28), Color.White);
            using (var g2 = Graphics.FromImage(devBmp)) AirPopRenderer.DrawDeviceGlyph(g2, "device", new RectangleF(2, 2, 28, 28), Color.White);
            int padOpaque = 0, diffPadVsDev = 0;
            for (int y = 0; y < 32; y++) {
                for (int x = 0; x < 32; x++) {
                    Color c1 = padBmp.GetPixel(x, y);
                    Color c2 = devBmp.GetPixel(x, y);
                    if (c1.A > 40) padOpaque++;
                    if (c1 != c2) diffPadVsDev++;
                }
            }
            Check(padOpaque > 30 && diffPadVsDev > 30, "AirPopRenderer draws distinct non-empty vector gamepad glyph (" + padOpaque + " px, diff=" + diffPadVsDev + ")");
        }
        var padPayload = new AirPopPayload {
            EventType = "device_connected", DeviceId = "gp1", DeviceName = "Xbox Controller", DeviceKind = "gamepad",
            Percent = 76, Charging = false, EntitlementTier = "free"
        };
        using (var padCard = DibLayeredSurface.RenderToBitmap(AirPopRenderer.ComputeLogicalSize(padPayload), 1f, delegate(Graphics g, SizeF sz) {
            AirPopRenderer.Paint(g, sz, padPayload, false, 0f);
        })) {
            Check(padCard.GetPixel(42, 42).A > 40, "AirPopRenderer.Paint renders gamepad card without error");
        }

        // 6. AirPopWindow timer convergence: 16ms during enter/exit, single-shot wait when Visible, stopped on hover & Hidden (0% idle CPU)
        using (var airWin = new AirPopWindow()) {
            DateTime wt0 = new DateTime(2026, 12, 27, 9, 0, 0, DateTimeKind.Utc);
            Check(!airWin.IsTimerRunning && airWin.CurrentPhase == AirPopPhase.Hidden, "AirPopWindow rests with timer stopped before show");
            airWin.ShowForPayload(new AirPopPayload {
                EventType = "device_connected", DeviceId = "gp2", DeviceName = "DualSense", DeviceKind = "gamepad",
                Percent = 88, EntitlementTier = "free"
            }, Screen.PrimaryScreen, null, AirPopEdge.RightBottom, wt0);
            Check(airWin.IsTimerRunning && airWin.CurrentTimerInterval == 16 && airWin.CurrentPhase == AirPopPhase.Entering,
                "AirPopWindow uses 16ms timer during Entering slide animation");

            airWin.StepFrame(wt0.AddMilliseconds(240));
            Check(airWin.CurrentPhase == AirPopPhase.Visible && airWin.IsTimerRunning && airWin.CurrentTimerInterval > 500,
                "AirPopWindow switches out of 16ms loop to single-shot dismiss wait once Visible (interval=" + airWin.CurrentTimerInterval + "ms)");

            airWin.ApplyHoverState(true, wt0.AddMilliseconds(600));
            Check(airWin.CurrentPhase == AirPopPhase.Visible && !airWin.IsTimerRunning,
                "AirPopWindow stops timer completely during Pause-on-Hover (0% idle CPU)");

            airWin.ApplyHoverState(false, wt0.AddSeconds(10));
            Check(airWin.CurrentPhase == AirPopPhase.Visible && airWin.IsTimerRunning && airWin.CurrentTimerInterval >= 1000,
                "AirPopWindow arms 1.2s leave-grace wait after mouse leave (interval=" + airWin.CurrentTimerInterval + "ms)");

            airWin.StepFrame(wt0.AddSeconds(10).AddMilliseconds(1250));
            Check(airWin.CurrentPhase == AirPopPhase.Exiting && airWin.IsTimerRunning && airWin.CurrentTimerInterval == 16,
                "AirPopWindow resumes 16ms timer for smooth Exiting animation");

            airWin.StepFrame(wt0.AddSeconds(10).AddMilliseconds(1500));
            Check(airWin.CurrentPhase == AirPopPhase.Hidden && !airWin.IsTimerRunning,
                "AirPopWindow stops timer and hides cleanly once Exiting finishes");
            airWin.AllowClose();
        }
    }

    static bool CloseTo(Color a, Color b, int tol) {
        return Math.Abs(a.R - b.R) <= tol && Math.Abs(a.G - b.G) <= tol && Math.Abs(a.B - b.B) <= tol;
    }

    static Bitmap RenderPluginMenuSample(string style, bool dark, bool hc) {
        PluginContextMenu.StyleOverrideForTest = style;
        PluginContextMenu.DarkOverrideForTest = dark;
        PluginContextMenu.HighContrastOverrideForTest = hc;
        var invokeFlags = BindingFlags.Instance | BindingFlags.NonPublic;
        using (var menu = new ContextMenuStrip { AutoSize = false, Size = new Size(200, 96) }) {
            var hoverItem = new ToolStripMenuItem("悬停项") { AutoSize = false, Size = new Size(192, 28), Checked = true };
            hoverItem.Select();
            var sep = new ToolStripSeparator { AutoSize = false, Size = new Size(192, 8) };
            var subItem = new ToolStripMenuItem("子菜单") { AutoSize = false, Size = new Size(192, 28) };
            subItem.DropDownItems.Add(new ToolStripMenuItem("子项"));
            menu.Items.Add(hoverItem);
            menu.Items.Add(sep);
            menu.Items.Add(subItem);
            PluginContextMenu.Apply(menu);
            var renderer = menu.Renderer;
            var bmp = new Bitmap(200, 96);
            using (var g = Graphics.FromImage(bmp)) {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Default;
                var bgArgs = new ToolStripRenderEventArgs(g, menu, new Rectangle(0, 0, 200, 96), menu.BackColor);
                renderer.GetType().GetMethod("OnRenderToolStripBackground", invokeFlags).Invoke(renderer, new object[] { bgArgs });
                renderer.GetType().GetMethod("OnRenderToolStripBorder", invokeFlags).Invoke(renderer, new object[] { bgArgs });
                renderer.GetType().GetMethod("OnRenderMenuItemBackground", invokeFlags).Invoke(renderer, new object[] { new ToolStripItemRenderEventArgs(g, hoverItem) });
                renderer.GetType().GetMethod("OnRenderItemCheck", invokeFlags).Invoke(renderer, new object[] { new ToolStripItemImageRenderEventArgs(g, hoverItem, new Rectangle(0, 0, 24, 28)) });
                renderer.GetType().GetMethod("OnRenderItemText", invokeFlags).Invoke(renderer, new object[] { new ToolStripItemTextRenderEventArgs(g, hoverItem, "悬停项", new Rectangle(28, 0, 140, 28), menu.ForeColor, menu.Font, TextFormatFlags.Left) });
                var sepState = g.Save();
                g.TranslateTransform(0, 32);
                renderer.GetType().GetMethod("OnRenderSeparator", invokeFlags).Invoke(renderer, new object[] { new ToolStripSeparatorRenderEventArgs(g, sep, false) });
                g.Restore(sepState);
                var subState = g.Save();
                g.TranslateTransform(0, 44);
                renderer.GetType().GetMethod("OnRenderArrow", invokeFlags).Invoke(renderer, new object[] { new ToolStripArrowRenderEventArgs(g, subItem, new Rectangle(170, 0, 20, 28), menu.ForeColor, ArrowDirection.Right) });
                g.Restore(subState);
                Check(g.SmoothingMode == System.Drawing.Drawing2D.SmoothingMode.None && g.PixelOffsetMode == System.Drawing.Drawing2D.PixelOffsetMode.Default,
                    "PluginContextMenu restores Graphics state for " + style + " dark=" + dark + " hc=" + hc);
            }
            return bmp;
        }
    }

    static void PluginContextMenuSixThemesAndHandleSafety() {
        var prevDark = PluginContextMenu.DarkOverrideForTest;
        var prevStyle = PluginContextMenu.StyleOverrideForTest;
        var prevHc = PluginContextMenu.HighContrastOverrideForTest;
        var prevSource = PluginContextMenu.ThemeKeySource;
        try {
            PluginContextMenu.ThemeKeySource = null;
            string[] keys = MyFinder.SharedUi.ThemeTokens6.Keys;
            foreach (bool dark in new[] { false, true }) {
                var shots = new Dictionary<string, Bitmap>();
                try {
                    foreach (string key in keys) {
                        int expectedCorner = key == "nothing" ? 1 : 2;
                        Check(PluginContextMenu.ResolveDwmCornerPreference(key, false) == expectedCorner, "plugin DWM corner for " + key + " is " + expectedCorner);
                        Check(PluginContextMenu.ResolveDwmCornerPreference(key, true) == 0, "plugin DWM corner high contrast returns 0 for " + key);
                        var tokens = MyFinder.SharedUi.ThemeTokens6.Get(key, dark);
                        Color border = PluginContextMenu.ResolveMenuBorderColor(tokens, false);
                        Check(MyFinder.SharedUi.ThemeTokens6.ContrastRatio(border, tokens.OpaqueSurface) >= 1.25, "plugin border contrast >= 1.25 for " + key + " dark=" + dark);
                        Check(PluginContextMenu.ResolveMenuBorderColor(tokens, true) == SystemColors.WindowText, "plugin high contrast border uses WindowText");

                        Bitmap normal = RenderPluginMenuSample(key, dark, false);
                        shots[key] = normal;
                        using (Bitmap hcBmp = RenderPluginMenuSample(key, dark, true)) {
                            Check(PixelDifferences(normal, hcBmp) > 200, "plugin high contrast strips theme decoration for " + key + " dark=" + dark);
                        }
                        if (key == "leica") {
                            Color brass = dark ? Color.FromArgb(212, 172, 98) : Color.FromArgb(142, 100, 32);
                            bool foundBrass = false;
                            for (int y = 4; y < 24 && !foundBrass; y++)
                                for (int x = 6; x <= 12 && !foundBrass; x++)
                                    if (CloseTo(normal.GetPixel(x, y), brass, 12)) foundBrass = true;
                            Check(foundBrass, "plugin leica hover renders brass left indicator bar (dark=" + dark + ")");
                            using (Bitmap hcLeica = RenderPluginMenuSample("leica", dark, true)) {
                                bool hcBrass = false;
                                for (int y = 4; y < 24 && !hcBrass; y++)
                                    for (int x = 6; x <= 12 && !hcBrass; x++)
                                        if (CloseTo(hcLeica.GetPixel(x, y), brass, 12)) hcBrass = true;
                                Check(!hcBrass, "plugin high contrast disables leica brass bar (dark=" + dark + ")");
                            }
                        }
                        if (key == "retro") {
                            Color lip = dark ? Color.FromArgb(16, 19, 22) : Color.FromArgb(157, 167, 166);
                            Check(CloseTo(normal.GetPixel(100, 93), lip, 4) && CloseTo(normal.GetPixel(100, 94), lip, 4),
                                "plugin retro menu renders solid 2px bottom keycap lip (dark=" + dark + ")");
                        }
                        if (key == "nothing") {
                            Color red = dark ? Color.FromArgb(255, 85, 56) : Color.FromArgb(214, 54, 29);
                            bool foundRed = false;
                            for (int y = 6; y < 22 && !foundRed; y++)
                                for (int x = 10; x <= 24 && !foundRed; x++)
                                    if (CloseTo(normal.GetPixel(x, y), red, 18)) foundRed = true;
                            Check(foundRed, "plugin nothing menu renders vermilion checkmark accent (dark=" + dark + ")");
                        }
                    }
                    for (int i = 0; i < keys.Length; i++)
                        for (int j = i + 1; j < keys.Length; j++)
                            Check(PixelDifferences(shots[keys[i]], shots[keys[j]]) > 120,
                                "plugin distinct rendered output between " + keys[i] + " and " + keys[j] + " (dark=" + dark + ")");
                } finally {
                    foreach (var kv in shots) if (kv.Value != null) kv.Value.Dispose();
                }
            }

            // Warm-up + 72 render passes verifying zero GDI/USER handle leaks
            var self = Process.GetCurrentProcess();
            IntPtr proc = self.Handle;
            using (var warm = RenderPluginMenuSample("mica", false, false)) { }
            GC.Collect(); GC.WaitForPendingFinalizers(); Application.DoEvents();
            int gdiBefore = GetGuiResources(proc, 0);
            int userBefore = GetGuiResources(proc, 1);
            for (int round = 0; round < 6; round++) {
                foreach (string key in keys) {
                    foreach (bool dark in new[] { false, true }) {
                        using (var shot = RenderPluginMenuSample(key, dark, false)) { }
                    }
                }
            }
            GC.Collect(); GC.WaitForPendingFinalizers(); Application.DoEvents();
            int gdiAfter = GetGuiResources(proc, 0);
            int userAfter = GetGuiResources(proc, 1);
            GC.KeepAlive(self);
            Check(gdiBefore > 0 && gdiAfter - gdiBefore <= 8 && userAfter - userBefore <= 8,
                "72 plugin context menu theme renders leak no handles (GDI " + gdiBefore + "->" + gdiAfter + ", USER " + userBefore + "->" + userAfter + ")");
        } finally {
            PluginContextMenu.DarkOverrideForTest = prevDark;
            PluginContextMenu.StyleOverrideForTest = prevStyle;
            PluginContextMenu.HighContrastOverrideForTest = prevHc;
            PluginContextMenu.ThemeKeySource = prevSource;
        }
    }

    [STAThread]
    static int Main(string[] args) {
        outputDir = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Path.GetTempPath(), "myfinder-skin-widget-tests");
        skinsDir = args.Length > 1 ? Path.GetFullPath(args[1]) : Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "skins"));
        uiV2Dir = args.Length > 2 ? Path.GetFullPath(args[2]) : UiV2Assets.Locate(skinsDir);
        // Every legacy group renders the vector fallback deterministically; SharedUiFoundationWiring opts in to the shells.
        UiV2Assets.SetDirectoryOverride(null);
        Directory.CreateDirectory(outputDir);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();

        Run("Wave 3A exit-state persistence and stale cleanup",ExitStatePersistence);
        Run("Self-close hardening: early mutex release, close guard, locked settings, RunLoop catch", SelfCloseAndLifecycleHardening);
        Run("JSON skin schema, CSS colors, templates, and PNG/path security", SkinSchemaAndSecurity);
        Run("GetExtendedTcpTable PID port guard and live chunked SSE + 401 rotation", LoopbackPortGuardAndLiveSse);
        Run("LayeredSkinWindow click-through, Ctrl+LeftAlt unlock, WM_CANCELMODE, atomic settings", LayeredWindowClickThroughAndSettings);
        Run("named EventWaitHandle IPC reload, rescue, and graceful exit", NamedEventIpcReloadRescueExit);
        Run("PluginContextMenu Fluent dark/light styling and submenu sync", ThemedPluginContextMenuRender);
        Run("PluginContextMenu six themes, high contrast, and handle safety", PluginContextMenuSixThemesAndHandleSafety);
        Run("multi-wallpaper 4-skin & cold-start/offline visual showcase", VisualShowcaseAndColdStartRender);
        Run("visualPreferences DTO and live SSE micro_event parsing", VisualPreferencesAndMicroEventSse);
        Run("semanticColorMode (neutral / tricolor / mono) bar & text differentiation", SemanticColorModeDifferentiation);
        Run("finite-duration micro-animations and 0% idle CPU timer stop", FiniteMicroAnimationsAndIdleZeroCpuTimer);
        Run("TWS buds triple battery and read-only dpi.current skin tokens", TwsBudsAndReadOnlyDpiSkinTokens);
        Run("session file validation, LocalApiClient disposal safety, and menu handle cleanup", SessionHardeningAndClientLifecycle);
        Run("SkinRenderer non-finite float, overflow, clock-rollback, and RoundRect guards", SkinRendererHardeningGuards);
        Run("#3793 all 24 skins fit 100% and charging 100% without ellipsis", AllSkinsFit100PercentWithoutEllipsis);
        Run("WP-08 Schema v1.2 tokens, forward degradation, texture cache, and anti-rename entitlement gate", SchemaV12TokensForwardDegradeAndAntiRenameGate);
        Run("Schema v1.3 day/night tokens, new elements, and unchanged v1.0-v1.2 rules", SchemaV13RulesAndCascade);
        Run("all 24 skins in Day and Night: distinct, unclipped, repeatable through the chassis cache", AllSkinsDayAndNight);
        Run("merged skins keep their old names, and a user's own file always wins", LegacySkinAliasRedirect);
        Run("theme resolver order, appearance messages, refused commits, and resting timers", AppearanceCommitAndRestingTimers);
        Run("48 theme switches leak no GDI or USER handles", ThemeSwitchHandleSafety);
        Run("WP-08 Air-Pop Collision Flip & Shift, Pause-on-Hover, 0-timer idle, and TWS render", AirPopPlacementHoverPauseAndTwsRender);
        Run("WP-10 companion tier gating, anti-tamper downgrade, and settings", CompanionTierGatingAndAntiTamper);
        Run("companions in Day and Night at every tier, and refused frames", CompanionDayAndNight);
        Run("WP-10 companion rendering, trial watermark, moods, and crisp pixels", CompanionRenderingAndWatermark);
        Run("WP-10 static pedestal cache and untrusted image path rejection", CompanionPedestalCacheAndImageSafety);
        Run("WP-10 zero-timer idle, 220ms flap, fullscreen freeze, and host lifecycle", CompanionTimersFreezeAndHost);
        Run("WP-10 console input and audio-action client", CompanionConsoleInputAndClient);
        Run("v2.3 shared UI: ThemeTokens6, NoActivateMenuHost, ui-v2 shells, P6 switch/wheel, P7 sheets", SharedUiFoundationWiring);
        Run("WP-10 companion GDI/USER handle safety", CompanionGdiHandleSafety);

        Console.WriteLine(checks + " checks, " + failures + " failed groups");
        return failures == 0 ? 0 : 1;
    }
}
