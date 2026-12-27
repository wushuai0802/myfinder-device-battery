using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace MyFinderSkinWidget {
    internal enum ApiConnectionState {
        WaitingForApi,
        Connecting,
        Connected,
        Unauthorized,
        Offline
    }

    [DataContract]
    internal sealed class ApiSessionInfo {
        [DataMember(Name = "schema")] public int Schema;
        [DataMember(Name = "host")] public string Host;
        [DataMember(Name = "port")] public int Port;
        [DataMember(Name = "rpcUrl")] public string RpcUrl;
        [DataMember(Name = "eventsUrl")] public string EventsUrl;
        [DataMember(Name = "token")] public string Token;
        [DataMember(Name = "audioToken")] public string AudioToken;
        [DataMember(Name = "pid")] public int Pid;
        [DataMember(Name = "startedAtUtc")] public string StartedAtUtc;
    }

    [DataContract]
    internal sealed class ApiDeviceImagePath {
        [DataMember(Name = "path")] public string Path;
    }

    [DataContract]
    internal sealed class ApiVerifyTicketReply {
        [DataMember(Name = "valid")] public bool Valid;
    }

    internal static class LoopbackPortGuard {
        const int AF_INET = 2;
        const int TCP_TABLE_OWNER_PID_LISTENER = 3;
        const int ERROR_INSUFFICIENT_BUFFER = 122;

        [DllImport("iphlpapi.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);

        [StructLayout(LayoutKind.Sequential)]
        struct MIB_TCPROW_OWNER_PID {
            public uint state;
            public uint localAddr;
            public uint localPort;
            public uint remoteAddr;
            public uint remotePort;
            public uint owningPid;
        }

        // Defeats stale api-session.json port hijacking across local sessions:
        // confirms the target PID is alive and owns the listening TCP socket on 127.0.0.1:<port> before sending Bearer token.
        internal static bool VerifyLoopbackPortOwner(int port, int expectedPid, out string reason) {
            reason = null;
            if (port < 1024 || port > 65535) { reason = "invalid_port"; return false; }
            if (expectedPid <= 0) { reason = "missing_pid"; return false; }
            try {
                using (var proc = Process.GetProcessById(expectedPid)) {
                    if (proc.HasExited) { reason = "pid_exited"; return false; }
                }
            } catch (ArgumentException) {
                reason = "pid_not_running";
                return false;
            } catch (InvalidOperationException) {
                reason = "pid_exited";
                return false;
            } catch (Exception ex) {
                // AccessDenied on cross-integrity check still means process exists; fall through to TCP table check.
                reason = "pid_check_" + ex.GetType().Name;
            }

            int bufLen = 0;
            uint res = GetExtendedTcpTable(IntPtr.Zero, ref bufLen, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0);
            if (res != ERROR_INSUFFICIENT_BUFFER || bufLen <= 0) {
                reason = "tcp_table_probe_failed_" + res.ToString(CultureInfo.InvariantCulture);
                return false;
            }
            IntPtr buffer = Marshal.AllocHGlobal(bufLen);
            try {
                res = GetExtendedTcpTable(buffer, ref bufLen, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0);
                if (res != 0) {
                    reason = "tcp_table_read_failed_" + res.ToString(CultureInfo.InvariantCulture);
                    return false;
                }
                int count = Marshal.ReadInt32(buffer);
                int rowSize = Marshal.SizeOf(typeof(MIB_TCPROW_OWNER_PID));
                IntPtr rowPtr = new IntPtr(buffer.ToInt64() + 4);
                for (int i = 0; i < count; i++) {
                    var row = (MIB_TCPROW_OWNER_PID)Marshal.PtrToStructure(rowPtr, typeof(MIB_TCPROW_OWNER_PID));
                    rowPtr = new IntPtr(rowPtr.ToInt64() + rowSize);
                    int localPort = ((int)(row.localPort & 0xFF) << 8) | (int)((row.localPort >> 8) & 0xFF);
                    bool isLoopbackOrAny = row.localAddr == 0x0100007Fu || row.localAddr == 0u;
                    if (localPort == port && isLoopbackOrAny && (int)row.owningPid == expectedPid) {
                        reason = null;
                        return true;
                    }
                }
                reason = "port_owner_mismatch";
                return false;
            } finally {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    internal sealed class LocalApiClient : IDisposable {
        const int MaxEventBytes = 1024 * 1024;
        const int MaxHeaderBytes = 16 * 1024;
        const int SseReadTimeoutMs = 45000;
        const int ConnectTimeoutMs = 3000;

        static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false, true);

        readonly string sessionFilePath;
        readonly ManualResetEventSlim wakeSignal = new ManualResetEventSlim(false);
        readonly object wakeGate = new object();
        readonly object socketGate = new object();
        readonly object watcherGate = new object();
        readonly Random jitter = new Random();

        Thread workerThread;
        FileSystemWatcher sessionWatcher;
        TcpClient activeTcp;
        volatile bool running;
        volatile bool disposed;
        volatile bool powerResumePending;
        bool wakeDisposed;
        int disposeFlag;
        string lastUnauthorizedToken;
        volatile ApiSessionInfo activeSession;
        volatile bool activeSessionLoadedFromFile;
        string verifiedTicketCacheKey;
        // Advances whenever a connection starts or ends, so work begun on an earlier connection can be recognised and dropped.
        long sessionGeneration;
        long audioAuthEpoch;
        long outputToggleGeneration;
        const int TicketVerifyAttempts = 3;

        internal event Action<ApiSnapshot> SnapshotReceived;
        internal event Action<ApiMicroEvent> MicroEventReceived;
        internal event Action<ApiConnectionState, string> StateChanged;
        // Raised off the UI thread when the main app saves its settings; matters only while its theme is not being pushed.
        internal event Action MainSettingsChanged;

        internal static string DefaultSessionPath {
            get {
                return Path.Combine(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyFinderDeviceBattery"),
                    "api-session.json");
            }
        }

        internal string SessionFilePath { get { return sessionFilePath; } }
        internal long SessionGeneration { get { return Interlocked.Read(ref sessionGeneration); } }
        // The main app instance this client is, or was last, connected to; 0 when it never connected.
        internal int LastHostPid { get; private set; }

        internal LocalApiClient(string sessionFilePath = null) {
            this.sessionFilePath = String.IsNullOrWhiteSpace(sessionFilePath) ? DefaultSessionPath : sessionFilePath;
        }

        internal void Start() {
            if (disposed || running) return;
            running = true;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            TryStartSessionWatcher();
            workerThread = new Thread(RunLoop) { IsBackground = true, Name = "MyFinderSkinSseClient" };
            workerThread.Start();
        }

        void TryStartSessionWatcher() {
            if (disposed) return;
            try {
                string dir = Path.GetDirectoryName(sessionFilePath);
                if (String.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                var fsw = new FileSystemWatcher(dir) {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
                };
                fsw.Created += OnSessionDirEvent;
                fsw.Changed += OnSessionDirEvent;
                fsw.Renamed += OnSessionDirRenamed;
                fsw.Deleted += OnSessionDirEvent;
                fsw.Error += delegate { if (disposed) return; lastUnauthorizedToken = null; SignalWake(); };
                fsw.EnableRaisingEvents = true;
                FileSystemWatcher toDispose = null;
                lock (watcherGate) {
                    if (disposed) {
                        toDispose = fsw;
                    } else {
                        toDispose = sessionWatcher;
                        sessionWatcher = fsw;
                    }
                }
                if (toDispose != null && (!Object.ReferenceEquals(toDispose, fsw) || disposed)) {
                    try {
                        toDispose.EnableRaisingEvents = false;
                        toDispose.Dispose();
                    } catch (Exception ex) { Debug.WriteLine("Dispose watcher: " + ex.Message); }
                }
            } catch (Exception ex) {
                RaiseState(ApiConnectionState.WaitingForApi, PluginText.T("目录监听回退轮询: ") + ex.GetType().Name);
            }
        }

        void OnSessionDirEvent(object sender, FileSystemEventArgs e) {
            if (disposed) return;
            if (e != null && String.Equals(e.Name, Path.GetFileName(sessionFilePath), StringComparison.OrdinalIgnoreCase)) {
                lastUnauthorizedToken = null;
                SignalWake();
            }
            if (e != null) RaiseIfMainSettings(e.Name);
        }

        void RaiseIfMainSettings(string name) {
            var handler = MainSettingsChanged;
            if (handler != null && String.Equals(name, "audio-settings.json", StringComparison.OrdinalIgnoreCase)) handler();
        }

        void OnSessionDirRenamed(object sender, RenamedEventArgs e) {
            if (disposed) return;
            if (e != null && (String.Equals(e.Name, Path.GetFileName(sessionFilePath), StringComparison.OrdinalIgnoreCase) ||
                String.Equals(e.OldName, Path.GetFileName(sessionFilePath), StringComparison.OrdinalIgnoreCase))) {
                lastUnauthorizedToken = null;
                SignalWake();
            }
            if (e != null) RaiseIfMainSettings(e.Name);
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e) {
            if (disposed) return;
            if (e != null && e.Mode == PowerModes.Resume) {
                powerResumePending = true;
                ClearActiveSession();
                CloseActiveSocket();
                SignalWake();
            }
        }

        void ClearActiveSession() {
            if (activeSession != null) Interlocked.Increment(ref sessionGeneration);
            activeSession = null;
            activeSessionLoadedFromFile = false;
            verifiedTicketCacheKey = null;
        }

        internal byte[] TryFetchDevicePhoto(string deviceId) {
            if (String.IsNullOrWhiteSpace(deviceId) || deviceId.Length > 256) return null;
            byte[] bytes = TryExchange("GET", "/v1/device-image?id=" + Uri.EscapeDataString(deviceId), null, "image/png", 262144, 1500, false);
            if (bytes == null || bytes.Length < 8 || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47) return null;
            return bytes;
        }

        // The returned path is untrusted; callers must validate it with CompanionImageLoader before opening it.
        internal string TryFetchDeviceImagePath(string deviceId) {
            if (String.IsNullOrWhiteSpace(deviceId) || deviceId.Length > 256) return null;
            byte[] bytes = TryExchange("GET", "/api/v1/device-image-path?id=" + Uri.EscapeDataString(deviceId), null, "application/json", 8192, 1500, false);
            if (bytes == null) return null;
            try {
                using (var ms = new MemoryStream(bytes, false)) {
                    var reply = new DataContractJsonSerializer(typeof(ApiDeviceImagePath)).ReadObject(ms) as ApiDeviceImagePath;
                    return reply == null ? null : reply.Path;
                }
            } catch (Exception ex) {
                Debug.WriteLine("TryFetchDeviceImagePath: " + ex.GetType().Name);
                return null;
            }
        }

        // True only when the main app accepted the action for execution using the dedicated audioToken.
        internal bool TryPostAudioAction(string action, int? volume) {
            if (action == "output_toggle") {
                long generation = SessionGeneration;
                var session = activeSession;
                if (session == null || generation <= 0 || generation != Interlocked.Read(ref outputToggleGeneration)) return false;
                string toggle = BuildAudioActionBody(action, volume);
                return toggle != null && TryExchangeForSession(session, "POST", "/api/v1/audio-action", toggle, "application/json", 8192, 4000, true) != null;
            }
            string body = BuildAudioActionBody(action, volume);
            return body != null && TryExchange("POST", "/api/v1/audio-action", body, "application/json", 8192, 4000, true) != null;
        }

        internal static string BuildAudioActionBody(string action, int? volume) {
            if (!volume.HasValue && (action == "mute_toggle" || action == "mic_mute_toggle" || action == "output_toggle")) return "{\"action\":\"" + action + "\"}";
            if (action != "set_volume" || !volume.HasValue || volume.Value < 0 || volume.Value > 100) return null;
            return "{\"action\":\"set_volume\",\"volume\":" + volume.Value.ToString(CultureInfo.InvariantCulture) + "}";
        }

        static string EscapeJsonString(string value) {
            if (String.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length + 8);
            for (int i = 0; i < value.Length; i++) {
                char c = value[i];
                if (c == '\\') sb.Append("\\\\");
                else if (c == '"') sb.Append("\\\"");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append(c);
            }
            return sb.ToString();
        }

        internal static string BuildVerifyTicketBody(ApiSupporterSession supporter) {
            if (supporter == null || String.IsNullOrWhiteSpace(supporter.Tier) || String.IsNullOrWhiteSpace(supporter.Ticket) || supporter.Pid <= 0) return null;
            var sb = new StringBuilder(256);
            sb.Append("{\"tier\":\"").Append(EscapeJsonString(supporter.Tier.Trim())).Append("\"");
            if (supporter.ExpiresAtUnix > 0) {
                sb.Append(",\"expiresAtUnix\":").Append(supporter.ExpiresAtUnix.ToString(CultureInfo.InvariantCulture));
            }
            if (!String.IsNullOrWhiteSpace(supporter.ExpiresAtUtc)) {
                sb.Append(",\"expiresAtUtc\":\"").Append(EscapeJsonString(supporter.ExpiresAtUtc.Trim())).Append("\"");
            }
            sb.Append(",\"pid\":").Append(supporter.Pid.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"ticket\":\"").Append(EscapeJsonString(supporter.Ticket.Trim())).Append("\"}");
            return sb.ToString();
        }

        internal bool TryVerifySupporterTicket(ApiSupporterSession supporter) {
            return TryVerifySupporterTicketForSession(activeSession, supporter);
        }

        bool TryVerifySupporterTicketForSession(ApiSessionInfo session, ApiSupporterSession supporter) {
            if (session == null || supporter == null || session.Pid <= 0 || supporter.Pid != session.Pid) return false;
            string body = BuildVerifyTicketBody(supporter);
            if (body == null) return false;
            // An answer is final either way; only a request that got no answer is worth repeating.
            byte[] bytes = null;
            for (int attempt = 0; attempt < TicketVerifyAttempts && bytes == null; attempt++) {
                if (attempt > 0) {
                    if (disposed || !Object.ReferenceEquals(activeSession, session)) return false;
                    Thread.Sleep(120);
                }
                bytes = TryExchangeForSession(session, "POST", "/api/v1/verify-ticket", body, "application/json", 4096, 2000, false);
            }
            if (bytes == null) return false;
            try {
                using (var ms = new MemoryStream(bytes, false)) {
                    var reply = new DataContractJsonSerializer(typeof(ApiVerifyTicketReply)).ReadObject(ms) as ApiVerifyTicketReply;
                    return reply != null && reply.Valid;
                }
            } catch (Exception ex) {
                Debug.WriteLine("TryVerifySupporterTicket: " + ex.GetType().Name);
                return false;
            }
        }

        static void DowngradeSupporterToFree(ApiSupporterSession supporter) {
            if (supporter == null) return;
            supporter.Tier = "free";
            supporter.TierRank = 0;
            supporter.Ticket = "";
            supporter.RemainingSeconds = 0;
            supporter.ExpiresAtUnix = 0;
            supporter.ExpiresAtUtc = "";
            supporter.BadgeText = "";
            supporter.MemberNo = "";
            supporter.Style = "";
            supporter.Pid = 0;
            supporter.VerifiedServerPid = 0;
            supporter.HostVerified = false;
        }

        bool VerifySnapshotSupporterWithHost(ApiSessionInfo session, ApiSnapshot snap) {
            if (snap == null || snap.SupporterSession == null) return true;
            var sup = snap.SupporterSession;
            string rawTier = (sup.Tier ?? "").Trim().ToLowerInvariant();
            if (rawTier.Length == 0 || rawTier == "free") {
                sup.HostVerified = false;
                sup.VerifiedServerPid = 0;
                return true;
            }
            if (session == null || session.Pid <= 0 || sup.Pid <= 0 || sup.Pid != session.Pid || String.IsNullOrWhiteSpace(sup.Ticket)) {
                DowngradeSupporterToFree(sup);
                return false;
            }
            string cacheKey = session.Port.ToString(CultureInfo.InvariantCulture) + "|" + session.Pid.ToString(CultureInfo.InvariantCulture)
                + "|" + session.Token + "|" + rawTier + "|" + sup.ExpiresAtUnix.ToString(CultureInfo.InvariantCulture)
                + "|" + (sup.ExpiresAtUtc ?? "") + "|" + sup.Pid.ToString(CultureInfo.InvariantCulture) + "|" + sup.Ticket.Trim();
            if (String.Equals(verifiedTicketCacheKey, cacheKey, StringComparison.Ordinal)) {
                sup.VerifiedServerPid = session.Pid;
                sup.HostVerified = true;
                return true;
            }
            if (TryVerifySupporterTicketForSession(session, sup)) {
                verifiedTicketCacheKey = cacheKey;
                sup.VerifiedServerPid = session.Pid;
                sup.HostVerified = true;
                return true;
            }
            verifiedTicketCacheKey = null;
            DowngradeSupporterToFree(sup);
            return false;
        }

        // One authenticated loopback request; re-verifies listening port PID (and session file when loaded from disk) before sending any credentials.
        byte[] TryExchange(string method, string target, string jsonBody, string expectedContentType, int maxBytes, int readTimeoutMs, bool useAudioToken) {
            var session = activeSession;
            return TryExchangeForSession(session, method, target, jsonBody, expectedContentType, maxBytes, readTimeoutMs, useAudioToken);
        }

        byte[] TryExchangeForSession(ApiSessionInfo session, string method, string target, string jsonBody, string expectedContentType, int maxBytes, int readTimeoutMs, bool useAudioToken) {
            if (disposed || session == null || session.Port < 1024 || session.Port > 65535 || session.Pid <= 0) return null;
            string bearerToken = useAudioToken ? session.AudioToken : session.Token;

            // Re-verify session file consistency when the session came from disk (or a session file exists on disk).
            if (activeSessionLoadedFromFile || (!String.IsNullOrWhiteSpace(sessionFilePath) && File.Exists(sessionFilePath))) {
                ApiSessionInfo diskSession;
                string diskErr;
                if (!TryReadSessionFile(sessionFilePath, out diskSession, out diskErr)
                    || diskSession.Port != session.Port
                    || diskSession.Pid != session.Pid
                    || !String.Equals(diskSession.Token, session.Token, StringComparison.Ordinal)) {
                    if (Object.ReferenceEquals(activeSession, session)) ClearActiveSession();
                    return null;
                }
                // The audio token can be granted, revoked or replaced while the connection stays up, so the file is what counts.
                if (useAudioToken) {
                    bearerToken = diskSession.AudioToken;
                    session.AudioToken = diskSession.AudioToken;
                }
            }
            if (String.IsNullOrEmpty(bearerToken)) return null;

            // Re-verify OS TCP listener PID ownership immediately before opening socket and transmitting Bearer credentials.
            string ownerErr;
            if (!LoopbackPortGuard.VerifyLoopbackPortOwner(session.Port, session.Pid, out ownerErr)) {
                if (Object.ReferenceEquals(activeSession, session)) ClearActiveSession();
                return null;
            }

            try {
                using (var tcp = new TcpClient()) {
                    var ar = tcp.BeginConnect(IPAddress.Loopback, session.Port, null, null);
                    using (var wh = ar.AsyncWaitHandle) {
                        if (!wh.WaitOne(1200)) return null;
                    }
                    tcp.EndConnect(ar);
                    tcp.NoDelay = true;
                    using (var stream = tcp.GetStream()) {
                        stream.ReadTimeout = readTimeoutMs;
                        stream.WriteTimeout = 1500;
                        string req = method + " " + target + " HTTP/1.1\r\n"
                            + "Host: 127.0.0.1:" + session.Port.ToString(CultureInfo.InvariantCulture) + "\r\n"
                            + "Authorization: Bearer " + bearerToken + "\r\n"
                            + (jsonBody == null ? "" : "Content-Type: application/json\r\nContent-Length: " + Encoding.ASCII.GetByteCount(jsonBody).ToString(CultureInfo.InvariantCulture) + "\r\n")
                            + "Connection: close\r\n\r\n" + jsonBody;
                        byte[] reqBytes = Encoding.ASCII.GetBytes(req);
                        stream.Write(reqBytes, 0, reqBytes.Length);
                        stream.Flush();

                        int status;
                        Dictionary<string, string> headers;
                        byte[] leftover;
                        string err;
                        if (!ReadResponseHeaders(stream, out status, out headers, out leftover, out err) || status != 200) return null;
                        string ct;
                        if (!headers.TryGetValue("content-type", out ct) || ct.IndexOf(expectedContentType, StringComparison.OrdinalIgnoreCase) < 0) return null;
                        using (var ms = new MemoryStream()) {
                            ms.Write(leftover, 0, leftover.Length);
                            byte[] buf = new byte[8192];
                            int n;
                            while (ms.Length <= maxBytes && (n = stream.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                            return ms.Length > maxBytes ? null : ms.ToArray();
                        }
                    }
                }
            } catch (Exception ex) {
                Debug.WriteLine("LocalApiClient.TryExchange: " + ex.GetType().Name);
                return null;
            }
        }

        internal void TriggerReconnect() {
            if (disposed) return;
            lastUnauthorizedToken = null;
            ClearActiveSession();
            CloseActiveSocket();
            SignalWake();
        }

        void SignalWake() {
            lock (wakeGate) {
                if (wakeDisposed) return;
                try {
                    wakeSignal.Set();
                } catch (ObjectDisposedException) {
                    // Client disposed concurrently while signaling wake
                }
            }
        }

        void CloseActiveSocket() {
            TcpClient tcp;
            lock (socketGate) {
                tcp = activeTcp;
                activeTcp = null;
            }
            if (tcp != null) {
                try { tcp.Close(); } catch (Exception ex) { Debug.WriteLine("CloseActiveSocket: " + ex.Message); }
            }
        }

        void RunLoop() {
            int backoffMs = 1000;
            while (running && !disposed) {
                try {
                    if (powerResumePending) {
                        powerResumePending = false;
                        // Give OS network stack & host process ~2s after wake before reconnecting.
                        WaitInterruptible(2000 + jitter.Next(0, 600));
                        if (!running || disposed) break;
                    }

                    if (sessionWatcher == null) TryStartSessionWatcher();

                    ApiSessionInfo session;
                    string readErr;
                    if (!TryReadSessionFile(sessionFilePath, out session, out readErr)) {
                        ClearActiveSession();
                        RaiseState(ApiConnectionState.WaitingForApi, readErr ?? PluginText.T("等待 MyFinder 开启本机只读接口"));
                        WaitInterruptible(3000);
                        continue;
                    }

                    // Prevent 401 hot-loop when token has not rotated yet
                    if (!String.IsNullOrEmpty(lastUnauthorizedToken) && lastUnauthorizedToken == session.Token) {
                        ClearActiveSession();
                        RaiseState(ApiConnectionState.Unauthorized, PluginText.T("本机接口令牌已失效，等待刷新"));
                        WaitInterruptible(10000);
                        continue;
                    }

                    string ownerErr;
                    if (!LoopbackPortGuard.VerifyLoopbackPortOwner(session.Port, session.Pid, out ownerErr)) {
                        ClearActiveSession();
                        RaiseState(ApiConnectionState.Offline, PluginText.T("主程序接口未就绪 (") + (ownerErr ?? "stale_session") + ")");
                        WaitInterruptible(Math.Min(backoffMs, 5000));
                        backoffMs = NextBackoff(backoffMs);
                        continue;
                    }

                    activeSession = session;
                    activeSessionLoadedFromFile = true;
                    verifiedTicketCacheKey = null;
                    Interlocked.Increment(ref sessionGeneration);
                    LastHostPid = session.Pid;
                    audioAuthEpoch = 0;
                    RaiseState(ApiConnectionState.Connecting, PluginText.T("正在连接 MyFinder 本机接口…"));
                    bool receivedValidSnapshot = false;
                    int httpStatus = 0;
                    string streamErr = null;
                    try {
                        StreamEvents(session, ref receivedValidSnapshot, out httpStatus, out streamErr);
                    } catch (Exception ex) {
                        streamErr = ex.GetType().Name;
                    } finally {
                        // Always wipe cached session credentials immediately upon SSE disconnect, error, or stop.
                        ClearActiveSession();
                    }

                    if (!running || disposed) {
                        RaiseState(ApiConnectionState.Offline, PluginText.T("接口连接已停止"));
                        break;
                    }

                    if (receivedValidSnapshot) {
                        backoffMs = 1000;
                    } else if (httpStatus == 401) {
                        lastUnauthorizedToken = session.Token;
                        RaiseState(ApiConnectionState.Unauthorized, PluginText.T("接口令牌认证失败 (401)，等待会话更新"));
                        WaitInterruptible(10000);
                        continue;
                    } else {
                        backoffMs = NextBackoff(backoffMs);
                    }

                    RaiseState(ApiConnectionState.Offline, String.IsNullOrEmpty(streamErr) ? PluginText.T("连接已断开，准备重连") : PluginText.T("连接断开 (") + streamErr + ")");
                    WaitInterruptible(backoffMs + jitter.Next(0, 350));
                } catch (Exception ex) {
                    ClearActiveSession();
                    SkinPluginContext.LogPluginError("api_run_loop", ex);
                    if (!running || disposed) break;
                    try {
                        RaiseState(ApiConnectionState.Offline, PluginText.T("接口轮询异常 (") + ex.GetType().Name + PluginText.T(")，准备重连"));
                    } catch (Exception stateEx) {
                        SkinPluginContext.LogPluginError("api_state_callback", stateEx);
                    }
                    backoffMs = NextBackoff(backoffMs);
                    WaitInterruptible(Math.Min(backoffMs, 5000));
                }
            }
        }

        int NextBackoff(int currentMs) {
            if (currentMs < 2000) return 2000;
            if (currentMs < 5000) return 5000;
            return 10000;
        }

        void WaitInterruptible(int ms) {
            lock (wakeGate) {
                if (wakeDisposed || disposed || !running) return;
                try {
                    wakeSignal.Reset();
                } catch (ObjectDisposedException) {
                    return;
                }
            }
            if (disposed || !running) return;
            try {
                wakeSignal.Wait(ms);
            } catch (ObjectDisposedException) {
                // Client disposed concurrently while waiting
            }
        }

        void StreamEvents(ApiSessionInfo session, ref bool receivedValidSnapshot, out int httpStatus, out string error) {
            httpStatus = 0;
            error = null;
            using (var tcp = new TcpClient()) {
                lock (socketGate) {
                    if (!running || disposed) return;
                    activeTcp = tcp;
                }
                try {
                    var ar = tcp.BeginConnect(IPAddress.Loopback, session.Port, null, null);
                    bool connected = false;
                    using (var wh = ar.AsyncWaitHandle) {
                        WaitHandle wakeHandle = null;
                        lock (wakeGate) {
                            if (!wakeDisposed && !disposed && running) {
                                try {
                                    wakeSignal.Reset();
                                    wakeHandle = wakeSignal.WaitHandle;
                                } catch (ObjectDisposedException) {
                                    wakeHandle = null;
                                }
                            }
                        }
                        if (!running || disposed) return;
                        if (wakeHandle != null) {
                            int signaled = WaitHandle.WaitAny(new[] { wh, wakeHandle }, ConnectTimeoutMs);
                            connected = signaled == 0;
                        } else {
                            connected = wh.WaitOne(ConnectTimeoutMs);
                        }
                    }
                    if (!running || disposed) return;
                    if (!connected) {
                        error = "connect_timeout";
                        return;
                    }
                    tcp.EndConnect(ar);
                    tcp.NoDelay = true;

                    using (var stream = tcp.GetStream()) {
                        stream.ReadTimeout = SseReadTimeoutMs;
                        stream.WriteTimeout = 5000;

                        // Strict loopback HTTP/1.1 SSE request: Host=127.0.0.1:port, Bearer token, NO Origin header.
                        string req = "GET /events HTTP/1.1\r\n"
                            + "Host: 127.0.0.1:" + session.Port.ToString(CultureInfo.InvariantCulture) + "\r\n"
                            + "Authorization: Bearer " + session.Token + "\r\n"
                            + "Accept: text/event-stream\r\n"
                            + "Cache-Control: no-cache\r\n"
                            + "Connection: keep-alive\r\n\r\n";
                        byte[] reqBytes = Encoding.ASCII.GetBytes(req);
                        stream.Write(reqBytes, 0, reqBytes.Length);
                        stream.Flush();

                        Dictionary<string, string> headers;
                        byte[] leftover;
                        if (!ReadResponseHeaders(stream, out httpStatus, out headers, out leftover, out error)) {
                            return;
                        }
                        if (httpStatus != 200) {
                            error = "http_" + httpStatus.ToString(CultureInfo.InvariantCulture);
                            return;
                        }
                        string ct;
                        if (!headers.TryGetValue("content-type", out ct) || ct.IndexOf("text/event-stream", StringComparison.OrdinalIgnoreCase) < 0) {
                            error = "invalid_content_type";
                            return;
                        }

                        string te;
                        bool isChunked = headers.TryGetValue("transfer-encoding", out te) && te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;
                        Stream bodyStream = new PrefixedStream(leftover, stream);
                        if (isChunked) bodyStream = new ChunkedReadStream(bodyStream);

                        using (var reader = new StreamReader(bodyStream, Utf8NoBom, false, 4096, true)) {
                            string eventName = null;
                            var dataBuf = new StringBuilder();
                            while (running && !disposed) {
                                bool lineTooLong;
                                string line = ReadLineBounded(reader, MaxEventBytes + 64, out lineTooLong);
                                if (lineTooLong) {
                                    error = "event_too_large";
                                    break;
                                }
                                if (line == null) {
                                    error = "eof";
                                    break;
                                }
                                if (line.Length == 0) {
                                    if (dataBuf.Length > 0) {
                                        string payload = dataBuf.ToString();
                                        dataBuf.Length = 0;
                                        if (String.IsNullOrEmpty(eventName) || String.Equals(eventName, "snapshot", StringComparison.OrdinalIgnoreCase)) {
                                            ApiSnapshot snap;
                                            if (TryParseSnapshot(payload, out snap)) {
                                                long generation = SessionGeneration;
                                                VerifySnapshotSupporterWithHost(session, snap);
                                                if (!Object.ReferenceEquals(activeSession, session)) {
                                                    // The session was replaced or withdrawn while the ticket was being checked.
                                                    error = "session_changed";
                                                    return;
                                                }
                                                // The token held in memory belongs to an earlier grant; it is read from the file again when needed.
                                                if (snap.AudioAuthEpoch != audioAuthEpoch) {
                                                    audioAuthEpoch = snap.AudioAuthEpoch;
                                                    session.AudioToken = null;
                                                }
                                                snap.SessionGeneration = generation;
                                                Interlocked.Exchange(ref outputToggleGeneration, snap.CanToggleOutput ? generation : 0);
                                                receivedValidSnapshot = true;
                                                lastUnauthorizedToken = null;
                                                // Snapshot first: it carries the connection with it, so nobody sees "connected" together with old data.
                                                var handler = SnapshotReceived;
                                                if (handler != null) handler(snap);
                                                RaiseState(ApiConnectionState.Connected, PluginText.T("已连接 MyFinder 本机接口"));
                                            }
                                        } else if (String.Equals(eventName, "micro_event", StringComparison.OrdinalIgnoreCase)) {
                                            ApiMicroEvent microEv;
                                            // A micro event never marks the session as connected; only a full, verified snapshot does.
                                            if (receivedValidSnapshot && TryParseMicroEvent(payload, out microEv)) {
                                                var handler = MicroEventReceived;
                                                if (handler != null) handler(microEv);
                                            }
                                        }
                                    }
                                    eventName = null;
                                    continue;
                                }
                                if (line[0] == ':') {
                                    // SSE comment / keepalive heartbeat
                                    continue;
                                }
                                if (line.StartsWith("event:", StringComparison.Ordinal)) {
                                    eventName = line.Substring(6).Trim();
                                } else if (line.StartsWith("data:", StringComparison.Ordinal)) {
                                    string part = line.Substring(5);
                                    if (part.Length > 0 && part[0] == ' ') part = part.Substring(1);
                                    if (dataBuf.Length + part.Length + 1 > MaxEventBytes) {
                                        error = "event_too_large";
                                        break;
                                    }
                                    if (dataBuf.Length > 0) dataBuf.Append('\n');
                                    dataBuf.Append(part);
                                }
                            }
                        }
                    }
                } finally {
                    lock (socketGate) {
                        if (activeTcp == tcp) activeTcp = null;
                    }
                }
            }
        }

        static bool ReadResponseHeaders(Stream stream, out int statusCode, out Dictionary<string, string> headers, out byte[] leftover, out string error) {
            statusCode = 0;
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            leftover = new byte[0];
            error = null;

            byte[] buf = new byte[MaxHeaderBytes];
            int filled = 0;
            int headerEnd = -1;
            while (filled < buf.Length) {
                int read = stream.Read(buf, filled, buf.Length - filled);
                if (read <= 0) { error = "header_eof"; return false; }
                int scanStart = Math.Max(0, filled - 3);
                filled += read;
                for (int i = scanStart; i <= filled - 4; i++) {
                    if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n') {
                        headerEnd = i + 4;
                        break;
                    }
                }
                if (headerEnd > 0) break;
            }
            if (headerEnd < 0) { error = "header_too_large"; return false; }

            if (filled > headerEnd) {
                leftover = new byte[filled - headerEnd];
                Buffer.BlockCopy(buf, headerEnd, leftover, 0, leftover.Length);
            }
            string headerText = Encoding.ASCII.GetString(buf, 0, headerEnd - 4);
            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) { error = "empty_status"; return false; }
            string[] statusParts = lines[0].Split(' ');
            if (statusParts.Length < 2 || !Int32.TryParse(statusParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out statusCode)) {
                error = "malformed_status";
                return false;
            }
            for (int i = 1; i < lines.Length; i++) {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string k = lines[i].Substring(0, colon).Trim();
                string v = lines[i].Substring(colon + 1).Trim();
                headers[k] = v;
            }
            return true;
        }

        internal static bool IsValidBearerToken(string token) {
            if (String.IsNullOrEmpty(token) || token.Length > 512) return false;
            for (int i = 0; i < token.Length; i++) {
                char c = token[i];
                if (c <= 0x20 || c >= 0x7F) return false;
            }
            return true;
        }

        internal static bool IsAllowedLoopbackHost(string host) {
            if (String.IsNullOrWhiteSpace(host)) return true;
            string trimmed = host.Trim();
            return String.Equals(trimmed, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || String.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool TryReadSessionFile(string path, out ApiSessionInfo session, out string error) {
            session = null;
            error = null;
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) {
                error = PluginText.T("未找到 api-session.json（请先在控制中心开启本机只读开放接口）");
                return false;
            }
            for (int attempt = 0; attempt < 3; attempt++) {
                try {
                    var attrs = File.GetAttributes(path);
                    if ((attrs & FileAttributes.ReparsePoint) != 0 && !SkinSecurity.IsCloudPlaceholderReparsePoint(path)) {
                        error = PluginText.T("拒绝符号链接会话文件");
                        return false;
                    }
                    byte[] raw;
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                        if (fs.Length <= 2 || fs.Length > 8192) {
                            error = PluginText.T("会话文件尺寸异常");
                            return false;
                        }
                        raw = new byte[(int)fs.Length];
                        int off = 0;
                        while (off < raw.Length) {
                            int r = fs.Read(raw, off, raw.Length - off);
                            if (r <= 0) break;
                            off += r;
                        }
                        if (off != raw.Length) { Thread.Sleep(40); continue; }
                    }
                    int start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                    var ser = new DataContractJsonSerializer(typeof(ApiSessionInfo));
                    using (var ms = new MemoryStream(raw, start, raw.Length - start, false)) {
                        var parsed = ser.ReadObject(ms) as ApiSessionInfo;
                        if (parsed == null || parsed.Schema != 1 || parsed.Port < 1024 || parsed.Port > 65535 || String.IsNullOrWhiteSpace(parsed.Token)) {
                            error = PluginText.T("会话文件字段不完整");
                            return false;
                        }
                        if (!IsAllowedLoopbackHost(parsed.Host)) {
                            error = PluginText.T("会话文件非本机回环地址");
                            return false;
                        }
                        if (!IsValidBearerToken(parsed.Token)) {
                            error = PluginText.T("会话令牌包含非法字符");
                            return false;
                        }
                        if (!String.IsNullOrEmpty(parsed.AudioToken) && !IsValidBearerToken(parsed.AudioToken)) {
                            parsed.AudioToken = null;
                        }
                        session = parsed;
                        return true;
                    }
                } catch (IOException) {
                    if (attempt < 2) { Thread.Sleep(60); continue; }
                    error = PluginText.T("会话文件读取冲突");
                    return false;
                } catch (SerializationException) {
                    if (attempt < 2) { Thread.Sleep(60); continue; }
                    error = PluginText.T("会话文件正在写入中");
                    return false;
                } catch (Exception ex) {
                    error = PluginText.T("无法读取会话文件 (") + ex.GetType().Name + ")";
                    return false;
                }
            }
            return false;
        }

        internal static bool TryParseSnapshot(string json, out ApiSnapshot snapshot) {
            snapshot = null;
            if (String.IsNullOrWhiteSpace(json) || json.Length > MaxEventBytes) return false;
            try {
                byte[] bytes = Utf8NoBom.GetBytes(json);
                var ser = new DataContractJsonSerializer(typeof(ApiSnapshot));
                using (var ms = new MemoryStream(bytes, false)) {
                    snapshot = ser.ReadObject(ms) as ApiSnapshot;
                    if (snapshot != null) {
                        snapshot.SafeTopInsetPx = Math.Max(0, snapshot.SafeTopInsetPx);
                        if (snapshot.Devices == null) snapshot.Devices = new List<ApiDeviceSnapshot>();
                        if (snapshot.VisualPreferences == null) snapshot.VisualPreferences = new ApiVisualPreferences();
                        snapshot.VisualPreferences.Normalize();
                        if (snapshot.SupporterSession != null) {
                            snapshot.SupporterSession.ReceivedAtUtc = DateTime.UtcNow;
                            snapshot.SupporterSession.ReceivedAtStopwatch = Stopwatch.GetTimestamp();
                        }
                    }
                    return snapshot != null;
                }
            } catch (Exception ex) {
                Debug.WriteLine("TryParseSnapshot: " + ex.Message);
                return false;
            }
        }

        internal static bool TryParseMicroEvent(string json, out ApiMicroEvent microEvent) {
            microEvent = null;
            if (String.IsNullOrWhiteSpace(json) || json.Length > MaxEventBytes) return false;
            try {
                byte[] bytes = Utf8NoBom.GetBytes(json);
                var ser = new DataContractJsonSerializer(typeof(ApiMicroEvent));
                using (var ms = new MemoryStream(bytes, false)) {
                    microEvent = ser.ReadObject(ms) as ApiMicroEvent;
                    if (microEvent == null || String.IsNullOrWhiteSpace(microEvent.Type)) {
                        microEvent = null;
                        return false;
                    }
                    microEvent.Type = microEvent.Type.Trim().ToLowerInvariant();
                    return true;
                }
            } catch (Exception ex) {
                Debug.WriteLine("TryParseMicroEvent: " + ex.Message);
                return false;
            }
        }

        internal static string ReadLineBounded(StreamReader reader, int maxChars, out bool tooLong) {
            tooLong = false;
            if (reader == null || maxChars <= 0) return null;
            var sb = new StringBuilder(128);
            while (true) {
                int ch = reader.Read();
                if (ch < 0) return sb.Length > 0 ? sb.ToString() : null;
                if (ch == '\n') {
                    if (sb.Length > 0 && sb[sb.Length - 1] == '\r') sb.Length--;
                    return sb.ToString();
                }
                if (sb.Length >= maxChars) {
                    tooLong = true;
                    return null;
                }
                sb.Append((char)ch);
            }
        }

        void RaiseState(ApiConnectionState state, string message) {
            var handler = StateChanged;
            if (handler != null) handler(state, message);
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref disposeFlag, 1) != 0) return;
            disposed = true;
            running = false;
            ClearActiveSession();
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            CloseActiveSocket();
            SignalWake();
            try { RaiseState(ApiConnectionState.Offline, PluginText.T("接口客户端已停止")); }
            catch (Exception ex) { Debug.WriteLine("Dispose RaiseState: " + ex.Message); }
            FileSystemWatcher watcher;
            lock (watcherGate) {
                watcher = sessionWatcher;
                sessionWatcher = null;
            }
            if (watcher != null) {
                try {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                } catch (Exception ex) { Debug.WriteLine("Dispose watcher: " + ex.Message); }
            }
            if (workerThread != null && workerThread.IsAlive) {
                try { workerThread.Join(1200); } catch (Exception ex) { Debug.WriteLine("Join worker: " + ex.Message); }
            }
            lock (wakeGate) {
                if (!wakeDisposed) {
                    wakeDisposed = true;
                    wakeSignal.Dispose();
                }
            }
        }

        sealed class PrefixedStream : Stream {
            readonly byte[] prefix;
            readonly Stream inner;
            int pos;

            internal PrefixedStream(byte[] prefix, Stream inner) {
                this.prefix = prefix ?? new byte[0];
                this.inner = inner;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count) {
                if (pos < prefix.Length) {
                    int take = Math.Min(count, prefix.Length - pos);
                    Buffer.BlockCopy(prefix, pos, buffer, offset, take);
                    pos += take;
                    return take;
                }
                return inner.Read(buffer, offset, count);
            }
        }

        sealed class ChunkedReadStream : Stream {
            readonly Stream inner;
            int remainingInChunk;
            bool finished;

            internal ChunkedReadStream(Stream inner) {
                this.inner = inner;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count) {
                if (finished || count <= 0) return 0;
                if (remainingInChunk == 0) {
                    string sizeLine = ReadAsciiLine();
                    if (sizeLine == null) { finished = true; return 0; }
                    int semi = sizeLine.IndexOf(';');
                    if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                    int size;
                    if (!Int32.TryParse(sizeLine.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out size) || size <= 0) {
                        finished = true;
                        return 0;
                    }
                    remainingInChunk = size;
                }
                int toRead = Math.Min(count, remainingInChunk);
                int read = inner.Read(buffer, offset, toRead);
                if (read <= 0) { finished = true; return 0; }
                remainingInChunk -= read;
                if (remainingInChunk == 0) {
                    // Consume trailing CRLF after chunk payload
                    string trailer = ReadAsciiLine();
                    if (trailer == null || trailer.Length > 0) {
                        finished = true;
                    }
                }
                return read;
            }

            const int MaxChunkLineBytes = 4096;

            string ReadAsciiLine() {
                var sb = new StringBuilder(32);
                int count = 0;
                while (true) {
                    int b = inner.ReadByte();
                    if (b < 0) return sb.Length > 0 ? sb.ToString() : null;
                    if (b == '\n') break;
                    count++;
                    if (count > MaxChunkLineBytes) return null;
                    if (b != '\r') sb.Append((char)b);
                }
                return sb.ToString();
            }
        }
    }
}
