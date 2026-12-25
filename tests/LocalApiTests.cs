using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class LocalApiTests {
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

    static string SendRawHttp(int port, string rawRequest, out int statusCode) {
        statusCode = 0;
        using (var client = new TcpClient()) {
            client.Connect(IPAddress.Loopback, port);
            client.ReceiveTimeout = 4000;
            client.SendTimeout = 4000;
            using (var stream = client.GetStream()) {
                byte[] req = Encoding.UTF8.GetBytes(rawRequest);
                stream.Write(req, 0, req.Length);
                stream.Flush();
                using (var ms = new MemoryStream()) {
                    byte[] buf = new byte[4096];
                    int read;
                    while ((read = stream.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, read);
                    string text = Encoding.UTF8.GetString(ms.ToArray());
                    int sp1 = text.IndexOf(' ');
                    int sp2 = sp1 > 0 ? text.IndexOf(' ', sp1 + 1) : -1;
                    if (sp1 > 0 && sp2 > sp1) Int32.TryParse(text.Substring(sp1 + 1, sp2 - sp1 - 1), out statusCode);
                    int split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    return split >= 0 ? text.Substring(split + 4) : text;
                }
            }
        }
    }

    static string PostRpc(int port, string token, string body, out int statusCode, string extraHeaders = "") {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        string req = "POST /rpc HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nContent-Type: application/json\r\nContent-Length: " + bytes.Length + "\r\n"
            + (token != null ? "Authorization: Bearer " + token + "\r\n" : "")
            + extraHeaders
            + "Connection: close\r\n\r\n" + body;
        return SendRawHttp(port, req, out statusCode);
    }

    static void LifecycleAuthAclRpcAndSse() {
        string dataDir = Path.Combine(output, "api-data-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        string settingsPath = Path.Combine(dataDir, "settings.json");

        var pref = new AudioBindings { ThemeStyle = "graphite", RememberReadings = false };
        Check(pref.LocalApi != null && !pref.LocalApi.Enabled && pref.LocalApi.Port == 0, "LocalApi defaults disabled with ephemeral port");
        DeviceSettings.UseTransientConfiguration(pref);

        using (var owner = new TrayContext(false,
            delegate(bool b) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 88, TimestampUtc = DateTime.UtcNow } }; },
            delegate(int s) { return null; },
            null, null, false, null, null, null, delegate { return false; },
            null, null, null, null,
            delegate(AudioBindings s) { DeviceSettings.SaveBindings(settingsPath, s); DeviceSettings.UseTransientConfiguration(s); },
            false, null, dataDir)) {
            ((System.Windows.Forms.Timer)Field(owner, "refresh")).Stop();
            owner.Current = new BatteryReading { Percent = 88, TimestampUtc = DateTime.UtcNow };
            owner.NativeMousePresent = true;
            owner.GenericReady = true;
            owner.WirelessDevices = new[] {
                new WirelessDevice { Id = "dev-1", Name = "ROG Delta II", Kind = "headset", Transport = "2.4 GHz", Percent = 52, Fresh = true, Online = true, ConnectionState = "connected", ConfirmedAtUtc = DateTime.UtcNow.ToString("o") },
                new WirelessDevice {
                    Id = "dev-pods", Name = "AirPods Pro 2", Kind = "earbuds", Transport = "BLE", Percent = 75, Fresh = true, Online = true, ConnectionState = "connected", ConfirmedAtUtc = DateTime.UtcNow.ToString("o"),
                    Buds = new WirelessBudsInfo { Left = 80, Right = 75, Case = 92, CaseCharging = true, LeftInCase = false, RightInCase = false }
                },
                new WirelessDevice { Id = "dev-phone", Name = "Phone", Kind = "phone", Transport = "手机连接", Percent = 66, Fresh = true, Online = true, ConnectionState = "connected", ConfirmedAtUtc = DateTime.UtcNow.ToString("o") },
                new WirelessDevice {
                    Id = "dev-mouse", Name = "Viper V3 Pro", Kind = "mouse", Provider = "razer", Transport = "2.4 GHz", Percent = 84, Fresh = true, Online = true, ConnectionState = "connected", ConfirmedAtUtc = DateTime.UtcNow.ToString("o"),
                    Dpi = new WirelessDpi { Supported = true, CanSet = true, CanEditValue = true, Current = 1600, Stages = new[] { 800, 1600, 3200 }, TargetToken = new string('f', 64), CheckedAtUtc = DateTime.UtcNow.ToString("o") }
                }
            };

            Check(!owner.LocalApiRunning, "disabled by default -> not running");
            string sessionPath = owner.LocalApiSessionPath;
            Check(!File.Exists(sessionPath), "no session file while disabled");

            // Enable API
            var next = DeviceSettings.Current;
            next.LocalApi.Enabled = true;
            next.LocalApi.Port = 0;
            owner.SavePreferences(next);
            owner.ConfigurationChanged(false);

            Check(owner.LocalApiRunning && owner.LocalApiPort >= 1024, "API starts on loopback ephemeral port");
            Check(File.Exists(sessionPath), "api-session.json created");

            // Verify ACL is restricted strictly to current Windows user (no Users / Everyone)
            var acl = File.GetAccessControl(sessionPath);
            Check(acl.AreAccessRulesProtected, "session file disables inherited ACLs");
            var currentSid = WindowsIdentity.GetCurrent().User;
            var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
            Check(rules.Count == 1, "session file has exactly one ACL rule");
            foreach (FileSystemAccessRule rule in rules) {
                Check(rule.IdentityReference.Equals(currentSid), "session file ACL grants access only to current user");
            }

            var sessionObj = (Dictionary<string, object>)PackJson.Parse(File.ReadAllBytes(sessionPath));
            string token = (string)sessionObj["token"];
            int port = owner.LocalApiPort;
            Check(!String.IsNullOrEmpty(token) && token.Length == 64, "token is 256-bit hex");

            // Security checks
            int status;
            PostRpc(port, null, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", out status);
            Check(status == 401, "missing Bearer token returns 401");

            PostRpc(port, "0000000000000000000000000000000000000000000000000000000000000000", "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", out status);
            Check(status == 401, "wrong Bearer token returns 401");

            PostRpc(port, token, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", out status, "Origin: https://evil.example\r\n");
            Check(status == 403, "Origin header is rejected with 403");

            SendRawHttp(port, "POST /rpc?token=" + token + " HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nAuthorization: Bearer " + token + "\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}", out status);
            Check(status == 400, "query-string token is rejected with 400");

            SendRawHttp(port, "POST /rpc HTTP/1.1\r\nHost: evil.example\r\nAuthorization: Bearer " + token + "\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}", out status);
            Check(status == 400, "non-loopback Host header is rejected with 400");

            SendRawHttp(port, "POST /rpc HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nTransfer-Encoding: chunked\r\nAuthorization: Bearer " + token + "\r\nConnection: close\r\n\r\n0\r\n\r\n", out status);
            Check(status == 400, "Transfer-Encoding header is rejected with 400");

            SendRawHttp(port, "POST http://127.0.0.1:" + port + "/rpc HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nAuthorization: Bearer " + token + "\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}", out status);
            Check(status == 400, "absolute-form proxy request target is rejected with 400");

            // Valid RPC: ping / getSnapshot / listDevices
            string pingReply = PostRpc(port, token, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", out status);
            Check(status == 200 && pingReply.Contains("\"ok\":true"), "ping succeeds");

            string snapReply = PostRpc(port, token, "{\"jsonrpc\":\"2.0\",\"id\":\"s1\",\"method\":\"getSnapshot\"}", out status);
            Check(status == 200 && snapReply.Contains("\"ROG Delta II\"") && snapReply.Contains("\"percent\":52") && !snapReply.Contains(dataDir), "getSnapshot returns live sanitized devices without file paths");
            Check(snapReply.Contains("\"kind\":\"earbuds\"") && snapReply.Contains("\"buds\":{\"left\":80,\"right\":75,\"case\":92,\"leftCharging\":false,\"rightCharging\":false,\"caseCharging\":true,\"leftInCase\":false,\"rightInCase\":false}"), "getSnapshot exposes Contract B kind=earbuds and buds triple battery");
            Check(snapReply.Contains("\"kind\":\"phone\""), "getSnapshot exposes Contract B kind=phone");
            Check(snapReply.Contains("\"dpi\":{\"current\":1600}"), "getSnapshot exposes read-only dpi.current");
            Check(!snapReply.Contains("targetToken") && !snapReply.Contains("canSet") && !snapReply.Contains("canEditValue") && !snapReply.Contains(new string('f', 64)), "getSnapshot NEVER leaks DPI targetToken or write capabilities");

            string listReply = PostRpc(port, token, "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"listDevices\"}", out status);
            Check(status == 200 && listReply.Contains("\"devices\":[") && listReply.Contains("\"percent\":88") && listReply.Contains("\"buds\":") && listReply.Contains("\"dpi\":{\"current\":1600}"), "listDevices returns native + wireless + buds + read-only dpi.current");
            Check(!listReply.Contains("targetToken") && !listReply.Contains("canEditValue"), "listDevices NEVER leaks DPI targetToken or write capabilities");

            // Write/unknown method blocked
            string blockedReply = PostRpc(port, token, "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"setDpi\"}", out status);
            string blockedSnake = PostRpc(port, token, "{\"jsonrpc\":\"2.0\",\"id\":31,\"method\":\"set_dpi\"}", out status);
            Check(status == 200 && blockedSnake.Contains("-32601"), "set_dpi RPC method strictly blocked");
            Check(status == 200 && blockedReply.Contains("-32601"), "non-whitelisted/write methods rejected with -32601");

            // Live SSE stream test
            using (var sseClient = new TcpClient()) {
                sseClient.Connect(IPAddress.Loopback, port);
                sseClient.ReceiveTimeout = 4000;
                var stream = sseClient.GetStream();
                byte[] req = Encoding.ASCII.GetBytes("GET /events HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nAuthorization: Bearer " + token + "\r\n\r\n");
                stream.Write(req, 0, req.Length);
                stream.Flush();
                using (var reader = new StreamReader(stream, Encoding.UTF8)) {
                    string statusLine = reader.ReadLine();
                    Check(statusLine != null && statusLine.Contains("200"), "SSE returns 200 OK");
                    string line;
                    bool gotInitial = false;
                    while ((line = reader.ReadLine()) != null) {
                        if (line.StartsWith("data: ", StringComparison.Ordinal) && line.Contains("\"percent\":52")) { gotInitial = true; break; }
                    }
                    Check(gotInitial, "SSE immediately pushes initial snapshot");

                    // Push updated device reading
                    owner.WirelessDevices[0].Percent = 47;
                    owner.ConfigurationChanged(false);
                    bool gotUpdate = false;
                    while ((line = reader.ReadLine()) != null) {
                        if (line.StartsWith("data: ", StringComparison.Ordinal) && line.Contains("\"percent\":47")) { gotUpdate = true; break; }
                    }
                    Check(gotUpdate, "SSE pushes live snapshot update on battery change");
                    // While SSE subscriber stays open on its dedicated thread, RPC calls still succeed without slot starvation.
                    string concurrentPing = PostRpc(port, token, "{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"ping\"}", out status);
                    Check(status == 200 && concurrentPing.Contains("\"ok\":true"), "RPC succeeds while SSE subscriber is active");
                }
            }

            // Buffered multi-chunk header + body delivery succeeds cleanly.
            using (var chunkClient = new TcpClient()) {
                chunkClient.Connect(IPAddress.Loopback, port);
                chunkClient.ReceiveTimeout = 4000;
                using (var ns = chunkClient.GetStream()) {
                    string bodyStr = "{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"ping\"}";
                    string headStr = "POST /rpc HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nAuthorization: Bearer " + token + "\r\nContent-Length: " + bodyStr.Length + "\r\nConnection: close\r\n\r\n";
                    byte[] hBytes = Encoding.ASCII.GetBytes(headStr);
                    ns.Write(hBytes, 0, 15); ns.Flush(); Thread.Sleep(20);
                    ns.Write(hBytes, 15, hBytes.Length - 15); ns.Flush(); Thread.Sleep(20);
                    byte[] bBytes = Encoding.UTF8.GetBytes(bodyStr);
                    ns.Write(bBytes, 0, bBytes.Length); ns.Flush();
                    using (var rdr = new StreamReader(ns, Encoding.UTF8)) {
                        string resp = rdr.ReadToEnd();
                        Check(resp.Contains("200 OK") && resp.Contains("\"ok\":true"), "buffered HTTP reader reassembles split headers and body");
                    }
                }
            }

            // Disable -> stops server and revokes session file
            next = DeviceSettings.Current;
            next.LocalApi.Enabled = false;
            owner.SavePreferences(next);
            owner.ConfigurationChanged(false);
            Check(!owner.LocalApiRunning, "disabling stops API server");
            Check(!File.Exists(sessionPath), "disabling deletes api-session.json");
            owner.ExitThread();
        }
    }

    static void SseFramingAtomicSessionAndDisposeRegressions() {
        // 1. FormatSseFrame strips CR/LF from event name and payload to prevent SSE frame injection.
        string frame = LocalApiServer.FormatSseFrame("micro_event\r\nevent: forged", "{\"k\":\"v\"}\r\ndata: forged");
        string[] lines = frame.Split('\n');
        Check(lines.Length == 4 && lines[0].StartsWith("event: ", StringComparison.Ordinal) && lines[1].StartsWith("data: ", StringComparison.Ordinal) && lines[2] == "" && lines[3] == "",
            "FormatSseFrame enforces strict single event+data line framing");
        Check(lines[0].IndexOf('\r') < 0 && lines[1].IndexOf('\r') < 0,
            "FormatSseFrame strips carriage returns from event and data lines");

        // 2. WriteProtectedSessionFile atomically replaces existing session file, preserves restricted ACL, and leaves no .tmp files.
        string dir = Path.Combine(output, "session-atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string sessionFile = Path.Combine(dir, "api-session.json");
        LocalApiServer.WriteProtectedSessionFile(sessionFile, 54321, "token-alpha");
        LocalApiServer.WriteProtectedSessionFile(sessionFile, 54322, "token-beta");
        string text = File.ReadAllText(sessionFile, Encoding.UTF8);
        Check(text.Contains("\"port\":54322") && text.Contains("\"token\":\"token-beta\"") && !text.Contains("token-alpha"),
            "atomic session rewrite replaces previous token and port cleanly");
        Check(Directory.GetFiles(dir, "*.tmp").Length == 0,
            "atomic session rewrite leaves zero staging .tmp files");
        var acl = File.GetAccessControl(sessionFile);
        Check(acl.AreAccessRulesProtected,
            "atomic session rewrite preserves non-inherited current-user ACL");

        // 3. Stopping/Disposing server while an SSE subscriber is connected unwinds cleanly.
        string liveSession = Path.Combine(dir, "live-session.json");
        using (var srv = new LocalApiServer(liveSession)) {
            srv.UpdateSnapshot("{\"schema\":1,\"devices\":[]}", "[]", "{}");
            srv.Start(0);
            int port = srv.Port;
            string rawSession = File.ReadAllText(liveSession, Encoding.UTF8);
            string marker = "\"token\":\"";
            int ts = rawSession.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
            int te = rawSession.IndexOf('"', ts);
            string tok = rawSession.Substring(ts, te - ts);
            using (var sseClient = new TcpClient()) {
                sseClient.Connect(IPAddress.Loopback, port);
                sseClient.ReceiveTimeout = 2000;
                using (var ns = sseClient.GetStream()) {
                    byte[] req = Encoding.ASCII.GetBytes("GET /events HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nAuthorization: Bearer " + tok + "\r\n\r\n");
                    ns.Write(req, 0, req.Length);
                    ns.Flush();
                    using (var rdr = new StreamReader(ns, Encoding.UTF8)) {
                        string statusLine = rdr.ReadLine();
                        Check(statusLine != null && statusLine.Contains("200 OK"), "live SSE connected before server Stop");
                        srv.Stop();
                        Check(!srv.IsRunning && !File.Exists(liveSession), "server Stop closes active SSE cleanly and deletes session file");
                    }
                }
            }

            // 4. Rapid Stop -> Start restart binds fresh listener cleanly without stale accept-thread interference.
            for (int round = 0; round < 4; round++) {
                srv.Start(0);
                Check(srv.IsRunning && srv.Port > 0 && File.Exists(liveSession), "rapid restart round " + round + " starts cleanly");
                srv.Stop();
                Check(!srv.IsRunning && !File.Exists(liveSession), "rapid restart round " + round + " stops cleanly");
            }
        }

        // 5. FormatJsonRpcId truncates long string IDs without splitting UTF-16 surrogate pairs.
        var idMap = new System.Collections.Generic.Dictionary<string, object>();
        idMap["id"] = new string('a', 63) + "\uD83D\uDE80tail";
        string formattedId = LocalApiServer.FormatJsonRpcId(idMap);
        Check(formattedId == "\"" + new string('a', 63) + "\"",
            "FormatJsonRpcId avoids splitting UTF-16 surrogate pair at 64-char truncation boundary");
        Check(LocalApiServer.FormatJsonRpcId(null) == "null",
            "FormatJsonRpcId handles null object dictionary safely");

        // 6. WriteProtectedSessionFile rejects blank path explicitly.
        bool blankRejected = false;
        try { LocalApiServer.WriteProtectedSessionFile("   ", 54321, "tok"); }
        catch (ArgumentException) { blankRejected = true; }
        Check(blankRejected, "WriteProtectedSessionFile rejects whitespace path cleanly");

        // 7. Unpaired UTF-16 surrogates are sanitized in EscapeJson, FormatJsonRpcId, FormatSseFrame, and live HTTP JSON-RPC responses.
        string loneHigh = "bad\uD83Dmid";
        string loneLow = "bad\uDC00end";
        string validPair = "ok\uD83D\uDE00pair";
        string escHigh = LocalApiServer.EscapeJson(loneHigh);
        string escLow = LocalApiServer.EscapeJson(loneLow);
        string escPair = LocalApiServer.EscapeJson(validPair);
        Check(escHigh == "bad\uFFFDmid" && escLow == "bad\uFFFDend" && escPair == validPair, "EscapeJson replaces lone surrogates with U+FFFD while preserving valid surrogate pairs");
        string sseHigh = LocalApiServer.FormatSseFrame("snap\uD83D", "{\"name\":\"a\uDC00b\"}");
        Check(sseHigh.Contains("event: snap\uFFFD\n") && sseHigh.Contains("data: {\"name\":\"a\uFFFDb\"}\n\n"), "FormatSseFrame replaces lone surrogates with U+FFFD");
        var rpcObj = new Dictionary<string, object>();
        rpcObj["id"] = loneHigh;
        Check(LocalApiServer.FormatJsonRpcId(rpcObj) == "\"bad\uFFFDmid\"", "FormatJsonRpcId sanitizes lone surrogates inside string id");

        string rpcSession = Path.Combine(output, "surrogate-rpc-session.json");
        using (var srv = new LocalApiServer(rpcSession)) {
            srv.Start(0);
            string sessionText = File.ReadAllText(rpcSession);
            var mTok = System.Text.RegularExpressions.Regex.Match(sessionText, "\"token\"\\s*:\\s*\"([^\"]+)\"");
            Check(mTok.Success, "surrogate RPC server wrote session token");
            string token = mTok.Groups[1].Value;
            srv.UpdateSnapshot("{\"schema\":1,\"deviceCount\":1,\"devices\":[{\"name\":\"Mouse\uD83DTest\"}]}", "[{\"name\":\"Mouse\uD83DTest\"}]");
            int rpcStatus;
            string resp = PostRpc(srv.Port, token, "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"getSnapshot\"}", out rpcStatus);
            Check(rpcStatus == 200 && resp.Contains("\"id\":7") && resp.Contains("Mouse"), "getSnapshot returns HTTP 200 instead of dropping socket when snapshot contains an unpaired surrogate");
            int badIdStatus;
            string badIdResp = PostRpc(srv.Port, token, "{\"jsonrpc\":\"2.0\",\"id\":\"req-\\uD83D-test\",\"method\":\"ping\"}", out badIdStatus);
            Check(badIdStatus == 200 && (badIdResp.Contains("\"ok\":true") || badIdResp.Contains("-32700")), "JSON-RPC with unpaired surrogate id returns a valid HTTP 200 response without dropping the socket");

            // 8. Reject invalid HTTP versions, control chars in target, and duplicate Authorization headers.
            int badVerStatus;
            SendRawHttp(srv.Port, "POST /rpc GARBAGE/9.9\r\nHost: 127.0.0.1:" + srv.Port + "\r\nAuthorization: Bearer " + token + "\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}", out badVerStatus);
            Check(badVerStatus == 400, "invalid HTTP version in request line is rejected with 400");

            int dupAuthStatus;
            SendRawHttp(srv.Port, "POST /rpc HTTP/1.1\r\nHost: 127.0.0.1:" + srv.Port + "\r\nAuthorization: Bearer wrong\r\nAuthorization: Bearer " + token + "\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}", out dupAuthStatus);
            Check(dupAuthStatus == 400, "duplicate Authorization header is rejected with 400");

            // 9. Oversized numeric JSON-RPC id falls back to null cleanly (bounded like string id).
            var bigNumId = (Dictionary<string, object>)PackJson.Parse(Encoding.UTF8.GetBytes("{\"id\":" + new string('9', 100) + "}"));
            Check(LocalApiServer.FormatJsonRpcId(bigNumId) == "null", "FormatJsonRpcId bounds numeric id length to 64 chars");

            srv.Stop();
        }

        // 10. Red Line 2: WriteProtectedSessionFile succeeds when an ancestor directory is an NTFS junction,
        // while still rejecting a directory target leaf.
        string jReal = Path.Combine(dir, "j-real");
        string jLink = Path.Combine(dir, "j-link");
        Directory.CreateDirectory(jReal);
        var mk = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + jLink + "\" \"" + jReal + "\"") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        using (var proc = System.Diagnostics.Process.Start(mk)) {
            proc.WaitForExit(5000);
            if (proc.ExitCode == 0 && Directory.Exists(jLink)) {
                try {
                    string junctionSession = Path.Combine(jLink, "api-session.json");
                    // Diagnostic only: the location is reported, never rejected (Red Line 2).
                    Check(LocalApiServer.SessionLocationState(junctionSession) == "linked", "session diagnostic reports a junction ancestor as linked");
                    Check(LocalApiServer.SessionLocationState(Path.Combine(jReal, "api-session.json")) == "plain", "session diagnostic reports a plain directory as plain");
                    string oneDriveBefore = Environment.GetEnvironmentVariable("OneDrive");
                    try {
                        Environment.SetEnvironmentVariable("OneDrive", jReal);
                        Check(LocalApiServer.SessionLocationState(Path.Combine(jReal, "api-session.json")) == "sync", "session diagnostic reports a file under OneDrive as sync");
                        Check(LocalApiServer.SessionLocationState(junctionSession) == "linked_sync", "session diagnostic reports a junction into OneDrive as linked_sync");
                        LocalApiServer.WriteProtectedSessionFile(junctionSession, 54398, "tok-sync");
                        Check(File.Exists(Path.Combine(jReal, "api-session.json")), "session file is still written through a junction into OneDrive (not rejected)");
                    } finally {
                        Environment.SetEnvironmentVariable("OneDrive", oneDriveBefore);
                    }
                    using (var jSrv = new LocalApiServer(junctionSession)) {
                        jSrv.Start(0);
                        Check(jSrv.IsRunning && File.Exists(junctionSession) && File.Exists(Path.Combine(jReal, "api-session.json")),
                            "Red Line 2: LocalApiServer starts and writes api-session.json through an NTFS junction ancestor");
                        jSrv.Stop();
                        Check(!File.Exists(junctionSession), "Red Line 2: LocalApiServer Stop deletes api-session.json cleanly through junction ancestor");
                    }
                } finally {
                    try { Directory.Delete(jLink); } catch (IOException ex) { Console.Error.WriteLine("junction cleanup: " + ex.Message); }
                }
            }
        }
        bool dirTargetRejected = false;
        try { LocalApiServer.WriteProtectedSessionFile(jReal, 54321, "tok"); }
        catch (InvalidDataException) { dirTargetRejected = true; }
        Check(dirTargetRejected, "WriteProtectedSessionFile rejects directory leaf target");
    }

    static string TestSupporterToken(System.Security.Cryptography.RSACryptoServiceProvider rsa, string tier) {
        string json = "{\"v\":1,\"app\":\"myfinder-device-battery\",\"nick\":\"Tester\",\"badge\":\"star\",\"tier\":\"" + tier + "\",\"issued\":\"2026-12-10\",\"key_id\":\"primary\"}";
        byte[] payload = Encoding.UTF8.GetBytes(json);
        byte[] sig = rsa.SignData(payload, System.Security.Cryptography.CryptoConfig.MapNameToOID("SHA256"));
        Func<byte[], string> b64 = delegate(byte[] data) { return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_'); };
        return SupporterBadgeVerifier.TokenPrefix + b64(payload) + "." + b64(sig);
    }

    static string JsonField(string json, string name) {
        var m = System.Text.RegularExpressions.Regex.Match(json, "\"" + name + "\":(?:\"([^\"]*)\"|(-?[0-9]+))");
        return m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;
    }

    // Paid users below founder get the same watermarked trial session as free users, then revert to their own tier.
    static void PaidUserTrialParity(LocalApiServer srv) {
        var prevPub = SupporterBadgeVerifier.PublicKeyOverride;
        var prevClock = SupporterTrialManager.UtcNowProvider;
        DateTime now = new DateTime(2026, 12, 25, 4, 0, 0, DateTimeKind.Utc);
        try {
            using (var rsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048)) {
                rsa.PersistKeyInCsp = false;
                SupporterBadgeVerifier.PublicKeyOverride = rsa.ToXmlString(false);
                foreach (string tier in new[] { "supporter", "coffee", "founder" }) {
                    now = new DateTime(2026, 12, 25, 4, 0, 0, DateTimeKind.Utc);
                    SupporterTrialManager.UtcNowProvider = delegate { return now; };
                    SupporterTrialManager.TrialFilePathOverride = Path.Combine(output, "trial-paid-" + Guid.NewGuid().ToString("N") + ".dat");
                    SupporterTrialManager.ResetMemoryAnchorsForTests();
                    var pref = new AudioBindings { RememberReadings = false, SupporterToken = TestSupporterToken(rsa, tier) };
                    var badge = SupporterBadgeVerifier.ResolveActive(pref);
                    Check(badge != null && LocalApiController.ResolveSupporterTier(badge) == tier, tier + " test badge resolves");
                    int permanentRank = SupporterEntitlements.TierRank(badge);
                    string before, during, after, msg;
                    string beforeJson = LocalApiController.BuildSupporterSessionJson(srv, pref, out before);
                    Check(JsonField(beforeJson, "tier") == tier, tier + " session is permanent before a trial");
                    Check(SupporterTrialManager.TryStartTrial("gold", out msg), tier + " can start a trial: " + msg);
                    string trialJson = LocalApiController.BuildSupporterSessionJson(srv, pref, out during);
                    if (tier == "founder") {
                        Check(JsonField(trialJson, "tier") == "founder" && JsonField(trialJson, "badgeText") == "", "founder already owns every tier and never gets a trial watermark");
                    } else {
                        Check(JsonField(trialJson, "tier") == "trial" && JsonField(trialJson, "badgeText").Contains("典藏试装 · ") && Int32.Parse(JsonField(trialJson, "remainingSeconds")) > 0,
                            tier + " user gets a watermarked trial session with a countdown");
                        Check(JsonField(trialJson, "memberNo") == JsonField(beforeJson, "memberNo"), tier + " trial session keeps the member badge number");
                        long exp = Int64.Parse(JsonField(trialJson, "expiresAtUnix"));
                        int pid = Int32.Parse(JsonField(trialJson, "pid"));
                        string ticket = JsonField(trialJson, "ticket");
                        Check(srv.VerifyMemorySupporterTicket("trial", exp, pid, ticket) && !srv.VerifyMemorySupporterTicket("founder", exp, pid, ticket),
                            tier + " trial ticket is signed for the trial tier only");
                        Check(during != before, tier + " trial start changes the pushed state key");
                    }
                    Check(VisualTactilePolicy.EffectiveRank(badge, true) == SupporterEntitlements.RankFounder, tier + " trial experiences founder effects");
                    Check(VisualTactilePolicy.EffectiveRank(badge, false) == permanentRank && VisualTactilePolicy.PermanentRank(badge) == permanentRank, tier + " trial never changes the permanent rank");
                    Check(SupporterEntitlements.CanUseR2DirectUpdate(badge) == (tier != "supporter"), tier + " direct-update entitlement ignores the trial");
                    now = now.AddSeconds(SupporterTrialManager.TrialDurationSeconds + 1);
                    string afterJson = LocalApiController.BuildSupporterSessionJson(srv, pref, out after);
                    Check(JsonField(afterJson, "tier") == tier && JsonField(afterJson, "badgeText") == "" && JsonField(afterJson, "remainingSeconds") == "0",
                        tier + " session reverts to the permanent tier after the trial expires");
                    Check(VisualTactilePolicy.EffectiveRank(badge, true) == permanentRank, tier + " effects revert after the trial expires");
                }
            }
        } finally {
            SupporterBadgeVerifier.PublicKeyOverride = prevPub;
            SupporterTrialManager.UtcNowProvider = prevClock;
        }
    }

    static void SupporterMemoryTicketAndSnapshotContract() {
        string dir = Path.Combine(output, "supporter-ticket-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string sessionFile = Path.Combine(dir, "api-session.json");

        // 1. Memory-backed HMAC ticket minting, verification, forgery defense, and wipe on Stop()
        using (var srv = new LocalApiServer(sessionFile)) {
            Check(srv.IssueMemorySupporterTicket("supporter", 1900000000, 1234) == "", "stopped server never mints supporter tickets");
            srv.Start(0);
            string freeTok = srv.IssueMemorySupporterTicket("free", 1900000000, 1234);
            string supTok = srv.IssueMemorySupporterTicket("supporter", 1900000000, 1234);
            string coffeeTok = srv.IssueMemorySupporterTicket("coffee", 1900000000, 1234);
            string founderTok = srv.IssueMemorySupporterTicket("founder", 1900000000, 1234);
            string trialTok = srv.IssueMemorySupporterTicket("trial", 1900000000, 1234);
            Check(LocalApiServer.TierRank("free") == 0 && LocalApiServer.TierRank("supporter") == 1 && LocalApiServer.TierRank("coffee") == 2 && LocalApiServer.TierRank("founder") == 3,
                "4-tier rank strictly increases: free(0) < supporter(1) < coffee(2) < founder(3)");
            Check(freeTok == "" && supTok.Length == 32 && coffeeTok.Length == 32 && founderTok.Length == 32 && trialTok.Length == 32
                && supTok != coffeeTok && coffeeTok != founderTok && supTok != trialTok,
                "active server mints distinct 128-bit memory HMAC tickets for supporter/coffee/founder/trial and empty for free");
            Check(srv.VerifyMemorySupporterTicket("supporter", 1900000000, 1234, supTok), "valid supporter ticket verifies");
            Check(srv.VerifyMemorySupporterTicket("coffee", 1900000000, 1234, coffeeTok), "valid coffee ticket verifies");
            Check(srv.VerifyMemorySupporterTicket("founder", 1900000000, 1234, founderTok), "valid founder ticket verifies");
            Check(!srv.VerifyMemorySupporterTicket("founder", 1900000000, 1234, supTok), "supporter ticket cannot escalate to founder");
            Check(!srv.VerifyMemorySupporterTicket("founder", 1900000000, 1234, coffeeTok), "coffee ticket cannot escalate to founder");
            Check(!srv.VerifyMemorySupporterTicket("coffee", 1900000000, 1234, supTok), "supporter ticket cannot escalate to coffee");
            Check(!srv.VerifyMemorySupporterTicket("supporter", 1900000001, 1234, supTok), "tampered expiry fails verification");
            Check(!srv.VerifyMemorySupporterTicket("trial", 1900000000, 1234, supTok), "cross-tier replay fails verification");
            Check(!srv.VerifyMemorySupporterTicket("supporter", 1900000000, 5678, supTok), "cross-pid replay fails verification");

            string memberNo = LocalApiController.FormatSupporterMemberNo(new SupporterBadgeInfo("Alice", "gold", "founder", "曜金", "2026-12-25", "MF-0042"));
            Check(memberNo == "NO.042", "FormatSupporterMemberNo extracts sanitized NO.xxx without leaking raw token (" + memberNo + ")");

            // api-session.json must NEVER persist supporter/trial unlock secrets on disk
            string sessionDisk = File.ReadAllText(sessionFile, Encoding.UTF8);
            Check(!sessionDisk.Contains("supporterSession") && !sessionDisk.Contains(supTok),
                "api-session.json never stores supporter unlock flags or memory tickets on disk");

            // 2. BuildSupporterSessionJson transitions cleanly between free and active 5-minute trial
            string prevTrialPath = SupporterTrialManager.TrialFilePathOverride;
            var prevTrialClock = SupporterTrialManager.UtcNowProvider;
            string trialTmpPath = Path.Combine(output, "trial-ticket-" + Guid.NewGuid().ToString("N") + ".dat");
            SupporterTrialManager.TrialFilePathOverride = trialTmpPath;
            SupporterTrialManager.UtcNowProvider = delegate { return new DateTime(2026, 12, 25, 4, 0, 0, DateTimeKind.Utc); };
            SupporterTrialManager.ResetMemoryAnchorsForTests();
            try {
                string freeKey;
                var emptyPref = new AudioBindings { RememberReadings = false };
                string freeJson = LocalApiController.BuildSupporterSessionJson(srv, emptyPref, out freeKey);
                Check(freeJson.Contains("\"tier\":\"free\"") && freeJson.Contains("\"ticket\":\"\""),
                    "free user snapshot emits tier=free with empty ticket");

                string msg;
                Check(SupporterTrialManager.TryStartTrial("gold", out msg), "start 5-minute collector trial for ticket test: " + msg);
                string trialKey;
                string trialJson = LocalApiController.BuildSupporterSessionJson(srv, emptyPref, out trialKey);
                Check(trialJson.Contains("\"tier\":\"trial\"") && !trialJson.Contains("\"ticket\":\"\"") && trialJson.Contains("典藏试装 · "),
                    "active trial emits non-empty memory ticket and 典藏试装 countdown badge");
                Check(trialKey != freeKey, "supporter state key changes between free and trial so SSE pushes immediately");
                PaidUserTrialParity(srv);
            } finally {
                SupporterTrialManager.ResetMemoryAnchorsForTests();
                SupporterTrialManager.TrialFilePathOverride = prevTrialPath;
                SupporterTrialManager.UtcNowProvider = prevTrialClock;
                try { if (File.Exists(trialTmpPath)) File.Delete(trialTmpPath); } catch (IOException) { SafeDiagnostic.Transition("local_api_tests", "trial_cleanup_io"); }
            }

            srv.Stop();
            Check(!srv.VerifyMemorySupporterTicket("supporter", 1900000000, 1234, supTok), "Stop wipes memory ticket secret immediately");
        }
    }

    static string PostAudio(int port, string token, string body, out int status, string extraHeaders = "", string host = null, string contentType = "application/json", string method = "POST", string path = "/api/v1/audio-action") {
        string request = method + " " + path + " HTTP/1.1\r\nHost: " + (host ?? "127.0.0.1:" + port) + "\r\n"
            + (contentType != null ? "Content-Type: " + contentType + "\r\n" : "")
            + "Content-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\n"
            + (token != null ? "Authorization: Bearer " + token + "\r\n" : "") + extraHeaders + "Connection: close\r\n\r\n" + body;
        string reply = null;
        int code = 0;
        Exception failure = null;
        // The endpoint dispatches to this UI thread, so the request runs elsewhere while messages are pumped.
        var worker = new Thread(delegate() {
            try { reply = SendRawHttp(port, request, out code); } catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        worker.Start();
        while (!worker.Join(5)) Application.DoEvents();
        if (failure != null) throw failure;
        status = code;
        return reply;
    }

    static void PumpUntil(Func<bool> done, string message) {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && clock.ElapsedMilliseconds < 5000) { Application.DoEvents(); Thread.Sleep(5); }
        Check(done(), message);
    }

    static AudioReading FakeReading(int volume, bool micMuted) {
        return new AudioReading {
            OperationSucceeded = true, TimestampUtc = DateTime.UtcNow, ConsoleOutputId = "out-1", VolumeEndpointId = "out-1", OutputVolumePercent = volume,
            MicrophoneAvailable = true, MicrophoneId = "mic-1", MicrophoneMuted = micMuted,
            Devices = new[] { new AudioDeviceChoice { Id = "out-1", Name = "Speakers", Flow = 0 }, new AudioDeviceChoice { Id = "mic-1", Name = "Mic", Flow = 1 } }
        };
    }

    static void AudioActionEndpointSecurityAndDispatch() {
        const string mute = "{\"action\":\"mute_toggle\"}";
        int status;
        string sessionFile = Path.Combine(output, "audio-session-" + Guid.NewGuid().ToString("N") + ".json");
        using (var srv = new LocalApiServer(sessionFile)) {
            var calls = new List<string>();
            bool accept = true;
            srv.AudioActionHandler = delegate(string action, int? volume) { lock (calls) calls.Add(action + (volume.HasValue ? ":" + volume.Value : "")); return accept; };
            srv.DeviceImagePathProvider = delegate(string id) { return id == "dev 1" ? "C:\\img\\a \"b\".png" : id == "unc" ? "\\\\server\\share\\x.png" : null; };
            srv.Start(0);
            int port = srv.Port;
            string token = (string)Field(srv, "sessionToken");

            // P1-1: audio control is disabled by default -> no audioToken on disk and POST /api/v1/audio-action returns 403
            string diskDisabled = File.ReadAllText(sessionFile, Encoding.UTF8);
            Check(!diskDisabled.Contains("\"audioToken\""), "session file omits audioToken when audio control is disabled");
            PostAudio(port, token, mute, out status);
            Check(status == 403, "read-only token returns 403 when audio control is disabled");
            PostAudio(port, new string('1', 64), mute, out status);
            Check(status == 403, "arbitrary token returns 403 when audio control is disabled");

            // Enable dedicated audioControlToken -> distinct from read-only sessionToken and written as audioToken
            srv.SetAudioControlEnabled(true);
            string audioToken = (string)Field(srv, "audioControlToken");
            Check(!String.IsNullOrEmpty(audioToken) && audioToken.Length == 64 && audioToken != token, "audioControlToken is distinct 256-bit random token");
            string diskEnabled = File.ReadAllText(sessionFile, Encoding.UTF8);
            Check(diskEnabled.Contains("\"audioToken\":\"" + audioToken + "\""), "session file exposes audioToken when audio control is enabled");
            PostAudio(port, token, mute, out status);
            Check(status == 403, "read-only token ALWAYS returns 403 on audio-action even when enabled");

            string reply = PostAudio(port, audioToken, mute, out status);
            Check(status == 200 && reply == "{\"ok\":true,\"action\":\"mute_toggle\"}", "valid audioToken returns 200");
            PostAudio(port, audioToken, "{\"action\":\"mic_mute_toggle\"}", out status, "", null, "application/json; charset=utf-8");
            Check(status == 200, "content type with charset is accepted");
            foreach (int volume in new[] { 0, 35, 100 }) {
                PostAudio(port, audioToken, "{\"action\":\"set_volume\",\"volume\":" + volume + "}", out status);
                Check(status == 200, "volume " + volume + " accepted");
            }
            PostAudio(port, audioToken, mute, out status, "", "[::1]:" + port);
            Check(status == 200, "IPv6 loopback Host accepted");
            Check(String.Join(",", calls.ToArray()) == "mute_toggle,mic_mute_toggle,set_volume:0,set_volume:35,set_volume:100,mute_toggle", "handler receives exactly the whitelisted actions");
            int accepted = calls.Count;

            PostAudio(port, null, mute, out status);
            Check(status == 401, "missing token returns 401");
            PostAudio(port, new string('0', audioToken.Length), mute, out status);
            Check(status == 401, "wrong token returns 401");
            PostAudio(port, audioToken.ToUpperInvariant() + "x", mute, out status);
            Check(status == 401, "malformed token returns 401");
            string[] browserHeaders = { "Origin: http://127.0.0.1:" + port + "\r\n", "Origin: null\r\n", "Referer: http://127.0.0.1:" + port + "/\r\n", "referer: \r\n" };
            foreach (string header in browserHeaders) {
                PostAudio(port, audioToken, mute, out status, header);
                Check(status == 403, "browser header returns 403: " + header.Trim());
            }
            string[] badHosts = { "evil.example", "evil.example:" + port, "localhost:" + port, "127.0.0.1", "127.0.0.1:" + (port + 1), "127.0.0.1:" + port + ".evil.example", "[::1]", "127.0.0.2:" + port };
            foreach (string host in badHosts) {
                PostAudio(port, audioToken, mute, out status, "", host);
                Check(status == 403, "Host rejected with 403: " + host);
            }
            foreach (string type in new[] { null, "text/plain", "application/x-www-form-urlencoded", "application/jsonp" }) {
                PostAudio(port, audioToken, mute, out status, "", null, type);
                Check(status == 415, "content type rejected: " + (type ?? "none"));
            }
            string[] badBodies = {
                "{\"action\":\"set_volume\",\"volume\":101}", "{\"action\":\"set_volume\",\"volume\":-1}", "{\"action\":\"set_volume\",\"volume\":50.5}", "{\"action\":\"set_volume\",\"volume\":1e1}",
                "{\"action\":\"set_volume\",\"volume\":\"50\"}", "{\"action\":\"set_volume\"}", "{\"action\":\"set_volume\",\"volume\":99999999999}", "{\"action\":\"shutdown\"}", "{\"action\":\"MUTE_TOGGLE\"}",
                "{\"action\":1}", "{}", "[]", "", "not json", "{\"action\":\"mute_toggle\",\"cmd\":\"calc.exe\"}"
            };
            foreach (string body in badBodies) {
                PostAudio(port, audioToken, body, out status);
                Check(status == 400, "body rejected with 400 (" + status + "): " + body);
            }
            string pad = "{\"action\":\"mute_toggle\"" + new string(' ', LocalApiServer.MaxAudioActionBodyBytes - 24) + "}";
            Check(Encoding.UTF8.GetByteCount(pad) == LocalApiServer.MaxAudioActionBodyBytes, "boundary body is exactly 4096 bytes");
            PostAudio(port, audioToken, pad, out status);
            Check(status == 200, "4096-byte body accepted");
            PostAudio(port, audioToken, pad + " ", out status);
            Check(status == 413, "4097-byte body returns 413");
            PostAudio(port, audioToken, new string(' ', 17000), out status);
            Check(status == 413, "body above the transport cap returns 413");
            PostAudio(port, audioToken, "", out status, "", null, "application/json", "GET");
            Check(status == 405, "GET returns 405");
            PostAudio(port, audioToken, mute, out status, "", null, "application/json", "POST", "/api/v1/audio-action?token=" + audioToken);
            Check(status == 400, "query strings are rejected");
            PostAudio(port, token, mute, out status, "", null, "application/json", "POST", "/api/v1/other");
            Check(status == 404, "unknown /api path returns 404");
            Check(calls.Count == accepted + 1, "no rejected request reached the audio handler");
            accept = false;
            PostAudio(port, audioToken, mute, out status);
            Check(status == 503, "an action the main app cannot run returns 503");

            // Disabling audio control revokes audioToken immediately
            srv.SetAudioControlEnabled(false);
            PostAudio(port, audioToken, mute, out status);
            Check(status == 403, "revoked audioToken returns 403 immediately");
            Check(!File.ReadAllText(sessionFile, Encoding.UTF8).Contains("\"audioToken\""), "disabling audio control removes audioToken from api-session.json");

            const string pathApi = "/api/v1/device-image-path";
            reply = PostAudio(port, token, "", out status, "", null, null, "GET", pathApi + "?id=dev%201");
            Check(status == 200 && reply == "{\"path\":\"C:\\\\img\\\\a \\\"b\\\".png\"}", "device image path is returned as escaped JSON");
            PostAudio(port, token, "", out status, "", null, null, "GET", pathApi + "?id=unc");
            Check(status == 404, "UNC path is refused by device-image-path endpoint");
            PostAudio(port, token, "", out status, "", null, null, "GET", pathApi + "?id=nope");
            Check(status == 404, "unknown device has no image path");
            PostAudio(port, null, "", out status, "", null, null, "GET", pathApi + "?id=dev%201");
            Check(status == 401, "image path needs the token");
            PostAudio(port, token, "", out status, "Referer: http://x/\r\n", null, null, "GET", pathApi + "?id=dev%201");
            Check(status == 403, "image path rejects browser requests");

            // P1-2: POST /api/v1/verify-ticket verifies memory HMAC tickets with same strict gates
            DateTime futureExp = DateTime.UtcNow.AddHours(1);
            long futureUnix = (long)(futureExp - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            int myPid = System.Diagnostics.Process.GetCurrentProcess().Id;
            string validTicket = srv.IssueMemorySupporterTicket("founder", futureUnix, myPid);
            string verifyValidBody = "{\"tier\":\"founder\",\"expiresAtUnix\":" + futureUnix + ",\"expiresAtUtc\":\"" + futureExp.ToString("o", System.Globalization.CultureInfo.InvariantCulture) + "\",\"pid\":" + myPid + ",\"ticket\":\"" + validTicket + "\"}";
            reply = PostAudio(port, token, verifyValidBody, out status, "", null, "application/json", "POST", LocalApiServer.VerifyTicketPath);
            Check(status == 200 && reply == "{\"valid\":true}", "verify-ticket accepts valid live memory ticket");
            string verifyTamperedBody = verifyValidBody.Replace(validTicket, new string('0', 32));
            reply = PostAudio(port, token, verifyTamperedBody, out status, "", null, "application/json", "POST", LocalApiServer.VerifyTicketPath);
            Check(status == 200 && reply == "{\"valid\":false}", "verify-ticket rejects forged ticket");
            DateTime pastExp = DateTime.UtcNow.AddMinutes(-1);
            long pastUnix = (long)(pastExp - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            string expiredTicket = srv.IssueMemorySupporterTicket("founder", pastUnix, myPid);
            string verifyExpiredBody = "{\"tier\":\"founder\",\"expiresAtUnix\":" + pastUnix + ",\"expiresAtUtc\":\"" + pastExp.ToString("o", System.Globalization.CultureInfo.InvariantCulture) + "\",\"pid\":" + myPid + ",\"ticket\":\"" + expiredTicket + "\"}";
            reply = PostAudio(port, token, verifyExpiredBody, out status, "", null, "application/json", "POST", LocalApiServer.VerifyTicketPath);
            Check(status == 200 && reply == "{\"valid\":false}", "verify-ticket rejects expired ticket");
            PostAudio(port, null, verifyValidBody, out status, "", null, "application/json", "POST", LocalApiServer.VerifyTicketPath);
            Check(status == 401, "verify-ticket requires Bearer token");
            PostAudio(port, token, verifyValidBody, out status, "Origin: http://127.0.0.1:" + port + "\r\n", null, "application/json", "POST", LocalApiServer.VerifyTicketPath);
            Check(status == 403, "verify-ticket rejects Origin header");
        }

        string dataDir = Path.Combine(output, "audio-data-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        var pref = new AudioBindings { RememberReadings = false, AllowCompanionAudioControl = true };
        pref.LocalApi.Enabled = true;
        DeviceSettings.UseTransientConfiguration(pref);
        var commands = new List<string>();
        int hostVolume = 40;
        bool hostMute = false, hostMic = false;
        Func<AudioCommand, AudioReading> runner = delegate(AudioCommand command) {
            lock (commands) {
                if (command.Operation != "read") commands.Add(command.Operation + ":" + command.Endpoint + ":" + (command.Operation == "volume" ? command.Percent.ToString() : command.Mute.ToString()));
                if (command.Operation == "volume") hostVolume = command.Percent;
                if (command.Operation == "endpoint-mute") hostMute = command.Mute;
                if (command.Operation == "mute") hostMic = command.Mute;
                return FakeReading(hostVolume, hostMic);
            }
        };
        LocalApiController.EndpointMuteReaderOverride = delegate(string endpoint) { return endpoint == "out-1" ? hostMute : (bool?)null; };
        try {
            using (var owner = new TrayContext(false,
                delegate(bool b) { return new MouseSnapshot(); }, delegate(int s) { return null; }, null, delegate { return runner(new AudioCommand { Operation = "read" }); }, false,
                delegate(string t) { return null; }, delegate(bool m) { return null; }, delegate(string e, int v) { return null; }, delegate { return false; },
                runner, null, null, null, delegate(AudioBindings s) { DeviceSettings.UseTransientConfiguration(s); }, false, null, dataDir)) {
                ((System.Windows.Forms.Timer)Field(owner, "refresh")).Stop();
                owner.SavePreferences(pref);
                Check(owner.LocalApiRunning, "controller starts with the local API enabled: " + owner.LocalApiError);
                PumpUntil(delegate { return owner.Audio != null || !owner.LocalApiRunning || StartReading(owner); }, "an audio reading is available");
                var server = (LocalApiServer)Field(Field(owner, "localApi"), "server");
                int port = server.Port;
                string token = (string)Field(server, "sessionToken");
                string audioToken = (string)Field(server, "audioControlToken");
                Check(!String.IsNullOrEmpty(audioToken) && audioToken != token, "controller minted separate audioControlToken when AllowCompanionAudioControl=true");
                Func<string> audioState = delegate { return (string)Field(server, "currentSnapshotJson"); };
                owner.NotifyLocalApiDataChanged();
                PumpUntil(delegate { return audioState().Contains("\"outputMuted\":false"); }, "snapshot reports the output mute state");
                Check(audioState().Contains("\"volumePercent\":40") && audioState().Contains("\"micMuted\":false") && !audioState().Contains("out-1") && !audioState().Contains("mic-1"), "snapshot carries audio state without endpoint ids");

                PostAudio(port, token, mute, out status);
                Check(status == 403, "controller rejects read-only token on audio-action");
                PostAudio(port, audioToken, mute, out status);
                Check(status == 200, "mute_toggle accepted by the main app: " + status);
                PumpUntil(delegate { return audioState().Contains("\"outputMuted\":true"); }, "output mute is pushed back to subscribers");
                PostAudio(port, audioToken, "{\"action\":\"mic_mute_toggle\"}", out status);
                Check(status == 200, "mic_mute_toggle accepted by the main app");
                PumpUntil(delegate { return audioState().Contains("\"micMuted\":true"); }, "mic mute is pushed back to subscribers");
                PostAudio(port, audioToken, "{\"action\":\"set_volume\",\"volume\":35}", out status);
                Check(status == 200, "set_volume accepted by the main app");
                PumpUntil(delegate { return audioState().Contains("\"volumePercent\":35"); }, "volume is pushed back to subscribers");
                PostAudio(port, audioToken, mute, out status);
                PumpUntil(delegate { return audioState().Contains("\"outputMuted\":false"); }, "a second mute_toggle unmutes");
                Check(String.Join(",", commands.ToArray()) == "endpoint-mute:out-1:True,mute:mic-1:True,volume:out-1:35,endpoint-mute:out-1:False", "actions reach the existing audio queue exactly once: " + String.Join(",", commands.ToArray()));
                owner.Audio = null;
                PostAudio(port, audioToken, mute, out status);
                Check(status == 503 && commands.Count == 4, "without an audio reading the action is refused, not guessed");

                // P1-5: single-flight mute read throttling (hung read refuses overlapping tasks until completion)
                var apiCtrl = (LocalApiController)Field(owner, "localApi");
                var readMuteMethod = typeof(LocalApiController).GetMethod("ReadEndpointMute", Private);
                using (var releaseGate = new ManualResetEventSlim(false)) {
                    int invokeCount = 0;
                    LocalApiController.MuteReadWaitMsOverride = 80;
                    LocalApiController.EndpointMuteReaderOverride = delegate(string ep) {
                        Interlocked.Increment(ref invokeCount);
                        releaseGate.Wait(2000);
                        return true;
                    };
                    try {
                        object first = readMuteMethod.Invoke(apiCtrl, new object[] { "out-1" });
                        object second = readMuteMethod.Invoke(apiCtrl, new object[] { "out-1" });
                        Check(first == null && second == null && invokeCount == 1,
                            "P1-5 single-flight throttles overlapping mute reads while first probe is still running (invocations=" + invokeCount + ")");
                        releaseGate.Set();
                        PumpUntil(delegate { return (int)Field(apiCtrl, "endpointMuteReadInFlight") == 0; }, "in-flight flag clears once probe finishes");
                        object third = readMuteMethod.Invoke(apiCtrl, new object[] { "out-1" });
                        Check(third is bool && (bool)third && invokeCount == 2, "P1-5 allows new mute read after prior in-flight probe finishes");
                    } finally {
                        releaseGate.Set();
                        LocalApiController.MuteReadWaitMsOverride = 0;
                    }
                }

                // P2-1: device-image-path magic bytes, UNC rejection, and active snapshot device ID gate
                string imgDir = Path.Combine(dataDir, "img-gate");
                Directory.CreateDirectory(imgDir);
                string pngPath = Path.Combine(imgDir, "valid.png");
                string jpgPath = Path.Combine(imgDir, "valid.jpg");
                string webpPath = Path.Combine(imgDir, "valid.webp");
                string fakePngPath = Path.Combine(imgDir, "fake.png");
                File.WriteAllBytes(pngPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 1, 0, 0 });
                File.WriteAllBytes(jpgPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46, 0x49, 0x46, 0, 1 });
                File.WriteAllBytes(webpPath, new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x20, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P', 0, 0 });
                File.WriteAllText(fakePngPath, "not actually a png file at all");
                Check(LocalApiController.IsSafeLocalImageFile(pngPath), "P2-1 accepts valid PNG magic");
                Check(LocalApiController.IsSafeLocalImageFile(jpgPath), "P2-1 accepts valid JPEG magic");
                Check(LocalApiController.IsSafeLocalImageFile(webpPath), "P2-1 accepts valid WEBP magic");
                Check(!LocalApiController.IsSafeLocalImageFile(fakePngPath), "P2-1 rejects fake PNG with invalid magic bytes");
                Check(!LocalApiController.IsSafeLocalImageFile("\\\\server\\share\\valid.png"), "P2-1 rejects UNC path");

                // Active snapshot ID gate via ResolveDeviceImagePath
                var imgPref = DeviceSettings.Current;
                imgPref.SkinPluginShowDevicePhotos = true;
                imgPref.DeviceCustomCardImages["dev-active"] = pngPath;
                imgPref.DeviceCustomCardImages["dev-not-in-snapshot"] = pngPath;
                DeviceSettings.UseTransientConfiguration(imgPref);
                owner.WirelessDevices = new[] {
                    new WirelessDevice { Id = "dev-active", Name = "Active Mouse", Kind = "mouse", Percent = 80, Fresh = true, Online = true }
                };
                owner.NotifyLocalApiDataChanged();
                var resolveImgMethod = typeof(LocalApiController).GetMethod("ResolveDeviceImagePath", Private);
                string resolvedActive = resolveImgMethod.Invoke(apiCtrl, new object[] { "dev-active" }) as string;
                string resolvedMissing = resolveImgMethod.Invoke(apiCtrl, new object[] { "dev-not-in-snapshot" }) as string;
                Check(!String.IsNullOrEmpty(resolvedActive), "P2-1 allows active snapshot device ID with valid PNG");
                Check(resolvedMissing == null, "P2-1 refuses device ID not present in current active snapshot");
            }
        } finally {
            LocalApiController.EndpointMuteReaderOverride = null;
            LocalApiController.MuteReadWaitMsOverride = 0;
        }
    }

    static bool StartReading(TrayContext owner) {
        owner.Audio = FakeReading(40, false);
        return true;
    }

    static void CompanionSettingsRoundTrip() {
        string path = Path.Combine(output, "companion-settings-" + Guid.NewGuid().ToString("N") + ".json");
        var prevPath = SkinPluginLauncher.SettingsPathOverride;
        var prevRunning = SkinPluginLauncher.RunningStateOverride;
        var prevReload = SkinPluginLauncher.ReloadActionOverride;
        var prevLaunch = SkinPluginLauncher.LaunchActionOverride;
        bool running = true;
        int reloads = 0, launches = 0;
        SkinPluginLauncher.SettingsPathOverride = delegate { return path; };
        SkinPluginLauncher.RunningStateOverride = delegate { return running; };
        SkinPluginLauncher.ReloadActionOverride = delegate { reloads++; };
        SkinPluginLauncher.LaunchActionOverride = delegate { launches++; };
        try {
            File.WriteAllText(path, "{\"Schema\":1,\"SkinName\":\"ink-crystal.json\",\"AnchorXRatio\":0.4,\"AnchorYRatio\":0.3,\"MonitorDeviceName\":\"\",\"ClickThrough\":true,\"TopMost\":false,\"OpacityPercent\":80,"
                + "\"Companions\":[{\"Id\":\"pixel-companion\",\"Enabled\":false,\"AnchorXRatio\":0.25,\"AnchorYRatio\":0.75,\"MonitorDeviceName\":\"DISPLAY2\",\"Character\":1}]}");
            string error;
            string before = SkinPluginLauncher.ReadOptionsSignature();
            Check(SkinPluginLauncher.SetCompanionEnabled("x", "pixel-companion", true, out error) && reloads == 1 && launches == 0, "enabling a form reloads the running plugin");
            string saved = File.ReadAllText(path);
            Check(saved.Contains("\"Enabled\":true") && saved.Contains("\"AnchorXRatio\":0.25") && saved.Contains("DISPLAY2") && saved.Contains("\"Character\":1") && saved.Contains("ink-crystal.json"), "enabling keeps position, monitor, character and skin");
            Check(SkinPluginLauncher.ReadOptionsSignature() != before, "the Control Center notices the switch");
            Check(SkinPluginLauncher.UpdateOptions(delegate(SkinPluginOptions o) { o.OpacityPercent = 60; }, out error) && SkinPluginLauncher.ReadOptions().EnabledCompanions.Contains("pixel-companion"), "other option writes keep the enabled forms");
            running = false;
            Check(SkinPluginLauncher.SetCompanionEnabled("x", "flip-clock-vu", true, out error) && launches == 1, "enabling a form starts a stopped plugin");
            Check(SkinPluginLauncher.SetCompanionEnabled("x", "flip-clock-vu", false, out error) && launches == 1 && !SkinPluginLauncher.ReadOptions().EnabledCompanions.Contains("flip-clock-vu"), "disabling never starts the plugin");
            Check(!SkinPluginLauncher.SetCompanionEnabled("x", "evil", true, out error) && error != null, "unknown forms are refused");
        } finally {
            SkinPluginLauncher.SettingsPathOverride = prevPath;
            SkinPluginLauncher.RunningStateOverride = prevRunning;
            SkinPluginLauncher.ReloadActionOverride = prevReload;
            SkinPluginLauncher.LaunchActionOverride = prevLaunch;
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [STAThread]
    static int Main(string[] args) {
        output = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Path.GetTempPath(), "myfinder-api-tests");
        Directory.CreateDirectory(output);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        NativeDisplay.EnableDpiAwareness();

        Run("LocalApiServer lifecycle, ACL, security gates, JSON-RPC 2.0 and live SSE", LifecycleAuthAclRpcAndSse);
        Run("LocalApiServer SSE framing, atomic session ACL rewrite, and concurrent stop", SseFramingAtomicSessionAndDisposeRegressions);
        Run("WP-08 memory-backed supporter/trial ticket and anti-forgery contract", SupporterMemoryTicketAndSnapshotContract);
        string hostTrial = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyFinderDeviceBattery", "supporter-trial.dat");
        Func<string> trialStamp = delegate { return File.Exists(hostTrial) ? File.GetLastWriteTimeUtc(hostTrial).Ticks + ":" + Convert.ToBase64String(File.ReadAllBytes(hostTrial)) : "absent"; };
        string trialBefore = trialStamp();
        Run("WP-10 audio-action endpoint security and dispatch", AudioActionEndpointSecurityAndDispatch);
        Run("WP-10 companion switches survive both settings writers", CompanionSettingsRoundTrip);
        Run("host supporter-trial.dat untouched", delegate { Check(trialStamp() == trialBefore, "host trial ledger changed during tests"); });
        Console.WriteLine(checks + " checks, " + failures + " failed groups");
        return failures == 0 ? 0 : 1;
    }
}
