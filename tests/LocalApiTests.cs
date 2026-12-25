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

    [STAThread]
    static int Main(string[] args) {
        output = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Path.GetTempPath(), "myfinder-api-tests");
        Directory.CreateDirectory(output);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        NativeDisplay.EnableDpiAwareness();

        Run("LocalApiServer lifecycle, ACL, security gates, JSON-RPC 2.0 and live SSE", LifecycleAuthAclRpcAndSse);
        Run("LocalApiServer SSE framing, atomic session ACL rewrite, and concurrent stop", SseFramingAtomicSessionAndDisposeRegressions);
        Run("WP-08 memory-backed supporter/trial ticket and anti-forgery contract", SupporterMemoryTicketAndSnapshotContract);
        Console.WriteLine(checks + " checks, " + failures + " failed groups");
        return failures == 0 ? 0 : 1;
    }
}
