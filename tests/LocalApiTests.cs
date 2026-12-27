using System;
using System.Collections.Generic;
using System.Drawing;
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

            const string toggle = "{\"action\":\"output_toggle\"}";
            PostAudio(port, token, toggle, out status);
            Check(status == 403, "output toggle needs dedicated permission");
            PostAudio(port, audioToken, toggle, out status);
            Check(status == 200, "authorized output toggle reaches handler");
            PostAudio(port, audioToken, "{\"action\":\"output_toggle\",\"volume\":1}", out status);
            Check(status == 400, "output toggle has no arguments");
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
            Check(String.Join(",", calls.ToArray()) == "output_toggle,mute_toggle,mic_mute_toggle,set_volume:0,set_volume:35,set_volume:100,mute_toggle", "handler receives exactly the whitelisted actions");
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
                var reading = FakeReading(hostVolume, hostMic);
                reading.SpeakerAvailable = reading.HeadsetAvailable = true;
                reading.SpeakerId = "out-1";
                reading.HeadsetId = "out-2";
                reading.ActiveOutput = command.Operation == "output" ? command.Target : "speaker";
                if (reading.ActiveOutput == "headset") reading.ConsoleOutputId = "out-2";
                return reading;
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
                Check(audioState().Contains("\"contractVersion\":6") && audioState().Contains("\"safeTopInsetPx\":")
                    && audioState().Contains("\"capabilities\":[\"output_toggle\"") && audioState().Contains("\"speakerAvailable\":true")
                    && audioState().Contains("\"headsetAvailable\":true") && !audioState().Contains("out-2"), "P6 exposes roles without endpoint identifiers");
                PostAudio(port, audioToken, "{\"action\":\"output_toggle\"}", out status);
                Check(status == 200, "controller accepts authorized toggle");
                PumpUntil(delegate { return audioState().Contains("\"activeOutput\":\"headset\"") && audioState().Contains("\"switchPending\":false"); }, "output switch is confirmed in snapshot");
                Check(commands.Count == 5 && commands[4].StartsWith("output:out-2:"), "one queued switch to bound headset");
                owner.Audio = null;
                PostAudio(port, audioToken, mute, out status);
                Check(status == 503 && commands.Count == 5, "without an audio reading the action is refused, not guessed");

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

    // Reads SSE lines until the predicate accepts one; returns null when the stream stays silent.
    static string ReadSseLine(StreamReader reader, Func<string, bool> accept) {
        try {
            for (string line = reader.ReadLine(); line != null; line = reader.ReadLine()) if (accept(line)) return line;
        } catch (IOException) { return null; }
        return null;
    }

    static void PermissionRevocationAndSnapshotDelivery() {
        const string mute = "{\"action\":\"mute_toggle\"}";
        int status;
        string dir = Path.Combine(output, "revoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string sessionFile = Path.Combine(dir, "api-session.json");
        using (var srv = new LocalApiServer(sessionFile)) {
            int calls = 0;
            bool revokeBeforeWrite = false;
            srv.GuardedAudioActionHandler = delegate(string action, int? volume, Func<bool> permitted) {
                if (revokeBeforeWrite) { try { srv.SetAudioControlEnabled(false); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
                if (!permitted()) return false;
                calls++;
                return true;
            };
            srv.Start(0, true);
            string audioToken = (string)Field(srv, "audioControlToken");
            long firstEpoch = srv.AudioPermissionEpoch;
            PostAudio(srv.Port, audioToken, mute, out status);
            Check(status == 200 && calls == 1, "an authorised action reaches the guarded handler");

            // The session file cannot be replaced, so writing the revocation fails.
            bool threw = false;
            using (var hold = new FileStream(sessionFile, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                try { srv.SetAudioControlEnabled(false); } catch (Exception) { threw = true; }
                Check(threw, "a failed session write is still reported");
                Check(!srv.AudioControlEnabled && Field(srv, "audioControlToken") == null, "P0-07 a failed session write never restores a revoked permission");
                PostAudio(srv.Port, audioToken, mute, out status);
                Check(status == 403 && calls == 1, "P0-07 the old token is refused although it is still on disk");
            }
            Check(srv.AudioPermissionEpoch > firstEpoch, "revoking advances the permission epoch");
            srv.SetAudioControlEnabled(false);
            Check(!File.ReadAllText(sessionFile, Encoding.UTF8).Contains("audioToken"), "the next settings pass removes the stale token from disk");

            srv.SetAudioControlEnabled(true);
            string secondToken = (string)Field(srv, "audioControlToken");
            long secondEpoch = srv.AudioPermissionEpoch;
            Check(secondToken != audioToken && secondEpoch > firstEpoch, "a new grant mints a new token and epoch");
            Check(!srv.IsAudioPermissionCurrent(firstEpoch) && srv.IsAudioPermissionCurrent(secondEpoch), "only the current epoch is accepted");
            revokeBeforeWrite = true;
            PostAudio(srv.Port, secondToken, mute, out status);
            Check(status == 403 && calls == 1, "P0-07 a permission revoked between the request and the write stops the write");

            // P1-16: a stalled subscriber loses micro events before it ever loses a full snapshot.
            string token = (string)Field(srv, "sessionToken");
            var sseType = typeof(LocalApiServer).GetNestedType("SseClient", BindingFlags.NonPublic);
            object queued = Activator.CreateInstance(sseType, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { new TcpClient(), null }, null);
            Action<string, string> call = delegate(string name, string arg) { sseType.GetMethod(name, Private).Invoke(queued, new object[] { arg }); };
            call("EnqueueSnapshot", "snap-1");
            for (int i = 0; i < 40; i++) call("Enqueue", "micro-" + i);
            call("EnqueueSnapshot", "snap-2");
            for (int i = 40; i < 80; i++) call("Enqueue", "micro-" + i);
            var drained = new List<string>();
            while (true) {
                var args = new object[] { 0, null };
                if (!(bool)sseType.GetMethod("TryTake", Private).Invoke(queued, args)) break;
                drained.Add((string)args[1]);
            }
            Check(String.Join(",", drained.ToArray()) == "snap-2,micro-76,micro-77,micro-78,micro-79", "P1-16 a micro-event burst never evicts the latest snapshot: " + String.Join(",", drained.ToArray()));

            using (var client = new TcpClient()) {
                client.Connect(IPAddress.Loopback, srv.Port);
                client.ReceiveTimeout = 4000;
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, Encoding.UTF8)) {
                    byte[] req = Encoding.ASCII.GetBytes("GET /events HTTP/1.1\r\nHost: 127.0.0.1:" + srv.Port + "\r\nAuthorization: Bearer " + token + "\r\n\r\n");
                    stream.Write(req, 0, req.Length);
                    Check(ReadSseLine(reader, delegate(string l) { return l.StartsWith("data: ", StringComparison.Ordinal); }) != null, "subscriber receives the initial snapshot");
                    long last = 0;
                    for (int i = 1; i <= 3; i++) {
                        srv.UpdateSnapshot("{\"schema\":1,\"round\":" + i + "}", "[" + i + "]");
                        string wanted = "\"round\":" + i;
                        string line = ReadSseLine(reader, delegate(string l) { return l.Contains(wanted); });
                        var match = System.Text.RegularExpressions.Regex.Match(line ?? "", "\"snapshotSeq\":(\\d+)");
                        Check(match.Success && Int64.Parse(match.Groups[1].Value) > last, "snapshotSeq increases with every pushed snapshot");
                        last = Int64.Parse(match.Groups[1].Value);
                    }
                }
            }
            Check(LocalApiServer.WithSnapshotSequence("{}", 7) == "{\"snapshotSeq\":7}" && LocalApiServer.WithSnapshotSequence("[]", 7) == "[]", "the sequence number is added without breaking other JSON");
        }
    }

    static void SnapshotThemeDpiImageAndAudioBinding() {
        string dataDir = Path.Combine(output, "contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        var pref = new AudioBindings { RememberReadings = false, Theme = "dark", ThemeStyle = "ocean", DpiControlEnabled = true, SkinPluginShowDevicePhotos = true };
        pref.LocalApi.Enabled = true;
        DeviceSettings.UseTransientConfiguration(pref);
        int reads = 0;
        var gate = new ManualResetEventSlim(true);
        LocalApiController.EndpointMuteReaderOverride = delegate(string endpoint) {
            Interlocked.Increment(ref reads);
            gate.Wait(4000);
            return endpoint == "out-1";
        };
        try {
            using (var owner = new TrayContext(false,
                delegate(bool b) { return new MouseSnapshot(); }, delegate(int s) { return null; }, null, delegate { return FakeReading(40, false); }, false,
                delegate(string t) { return null; }, delegate(bool m) { return null; }, delegate(string e, int v) { return null; }, delegate { return false; },
                delegate(AudioCommand c) { return FakeReading(40, false); }, null, null, null, delegate(AudioBindings s) { DeviceSettings.UseTransientConfiguration(s); }, false, null, dataDir)) {
                ((System.Windows.Forms.Timer)Field(owner, "refresh")).Stop();
                owner.SavePreferences(pref);
                var controller = Field(owner, "localApi");
                var server = (LocalApiServer)Field(controller, "server");
                Func<string> snapshot = delegate { return (string)Field(server, "currentSnapshotJson"); };
                string originalLanguage = Localization.CurrentLanguage;
                try {
                    foreach (string language in new[] { "en-US", "zh-CN" }) {
                        Localization.SetLanguage(language);
                        owner.NotifyLocalApiDataChanged();
                        Check(snapshot().Contains("\"language\":\"" + language + "\""), "snapshot follows host language " + language);
                    }
                } finally { Localization.SetLanguage(originalLanguage); }
                foreach (string theme in new[] { "dark", "light" }) {
                    pref = DeviceSettings.Current;
                    pref.Theme = theme;
                    owner.SavePreferences(pref);
                    owner.NotifyLocalApiDataChanged();
                    Check(snapshot().Contains("\"themeMode\":\"" + theme + "\",\"resolvedTheme\":\"" + (Style.Dark ? "dark" : "light") + "\",\"themeStyle\":\"nordic\"")
                        && Style.Dark == (theme == "dark"), "the snapshot carries the host's resolved theme for " + theme);
                }
                pref = DeviceSettings.Current;
                pref.Theme = "auto";
                owner.SavePreferences(pref);
                owner.NotifyLocalApiDataChanged();
                Check(snapshot().Contains("\"themeMode\":\"auto\",\"resolvedTheme\":\"" + (Style.Dark ? "dark" : "light") + "\""), "auto is published with the value the host resolved");
                Check(snapshot().Contains("\"highContrast\":") && snapshot().Contains("\"reducedMotion\":")
                    && snapshot().Contains("\"audioControlAuthorized\":false,\"audioAuthEpoch\":" + server.AudioPermissionEpoch), "accessibility and audio permission state are published");

                // P1-20: only a fresh DPI reading is "current".
                Func<DateTime, string, WirelessDevice> mouse = delegate(DateTime checkedAt, string error) {
                    return new WirelessDevice { Id = "dpi-mouse", Name = "Mouse", Kind = "mouse", Percent = 80, Fresh = true, Online = true, ConnectionState = "connected",
                        Dpi = new WirelessDpi { Supported = true, Current = 1600, TargetToken = new string('f', 64), CheckedAtUtc = checkedAt.ToString("o"), Error = error } };
                };
                owner.WirelessDevices = new[] { mouse(DateTime.UtcNow, null) };
                owner.NotifyLocalApiDataChanged();
                Check(snapshot().Contains("\"dpi\":{\"current\":1600}"), "a fresh DPI reading is published");
                owner.WirelessDevices = new[] { mouse(DateTime.UtcNow.AddMinutes(-10), null) };
                owner.NotifyLocalApiDataChanged();
                Check(!snapshot().Contains("\"dpi\":"), "P1-20 a stale DPI reading is left out");
                owner.WirelessDevices = new[] { mouse(DateTime.UtcNow, "read failed") };
                owner.NotifyLocalApiDataChanged();
                Check(!snapshot().Contains("\"dpi\":"), "P1-20 a failed DPI reading is left out");

                // P1-19: replacing the picture behind the same path changes the revision, and no path is published.
                string image = Path.Combine(dataDir, "card.png");
                File.WriteAllBytes(image, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 1, 0, 0 });
                pref = DeviceSettings.Current;
                pref.DeviceCustomCardImages["dpi-mouse"] = image;
                DeviceSettings.UseTransientConfiguration(pref);
                Func<string> revision = delegate {
                    owner.NotifyLocalApiDataChanged();
                    return System.Text.RegularExpressions.Regex.Match(snapshot(), "\"id\":\"dpi-mouse\".*?\"imageRevision\":(\\d+)").Groups[1].Value;
                };
                string before = revision();
                File.SetLastWriteTimeUtc(image, DateTime.UtcNow.AddMinutes(-3));
                string after = revision();
                Check(before.Length > 1 && after.Length > 1 && before != after && !snapshot().Contains("card.png"), "P1-19 imageRevision follows the picture without exposing its path (" + before + " -> " + after + ")");
                pref.SkinPluginShowDevicePhotos = false;
                DeviceSettings.UseTransientConfiguration(pref);
                Check(revision() == "0", "P1-19 no revision is published while photos are not shared");

                // P1-15: the cached mute state belongs to one endpoint, and a reading that arrives while the probe is busy is read afterwards.
                owner.Audio = FakeReading(40, false);
                owner.NotifyLocalApiDataChanged();
                PumpUntil(delegate { return snapshot().Contains("\"outputMuted\":true"); }, "mute of the first endpoint is read");
                PumpUntil(delegate { return (int)Field(controller, "endpointMuteReadInFlight") == 0; }, "probe is idle");
                gate.Reset();
                owner.Audio = FakeReading(41, false);
                owner.NotifyLocalApiDataChanged();
                PumpUntil(delegate { return (int)Field(controller, "endpointMuteReadInFlight") == 1; }, "a probe is in flight");
                int readsBefore = reads;
                var other = FakeReading(42, false);
                other.ConsoleOutputId = "out-2";
                owner.Audio = other;
                owner.NotifyLocalApiDataChanged();
                Check(snapshot().Contains("\"outputMuted\":null") && snapshot().Contains("\"volumePercent\":42"), "P1-15 the previous endpoint's mute state is not combined with the new endpoint's volume");
                PumpUntil(delegate { return (int)Field(controller, "muteFollowUpWanted") == 1; }, "the busy probe is followed up");
                gate.Set();
                PumpUntil(delegate { return snapshot().Contains("\"outputMuted\":false"); }, "P1-15 the follow-up read reports the new endpoint");
                Check(reads == readsBefore + 1, "P1-15 exactly one follow-up read runs");

                // Receipts: a reading taken before the request does not complete it.
                Action<string, int?, bool?> begin = delegate(string action, int? volume, bool? muted) {
                    typeof(LocalApiController).GetMethod("BeginAudioOperation", Private).Invoke(controller, new object[] { action, volume, muted });
                };
                begin("set_volume", 55, null);
                long revisionBefore = (long)Field(controller, "audioRevision");
                var stale = FakeReading(42, false);
                stale.TimestampUtc = DateTime.UtcNow.AddSeconds(-5);
                owner.Audio = stale;
                owner.NotifyLocalApiDataChanged();
                Check((long)Field(controller, "audioRevision") == revisionBefore, "P1-15 an older reading is not a receipt");
                owner.Audio = FakeReading(55, false);
                owner.NotifyLocalApiDataChanged();
                Check((long)Field(controller, "audioRevision") > revisionBefore && Field(controller, "pendingOperation") == null, "P1-15 the confirming reading completes the action");
            }
        } finally {
            gate.Set();
            LocalApiController.EndpointMuteReaderOverride = null;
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
    static void SkinPluginHostIdentityAndAliases() {
        string dir = Path.Combine(output, "skin-host");
        string built = Path.Combine(dir, "app"), user = Path.Combine(dir, "data");
        Directory.CreateDirectory(Path.Combine(built, "skins"));
        Directory.CreateDirectory(Path.Combine(user, "skins"));
        string savedRoot = Environment.GetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR");
        var savedExe = SkinPluginLauncher.ExecutableOverride;
        var savedRunning = SkinPluginLauncher.RunningStateOverride;
        var savedLaunch = SkinPluginLauncher.LaunchActionOverride;
        var savedExit = SkinPluginLauncher.ExitActionOverride;
        var savedLast = SkinPluginLauncher.LastLaunchUtc;
        bool savedAuto = DeviceSettings.Current.SkinPluginAutoStart;
        try {
            Environment.SetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR", user);
            int launches = 0;
            string launched = null;
            SkinPluginLauncher.ExecutableOverride = delegate { return Path.Combine(built, "MyFinderSkinWidget.exe"); };
            SkinPluginLauncher.RunningStateOverride = delegate { return false; };
            SkinPluginLauncher.LaunchActionOverride = delegate(string exe, string skin) { launches++; launched = skin; };
            SkinPluginLauncher.ExitActionOverride = delegate { };
            SkinPluginLauncher.LastLaunchUtc = null;
            int self = System.Diagnostics.Process.GetCurrentProcess().Id;
            Action<string, string> receipt = delegate(string reason, string host) {
                File.WriteAllText(SkinPluginLauncher.ExitStatePath, "{\"reason\":\"" + reason + "\",\"pid\":77,\"utc\":\"" + DateTime.UtcNow.ToString("o") + "\"" + host + "}");
            };
            receipt("host_exit", "");
            Check(SkinPluginLauncher.ReadExitReason() == "host_exit", "an untagged host_exit from an older plugin still counts");
            receipt("host_exit", ",\"hostPid\":" + self);
            Check(SkinPluginLauncher.ReadExitReason() == "host_exit", "a host_exit that names this main app counts");
            receipt("host_exit", ",\"hostPid\":" + (self + 1));
            bool otherHost;
            Check(SkinPluginLauncher.ReadExitReason(out otherHost) == null && otherHost, "a host_exit that names the previous main app does not");
            receipt("user_exit", ",\"hostPid\":" + (self + 1));
            Check(SkinPluginLauncher.ReadExitReason(out otherHost) == "user_exit" && !otherHost, "closing the plugin by hand is always respected");

            // Quick restart: the old plugin was still closing when autostart looked, then it leaves the old app's receipt behind.
            receipt("host_exit", ",\"hostPid\":" + (self + 1));
            SkinPluginLauncher.Watchdog.ManualReset();
            SkinPluginLauncher.Watchdog.Stop("host_exit");
            SkinPluginLauncher.Watchdog.NoteLaunch(DateTime.UtcNow.AddMinutes(-5), 0);
            DeviceSettings.Current.SkinPluginAutoStart = true;
            DateTime clock = DateTime.UtcNow;
            SkinPluginLauncher.PollWatchdog(clock);
            SkinPluginLauncher.PollWatchdog(clock.AddSeconds(4));
            Check(launches == 1, "the plugin comes back once after a quick restart of the main app (" + launches + ")");
            SkinPluginLauncher.SendExit();
            Check(SkinPluginLauncher.ReadExitReason() == "host_exit", "a close this main app asked for counts whatever the receipt names");

            var fresh = new SkinPluginWatchdog();
            fresh.Observe(clock, false, null);
            Check(!fresh.Observe(clock.AddSeconds(60), false, null), "a watchdog nobody armed never launches");
            fresh.ArmAfterHostRestart();
            fresh.Observe(clock, false, null);
            Check(fresh.Observe(clock.AddSeconds(4), false, null), "one armed for a host restart does");
            fresh.Stop("user_exit");
            fresh.ArmAfterHostRestart();
            Check(!fresh.Observe(clock.AddSeconds(60), false, null), "a deliberate stop outranks it");

            // Merged skins.
            SkinPluginLauncher.LastLaunchUtc = null;
            string settings = SkinPluginLauncher.PluginSettingsPath;
            File.WriteAllText(settings, "{\"Schema\":1,\"SkinName\":\"ice-neumorph.json\",\"ThemeOverride\":\"light\"}");
            Check(SkinPluginLauncher.ReadSelectedSkinName() == "ink-crystal.json", "a saved ice-neumorph selection shows as ink-crystal");
            string error;
            Check(SkinPluginLauncher.LaunchOrSwitchSkin(null, "daylight-glass.json", out error) && launched == "pro-telemetry-dock.json", "launching daylight-glass opens pro-telemetry-dock");
            Check(File.ReadAllText(settings).Contains("\"ThemeOverride\":\"light\""), "saving host options keeps the plugin's own theme choice");
            File.WriteAllText(Path.Combine(user, "skins", "daylight-glass.json"), "{}");
            Check(SkinPluginLauncher.LaunchOrSwitchSkin(null, "daylight-glass.json", out error) && launched == "daylight-glass.json", "a user's own daylight-glass file wins");
        } finally {
            DeviceSettings.Current.SkinPluginAutoStart = savedAuto;
            SkinPluginLauncher.Watchdog.Stop("host_exit");
            SkinPluginLauncher.ExecutableOverride = savedExe;
            SkinPluginLauncher.RunningStateOverride = savedRunning;
            SkinPluginLauncher.LaunchActionOverride = savedLaunch;
            SkinPluginLauncher.ExitActionOverride = savedExit;
            SkinPluginLauncher.LastLaunchUtc = savedLast;
            Environment.SetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR", savedRoot);
        }
    }

    static string FindRepoSkins() {
        foreach (string start in new[] { Environment.CurrentDirectory, AppDomain.CurrentDomain.BaseDirectory }) {
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent) {
                string skins = Path.Combine(dir.FullName, "plugins", "transparent-skin-widget", "skins");
                if (Directory.Exists(skins)) return skins;
            }
        }
        throw new Exception("repo skins directory not found");
    }

    static double Difference(Bitmap a, Bitmap b) {
        double sum = 0;
        int n = 0;
        for (int y = 0; y < a.Height; y += 3) for (int x = 0; x < a.Width; x += 3) {
            Color p = a.GetPixel(x, y), q = b.GetPixel(x, y);
            sum += Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B);
            n++;
        }
        return sum / n;
    }

    static Color CenterOf(string json, bool dark) {
        string path = Path.Combine(output, "preview-probe.json");
        File.WriteAllText(path, json);
        using (var shot = SkinJsonLivePreviewRenderer.RenderSkinOnWallpaper(path, 300, 200, "dark", null, null, 100, dark)) return shot.GetPixel(150, 100);
    }

    static void SkinPreviewTokensToneAndScale() {
        string skins = FindRepoSkins();
        var devices = new List<SkinJsonLivePreviewRenderer.PreviewDeviceData> {
            new SkinJsonLivePreviewRenderer.PreviewDeviceData { Id = "m", Name = "Mouse", Kind = "mouse", Transport = "2.4G", Percent = 82, Online = true },
            new SkinJsonLivePreviewRenderer.PreviewDeviceData { Id = "b", Name = "Buds", Kind = "earbuds", Transport = "BLE", Percent = 40, Online = true, BudsLeft = 90, BudsRight = 40, BudsCase = 60 }
        };
        int seen = 0;
        foreach (string path in Directory.GetFiles(skins, "*.json")) {
            string name = Path.GetFileName(path);
            if (name == "skin.schema.json") continue;
            using (var day = SkinJsonLivePreviewRenderer.RenderSkinOnWallpaper(path, 320, 220, "auto", devices, name, 100, false))
            using (var night = SkinJsonLivePreviewRenderer.RenderSkinOnWallpaper(path, 320, 220, "auto", devices, name, 100, true)) {
                Check(day.Width == 320 && Difference(day, night) > 60, name + " previews differ between Day and Night");
            }
            seen++;
        }
        Check(seen == 24, "all 24 built-in skins were previewed (" + seen + ")");

        const string Head = "{\"schema\":1,\"schemaVersion\":\"";
        const string Tail = "\"canvas\":{\"background\":\"$surface\",\"cornerRadius\":0},\"layout\":{\"mode\":\"vertical\",\"itemWidth\":200,\"itemHeight\":60},\"elements\":[],\"deviceTemplate\":[{\"type\":\"rect\",\"x\":0,\"y\":0,\"width\":1,\"height\":1}]}";
        const string Tokens = "\"tokens\":{\"surface\":\"#FF0000FF\"},\"lightTokens\":{\"surface\":\"#00FF00FF\"},";
        Color v12 = CenterOf(Head + "1.2\"," + Tokens + Tail, false), light = CenterOf(Head + "1.3\"," + Tokens + Tail, false), dark = CenterOf(Head + "1.3\"," + Tokens + Tail, true);
        Check(v12.R > 200 && v12.G < 60, "a v1.2 preview resolves $tokens and ignores the v1.3 blocks (" + v12 + ")");
        Check(light.G > 200 && light.R < 60 && dark.R > 200 && dark.G < 60, "a v1.3 preview overlays the block of its tone (" + light + ", " + dark + ")");

        // On a large target a compact skin stops growing at 1.65 logical pixels per unit, so it must follow the monitor scale.
        Func<float, int> cardWidth = delegate(float scale) {
            string path = Path.Combine(output, "preview-probe.json");
            using (var shot = SkinJsonLivePreviewRenderer.RenderSkinOnWallpaper(path, 1300, 1700, "dark", null, null, 100, true, scale)) {
                int width = 0;
                for (int x = 0; x < shot.Width; x++) { Color c = shot.GetPixel(x, 850); if (c.R > 200 && c.G < 60) width++; }
                return width;
            }
        };
        int one = cardWidth(1f), two = cardWidth(2f);
        Check(one > 100 && Math.Abs(two - 2 * one) <= 6, "a preview doubles in pixels at 200% DPI (" + one + " -> " + two + ")");

        string skin = Path.Combine(skins, "ink-crystal.json");
        SkinJsonLivePreviewRenderer.ClearCache();
        using (var target = new Bitmap(200, 140))
        using (var g = Graphics.FromImage(target)) {
            var rect = new RectangleF(0, 0, 180, 120);
            foreach (bool? tone in new bool?[] { true, false, true, null }) Check(SkinJsonLivePreviewRenderer.DrawCachedPreview(g, rect, skin, "auto", devices, "ink-crystal.json", 8f, tone), "cached preview draws, tone " + tone);
            Check(SkinJsonLivePreviewRenderer.CachedEntryCount == 2, "Day and Night are cached side by side, and no choice means the app's own tone");
            SkinJsonLivePreviewRenderer.DrawCachedPreview(g, rect, skin, "auto", devices, "ink-crystal.json", 8f);
            Check(SkinJsonLivePreviewRenderer.CachedEntryCount == 2, "the older overload shares the same cache");
        }
        SkinJsonLivePreviewRenderer.ClearCache();

        var entry = new SkinPluginEntry { FileName = "ink-crystal.json", FullPath = skin, DisplayName = "Ink", Description = "" };
        using (var dialog = new SkinLivePreviewDialog(ThemePalette.Current(false), false, entry, devices, null)) {
            dialog.Opacity = 0;
            dialog.Show();
            Application.DoEvents();
            var light1 = dialog.Controls.Find("SkinPreviewToneBtn_light", true);
            var dark1 = dialog.Controls.Find("SkinPreviewToneBtn_dark", true);
            var stage = dialog.Controls.Find("SkinLivePreviewStage", true);
            Check(light1.Length == 1 && dark1.Length == 1 && stage.Length == 1, "the preview dialog has a Day/Night toggle");
            Point day = dialog.PointToClient(light1[0].PointToScreen(Point.Empty)), top = dialog.PointToClient(stage[0].PointToScreen(Point.Empty));
            Check(day.X < dialog.ClientSize.Width / 4 && day.Y < top.Y, "the toggle sits at the top left, above the preview");
            var click = typeof(Control).GetMethod("OnClick", Private);
            using (var before = new Bitmap((Bitmap)Field(dialog, "previewBitmap"))) {
                click.Invoke(dark1[0], new object[] { EventArgs.Empty });
                using (var after = new Bitmap((Bitmap)Field(dialog, "previewBitmap"))) Check(Difference(before, after) > 60, "switching to Night redraws the preview in the night palette");
                click.Invoke(light1[0], new object[] { EventArgs.Empty });
                using (var back = new Bitmap((Bitmap)Field(dialog, "previewBitmap"))) Check(Difference(before, back) == 0, "and switching back restores it exactly");
            }
        }
    }

    static void SkinImporterSchemaV13() {
        const string Body = "\"id\":\"probe\",\"name\":\"Probe\",\"lightTokens\":{\"surface\":\"#FFFFFFFF\"},\"canvas\":{\"background\":\"$surface\"RING},\"layout\":{\"mode\":\"vertical\"},\"deviceTemplate\":[{\"type\":\"KIND\",\"x\":0,\"y\":0,\"width\":10,\"height\":10,\"color\":\"$track\"SHADE}]}";
        Func<string, string, string, string, bool> valid = delegate(string version, string kind, string ring, string shade) {
            string file, name, error;
            return SkinClipboardImporter.ValidateDeclarativeSkinJson("{\"schema\":1,\"schemaVersion\":\"" + version + "\"," + Body.Replace("KIND", kind).Replace("RING", ring).Replace("SHADE", shade), out file, out name, out error);
        };
        const string Ring = ",\"borderGradient\":{\"stops\":[{\"at\":0,\"color\":\"#FFFFFF80\"},{\"at\":100,\"color\":\"$border\"}]}";
        Check(valid("1.3", "haze", Ring, ",\"innerShadow\":{\"color\":\"#00000080\"}"), "v1.3 additions import");
        Check(!valid("1.2", "haze", "", "") && valid("1.2", "rect", "", ""), "haze needs v1.3; a v1.2 skin imports as before");
        Check(!valid("1.3", "rect", ",\"borderGradient\":{\"stops\":[]}", ""), "an empty border gradient is refused");
        Check(!valid("1.3", "rect", Ring.Replace("$border", "red"), "") && !valid("1.3", "rect", "", ",\"innerShadow\":{\"color\":\"red\"}"), "colours inside the new blocks are checked");

        string prompt = SkinClipboardImporter.BuildAiSkinPrompt();
        string imported, title, problem;
        Check(prompt.Contains("lightTokens") && prompt.Contains("darkTokens") && SkinClipboardImporter.ValidateDeclarativeSkinJson(SkinClipboardImporter.ExtractJsonFromClipboard(prompt.Substring(prompt.IndexOf("TEMPLATE:", StringComparison.Ordinal))), out imported, out title, out problem), "the template in the AI prompt passes its own check");
        foreach (string id in new[] { "ice-neumorph", "daylight-glass" }) {
            Check(SkinClipboardImporter.ValidateDeclarativeSkinJson("{\"schema\":1,\"schemaVersion\":\"1.3\"," + Body.Replace("KIND", "rect").Replace("RING", "").Replace("SHADE", "").Replace("probe", id), out imported, out title, out problem) && imported == "custom-" + id + ".json", "the retired name " + id + " stays reserved");
        }
    }

    [STAThread]
    static int Main(string[] args) {
        output = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Path.GetTempPath(), "myfinder-api-tests");
        Directory.CreateDirectory(output);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        NativeDisplay.EnableDpiAwareness();
        if (args.Length == 2 && args[1] == "--snapshot-only") {
            Run("API snapshot preferences and device state", SnapshotThemeDpiImageAndAudioBinding);
            Console.WriteLine(checks + " checks, " + failures + " failed groups");
            return failures == 0 ? 0 : 1;
        }

        Run("LocalApiServer lifecycle, ACL, security gates, JSON-RPC 2.0 and live SSE", LifecycleAuthAclRpcAndSse);
        Run("LocalApiServer SSE framing, atomic session ACL rewrite, and concurrent stop", SseFramingAtomicSessionAndDisposeRegressions);
        Run("WP-08 memory-backed supporter/trial ticket and anti-forgery contract", SupporterMemoryTicketAndSnapshotContract);
        string hostTrial = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyFinderDeviceBattery", "supporter-trial.dat");
        Func<string> trialStamp = delegate { return File.Exists(hostTrial) ? File.GetLastWriteTimeUtc(hostTrial).Ticks + ":" + Convert.ToBase64String(File.ReadAllBytes(hostTrial)) : "absent"; };
        string trialBefore = trialStamp();
        Run("WP-10 audio-action endpoint security and dispatch", AudioActionEndpointSecurityAndDispatch);
        Run("API sync: permission revocation, epochs and lossless snapshots", PermissionRevocationAndSnapshotDelivery);
        Run("API sync: theme contract, DPI freshness, image revision and audio endpoint binding", SnapshotThemeDpiImageAndAudioBinding);
        Run("WP-10 companion switches survive both settings writers", CompanionSettingsRoundTrip);
        Run("skin plugin: exit receipts are tied to the main app, merged skins keep their names", SkinPluginHostIdentityAndAliases);
        Run("skin previews: tokens, day/night, DPI scale and the preview dialog", SkinPreviewTokensToneAndScale);
        Run("skin importer accepts Schema v1.3 and keeps older versions strict", SkinImporterSchemaV13);
        Run("host supporter-trial.dat untouched", delegate { Check(trialStamp() == trialBefore, "host trial ledger changed during tests"); });
        Console.WriteLine(checks + " checks, " + failures + " failed groups");
        return failures == 0 ? 0 : 1;
    }
}
