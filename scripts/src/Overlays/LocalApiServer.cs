using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // Opt-in localhost-only JSON-RPC 2.0 + SSE server for external consumers, read-only except for one audio endpoint
    // (MyDockFinder, Rainmeter, OBS, Stream Deck, etc.).
    // Security invariants:
    // - Loopback 127.0.0.1 only (never 0.0.0.0)
    // - Per-session 256-bit random Bearer token stored in current-user-only ACL session file
    // - Constant-time token comparison; URL query-string tokens rejected (HTTP 400)
    // - Any browser Origin header rejected (HTTP 403)
    // - Strict read-only method whitelist: getSnapshot, listDevices, ping
    // - Never exposes HID writes, DPI writes, serial numbers, or stack traces; snapshots and RPC never carry file paths
    // - /api/v1/* is stricter: exact 127.0.0.1:<port> / [::1]:<port> Host, and any Origin or Referer is rejected (HTTP 403)
    //   POST audio-action: the only state-changing call, limited to mute_toggle, mic_mute_toggle, set_volume 0..100
    //   GET device-image-path: path of the user's own card image, only while "show device photos" is enabled
    internal sealed class LocalApiServer : IDisposable {
        const int MaxHeaderBytes = 8192;
        const uint SessionFileShareAll = 0x7;
        const uint SessionFileOpenExisting = 3;
        const uint SessionFileBackupSemantics = 0x02000000;
        static readonly IntPtr SessionInvalidHandle = new IntPtr(-1);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern uint GetFinalPathNameByHandleW(IntPtr handle, StringBuilder path, uint size, uint flags);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);
        const int MaxBodyBytes = 16384;
        internal const int MaxAudioActionBodyBytes = 4096;
        internal const string AudioActionPath = "/api/v1/audio-action";
        internal const string DeviceImagePathPath = "/api/v1/device-image-path";
        internal const string VerifyTicketPath = "/api/v1/verify-ticket";
        const int MaxConcurrentConnections = 8;
        const int MaxSseClients = 4;
        const int MaxSseQueueItems = 4;
        const int ReadTimeoutMs = 5000;

        static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false, false);

        sealed class SseClient : IDisposable {
            internal readonly TcpClient Tcp;
            internal readonly NetworkStream Stream;
            readonly object gate = new object();
            // Micro events are bounded and may be dropped; the latest full snapshot has its own slot and only a newer snapshot replaces it.
            readonly Queue<string> queue = new Queue<string>();
            string latestPendingSnapshot;
            readonly ManualResetEventSlim signal = new ManualResetEventSlim(false);
            bool closed;

            internal SseClient(TcpClient tcp, NetworkStream stream) {
                Tcp = tcp;
                Stream = stream;
            }

            internal void Enqueue(string payload) {
                lock (gate) {
                    if (closed) return;
                    while (queue.Count >= MaxSseQueueItems) queue.Dequeue();
                    queue.Enqueue(payload);
                    signal.Set();
                }
            }

            internal void EnqueueSnapshot(string payload) {
                lock (gate) {
                    if (closed) return;
                    latestPendingSnapshot = payload;
                    signal.Set();
                }
            }

            internal bool TryTake(int waitMs, out string payload) {
                payload = null;
                try {
                    if (!signal.Wait(waitMs)) return false;
                } catch (ObjectDisposedException) {
                    return false;
                }
                lock (gate) {
                    if (closed) return false;
                    if (latestPendingSnapshot != null) {
                        payload = latestPendingSnapshot;
                        latestPendingSnapshot = null;
                    } else if (queue.Count > 0) {
                        payload = queue.Dequeue();
                    }
                    if (queue.Count == 0 && latestPendingSnapshot == null) {
                        try { signal.Reset(); } catch (ObjectDisposedException) { return false; }
                    }
                    return payload != null;
                }
            }

            internal bool IsClosed { get { lock (gate) return closed; } }

            internal void Close() {
                lock (gate) {
                    if (closed) return;
                    closed = true;
                    queue.Clear();
                    latestPendingSnapshot = null;
                    signal.Set();
                }
                try { Stream.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("local_api", "sse_stream_dispose:" + ex.GetType().Name); }
                try { Tcp.Close(); } catch (Exception ex) { SafeDiagnostic.Transition("local_api", "sse_tcp_close:" + ex.GetType().Name); }
            }

            public void Dispose() {
                Close();
                signal.Dispose();
            }
        }

        readonly object stateGate = new object();
        readonly string sessionFilePath;
        readonly List<SseClient> sseClients = new List<SseClient>();
        internal Func<string, byte[]> DeviceImageProvider;
        internal Func<string, string> DeviceImagePathProvider;
        // Returns true once the main app has queued the action; volume is set only for set_volume.
        internal Func<string, int?, bool> AudioActionHandler;
        // Preferred over AudioActionHandler. The callback re-checks that the permission this request was accepted under still stands,
        // and must be called on the thread that performs the write.
        internal Func<string, int?, Func<bool>, bool> GuardedAudioActionHandler;
        // Process-wide, so epochs and snapshot numbers never run backwards when the server is restarted.
        static long lastAudioPermissionEpoch;
        static long lastSnapshotSequence;
        volatile TcpListener listener;
        Thread acceptThread;
        string sessionToken;
        string audioControlToken;
        bool audioControlEnabled;
        long audioPermissionEpoch;
        // Set when the token on disk may no longer match memory, so the next settings pass writes the file again.
        bool sessionFileStale;
        byte[] sessionTicketSecret;
        bool hasSnapshot;
        string currentSnapshotJson = "{\"schema\":1,\"generatedAtUtc\":\"\",\"appVersion\":\"\",\"deviceCount\":0,\"devices\":[]}";
        string currentDevicesJson = "[]";
        string currentSnapshotKey = "[]|";
        int activeConnections;
        volatile int listeningPort;
        volatile bool running;
        volatile bool disposed;

        internal LocalApiServer(string sessionFilePath) {
            this.sessionFilePath = sessionFilePath;
        }

        internal bool IsRunning { get { return running && !disposed; } }
        internal int Port { get { return listeningPort; } }
        internal string SessionFilePath { get { return sessionFilePath; } }
        internal bool AudioControlEnabled { get { lock (stateGate) return audioControlEnabled; } }
        internal long AudioPermissionEpoch { get { lock (stateGate) return audioPermissionEpoch; } }

        internal bool IsAudioPermissionCurrent(long epoch) {
            lock (stateGate) return running && !disposed && audioControlEnabled && audioPermissionEpoch == epoch;
        }

        void AdvanceAudioPermissionEpoch() {
            audioPermissionEpoch = Interlocked.Increment(ref lastAudioPermissionEpoch);
        }

        static string GenerateDistinctToken(string other) {
            string candidate = GenerateToken();
            while (String.Equals(candidate, other, StringComparison.Ordinal)) {
                candidate = GenerateToken();
            }
            return candidate;
        }

        internal void Start(int requestedPort) {
            Start(requestedPort, false);
        }

        internal void Start(int requestedPort, bool enableAudioControl) {
            lock (stateGate) {
                if (disposed || running) return;
                int port = (requestedPort >= 1024 && requestedPort <= 65535) ? requestedPort : 0;
                sessionToken = GenerateToken();
                audioControlEnabled = enableAudioControl;
                audioControlToken = enableAudioControl ? GenerateDistinctToken(sessionToken) : null;
                AdvanceAudioPermissionEpoch();
                sessionFileStale = false;
                sessionTicketSecret = GenerateSecretBytes(32);
                var tcp = new TcpListener(IPAddress.Loopback, port);
                tcp.Start(16);
                try {
                    listeningPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
                    WriteProtectedSessionFile(sessionFilePath, listeningPort, sessionToken, audioControlToken);
                } catch {
                    try { tcp.Stop(); } catch (Exception ex) { SafeDiagnostic.Transition("local_api", "start_rollback_stop:" + ex.GetType().Name); }
                    listeningPort = 0;
                    sessionToken = null;
                    audioControlToken = null;
                    audioControlEnabled = false;
                    AdvanceAudioPermissionEpoch();
                    sessionTicketSecret = null;
                    throw;
                }
                listener = tcp;
                running = true;
                var boundListener = tcp;
                acceptThread = new Thread((ThreadStart)delegate { AcceptLoop(boundListener); }) { IsBackground = true, Name = "MyFinderLocalApiAccept" };
                acceptThread.Start();
            }
        }

        internal void SetAudioControlEnabled(bool enabled) {
            lock (stateGate) {
                if (disposed || !running) return;
                if (audioControlEnabled == enabled && !sessionFileStale) return;
                if (!enabled) {
                    // Revocation takes effect in memory first and is never rolled back; a failed write only leaves a dead token on disk.
                    if (audioControlEnabled) AdvanceAudioPermissionEpoch();
                    audioControlEnabled = false;
                    audioControlToken = null;
                    sessionFileStale = true;
                    WriteProtectedSessionFile(sessionFilePath, listeningPort, sessionToken, null);
                    sessionFileStale = false;
                    return;
                }
                // A grant is the reverse: it only takes effect once the token has reached the session file.
                string nextToken = audioControlEnabled ? audioControlToken : GenerateDistinctToken(sessionToken);
                sessionFileStale = true;
                WriteProtectedSessionFile(sessionFilePath, listeningPort, sessionToken, nextToken);
                sessionFileStale = false;
                if (audioControlEnabled) return;
                audioControlToken = nextToken;
                audioControlEnabled = true;
                AdvanceAudioPermissionEpoch();
            }
        }

        internal void UpdateSnapshot(string snapshotJson, string devicesJson, string visualPrefsJson = null) {
            if (String.IsNullOrEmpty(snapshotJson)) return;
            string normalizedDevices = String.IsNullOrEmpty(devicesJson) ? "[]" : devicesJson;
            string nextKey = normalizedDevices + "|" + (visualPrefsJson ?? "");
            lock (stateGate) {
                if (hasSnapshot && currentSnapshotKey == nextKey) return;
                hasSnapshot = true;
                snapshotJson = WithSnapshotSequence(snapshotJson, Interlocked.Increment(ref lastSnapshotSequence));
                currentSnapshotJson = snapshotJson;
                currentDevicesJson = normalizedDevices;
                currentSnapshotKey = nextKey;
                if (!running || sseClients.Count == 0) return;
                string frame = FormatSseFrame("snapshot", snapshotJson);
                for (int i = 0; i < sseClients.Count; i++) sseClients[i].EnqueueSnapshot(frame);
            }
        }

        // Adds the number as the first member, so the caller's JSON does not have to be parsed again.
        internal static string WithSnapshotSequence(string snapshotJson, long sequence) {
            if (String.IsNullOrEmpty(snapshotJson) || snapshotJson[0] != '{') return snapshotJson;
            string rest = snapshotJson.Substring(1);
            return "{\"snapshotSeq\":" + sequence.ToString(CultureInfo.InvariantCulture) + (rest.TrimStart().StartsWith("}", StringComparison.Ordinal) ? "" : ",") + rest;
        }

        internal void BroadcastMicroEvent(string eventJson) {
            if (String.IsNullOrEmpty(eventJson)) return;
            lock (stateGate) {
                if (!running || sseClients.Count == 0) return;
                string frame = FormatSseFrame("micro_event", eventJson);
                for (int i = 0; i < sseClients.Count; i++) sseClients[i].Enqueue(frame);
            }
        }

        internal static string FormatSseFrame(string eventName, string payload) {
            string safeEvent = SanitizeSseLine(eventName);
            string safeData = SanitizeSseLine(payload);
            return "event: " + safeEvent + "\ndata: " + safeData + "\n\n";
        }

        static string SanitizeSseLine(string value) {
            if (String.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++) {
                char c = value[i];
                if (c == '\r' || c == '\n') {
                    sb.Append(' ');
                } else if (Char.IsHighSurrogate(c)) {
                    if (i + 1 < value.Length && Char.IsLowSurrogate(value[i + 1])) {
                        sb.Append(c);
                        sb.Append(value[++i]);
                    } else {
                        sb.Append('\uFFFD');
                    }
                } else if (Char.IsLowSurrogate(c)) {
                    sb.Append('\uFFFD');
                } else {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        internal void Stop() {
            TcpListener tcp;
            Thread thread;
            List<SseClient> clients;
            lock (stateGate) {
                if (!running) {
                    TryDeleteSessionFile(sessionFilePath);
                    return;
                }
                running = false;
                tcp = listener;
                listener = null;
                thread = acceptThread;
                acceptThread = null;
                listeningPort = 0;
                sessionToken = null;
                audioControlToken = null;
                audioControlEnabled = false;
                AdvanceAudioPermissionEpoch();
                sessionTicketSecret = null;
                clients = new List<SseClient>(sseClients);
                sseClients.Clear();
            }
            try { if (tcp != null) tcp.Stop(); } catch (Exception ex) { SafeDiagnostic.Transition("local_api", "stop_listener:" + ex.GetType().Name); }
            for (int i = 0; i < clients.Count; i++) clients[i].Close();
            if (thread != null && thread != Thread.CurrentThread) {
                try { thread.Join(200); } catch (Exception ex) { SafeDiagnostic.Transition("local_api", "join_accept:" + ex.GetType().Name); }
            }
            TryDeleteSessionFile(sessionFilePath);
        }

        public void Dispose() {
            if (disposed) return;
            disposed = true;
            Stop();
        }

        static byte[] GenerateSecretBytes(int length) {
            byte[] bytes = new byte[length];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(bytes);
            return bytes;
        }

        internal static string NormalizeSupporterTier(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return "free";
            string t = raw.Trim().ToLowerInvariant();
            if (t == "founder" || t == "coffee" || t == "supporter" || t == "trial") return t;
            return "free";
        }

        internal static int TierRank(string tier) {
            string norm = NormalizeSupporterTier(tier);
            if (norm == "founder") return 3;
            if (norm == "coffee") return 2;
            if (norm == "supporter") return 1;
            return 0;
        }

        internal string IssueMemorySupporterTicket(string tier, long expiresAtUnix, int pid) {
            string normTier = NormalizeSupporterTier(tier);
            if (normTier == "free") return "";
            byte[] secret;
            lock (stateGate) {
                secret = sessionTicketSecret;
            }
            if (secret == null || secret.Length == 0) return "";
            return ComputeSupporterTicketHmac(secret, normTier, expiresAtUnix, pid);
        }

        internal bool VerifyMemorySupporterTicket(string tier, long expiresAtUnix, int pid, string ticket) {
            if (String.IsNullOrWhiteSpace(ticket)) return false;
            string expected = IssueMemorySupporterTicket(tier, expiresAtUnix, pid);
            return !String.IsNullOrEmpty(expected) && ConstantTimeEquals(expected, ticket.Trim());
        }

        static string ComputeSupporterTicketHmac(byte[] secret, string tier, long expiresAtUnix, int pid) {
            string payload = "v1|" + tier + "|" + expiresAtUnix.ToString(CultureInfo.InvariantCulture) + "|" + pid.ToString(CultureInfo.InvariantCulture);
            using (var hmac = new HMACSHA256(secret)) {
                byte[] hash = hmac.ComputeHash(Utf8NoBom.GetBytes(payload));
                var sb = new StringBuilder(32);
                for (int i = 0; i < 16 && i < hash.Length; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        static string GenerateToken() {
            byte[] bytes = GenerateSecretBytes(32);
            var sb = new StringBuilder(64);
            for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        internal static bool ConstantTimeEquals(string a, string b) {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        static void EnsureSafeSessionLeaf(string fullPath) {
            // Check only the target leaf itself (not ancestor directories) so users who moved
            // AppData behind an NTFS junction can still use the local API (Red Line 2).
            FileAttributes attrs;
            try {
                attrs = File.GetAttributes(fullPath);
            } catch (FileNotFoundException) {
                return;
            } catch (DirectoryNotFoundException) {
                return;
            }
            if ((attrs & FileAttributes.Directory) != 0) {
                throw new InvalidDataException("Session file path cannot be a directory.");
            }
            if ((attrs & FileAttributes.ReparsePoint) != 0 && !AdaptationEvidence.IsCloudPlaceholderReparsePoint(fullPath)) {
                throw new InvalidDataException("Linked session file paths are not supported.");
            }
        }

        // Diagnostic only. Red Line 2 forbids rejecting a path because an ancestor is a junction, so this
        // never blocks a write. It tells support where api-session.json (which holds the API token) lands.
        // Returns plain, linked, sync, linked_sync, or unknown.
        internal static string SessionLocationState(string fullPath) {
            string dir = Path.GetDirectoryName(Path.GetFullPath(fullPath));
            if (String.IsNullOrEmpty(dir)) return "unknown";
            string final = FinalDirectoryPath(dir);
            if (final == null) return "unknown";
            bool linked = !String.Equals(TrimSessionSeparators(final), TrimSessionSeparators(dir), StringComparison.OrdinalIgnoreCase);
            bool sync = IsUnderSyncRoot(final);
            if (linked && sync) return "linked_sync";
            if (sync) return "sync";
            return linked ? "linked" : "plain";
        }

        static string TrimSessionSeparators(string path) {
            return (path ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        static bool IsUnderSyncRoot(string path) {
            string target = TrimSessionSeparators(path);
            foreach (string name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }) {
                string root = Environment.GetEnvironmentVariable(name);
                if (String.IsNullOrWhiteSpace(root)) continue;
                root = TrimSessionSeparators(Path.GetFullPath(root));
                if (target.Equals(root, StringComparison.OrdinalIgnoreCase)) return true;
                if (target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // Resolves the directory through junction or symlink ancestors. Returns null when it cannot be resolved.
        static string FinalDirectoryPath(string dir) {
            IntPtr handle = SessionInvalidHandle;
            try {
                handle = CreateFileW(dir, 0, SessionFileShareAll, IntPtr.Zero, SessionFileOpenExisting, SessionFileBackupSemantics, IntPtr.Zero);
                if (handle == SessionInvalidHandle) return null;
                var sb = new StringBuilder(1024);
                uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
                if (len == 0 || len >= sb.Capacity) return null;
                string final = sb.ToString(0, (int)len);
                if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) final = final.Substring(4);
                return final;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("local_api", "session_location_err:" + ex.GetType().Name);
                return null;
            } finally {
                if (handle != SessionInvalidHandle && handle != IntPtr.Zero) CloseHandle(handle);
            }
        }

        internal static void WriteProtectedSessionFile(string path, int port, string token, string audioToken = null) {
            if (String.IsNullOrWhiteSpace(path)) throw new ArgumentException("Session file path is required.", "path");
            string fullPath = Path.GetFullPath(path);
            SafeDiagnostic.Transition("local_api", "session_location:" + SessionLocationState(fullPath));
            EnsureSafeSessionLeaf(fullPath);
            string dir = Path.GetDirectoryName(fullPath);
            string stagingDir = !String.IsNullOrEmpty(dir) ? dir : Path.GetPathRoot(fullPath);
            if (String.IsNullOrEmpty(stagingDir)) throw new InvalidDataException("Cannot resolve staging directory for session file.");
            if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            EnsureSafeSessionLeaf(fullPath);

            var security = new FileSecurity();
            security.SetAccessRuleProtection(true, false);
            using (var identity = WindowsIdentity.GetCurrent()) {
                var user = identity != null ? identity.User : null;
                if (user == null) throw new InvalidOperationException("Cannot resolve current Windows user SID.");
                security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            }

            string audioField = !String.IsNullOrEmpty(audioToken)
                ? ",\"audioToken\":\"" + EscapeJson(audioToken) + "\""
                : "";
            string json = "{"
                + "\"schema\":1,"
                + "\"host\":\"127.0.0.1\","
                + "\"port\":" + port.ToString(CultureInfo.InvariantCulture) + ","
                + "\"rpcUrl\":\"http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/rpc\","
                + "\"eventsUrl\":\"http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/events\","
                + "\"token\":\"" + EscapeJson(token) + "\""
                + audioField + ","
                + "\"pid\":" + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) + ","
                + "\"startedAtUtc\":\"" + DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) + "\""
                + "}";
            byte[] data = Utf8NoBom.GetBytes(json);

            // Create a unique staging file with restricted ACL BEFORE writing any secret bytes,
            // then atomically swap into place so concurrent readers never observe missing or partial JSON.
            string temp = Path.Combine(stagingDir, ".api-session-" + Guid.NewGuid().ToString("N") + ".tmp");
            try {
                using (var fs = File.Create(temp, 4096, FileOptions.None, security)) {
                    fs.Write(data, 0, data.Length);
                    fs.Flush(true);
                }
                EnsureSafeSessionLeaf(fullPath);
                AtomicText.ReplaceFile(temp, fullPath);
            } finally {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (IOException ex) { SafeDiagnostic.Transition("local_api", "cleanup_session_tmp:" + ex.GetType().Name); }
                catch (UnauthorizedAccessException ex) { SafeDiagnostic.Transition("local_api", "cleanup_session_tmp:" + ex.GetType().Name); }
            }
        }

        static void TryDeleteSessionFile(string path) {
            try {
                if (String.IsNullOrEmpty(path) || !File.Exists(path)) return;
                FileAttributes attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.Directory) != 0) return;
                if ((attrs & FileAttributes.ReparsePoint) != 0 && !AdaptationEvidence.IsCloudPlaceholderReparsePoint(path)) return;
                File.Delete(path);
            }
            catch (IOException ex) { SafeDiagnostic.Transition("local_api", "remove_session:" + ex.GetType().Name); }
            catch (UnauthorizedAccessException ex) { SafeDiagnostic.Transition("local_api", "remove_session:" + ex.GetType().Name); }
        }

        void AcceptLoop(TcpListener tcp) {
            while (running && !disposed && ReferenceEquals(listener, tcp)) {
                TcpClient client = null;
                try {
                    if (tcp == null) break;
                    client = tcp.AcceptTcpClient();
                } catch (SocketException) {
                    if (!running || disposed || !ReferenceEquals(listener, tcp)) break;
                    continue;
                } catch (ObjectDisposedException) {
                    break;
                } catch (InvalidOperationException) {
                    break;
                }

                if (Interlocked.Increment(ref activeConnections) > MaxConcurrentConnections) {
                    Interlocked.Decrement(ref activeConnections);
                    try { client.Close(); } catch (Exception ex) { SafeDiagnostic.Transition("local_api", "reject_close:" + ex.GetType().Name); }
                    continue;
                }

                var captured = client;
                try {
                    ThreadPool.QueueUserWorkItem(delegate { HandleClient(captured); });
                } catch (Exception ex) {
                    Interlocked.Decrement(ref activeConnections);
                    SafeDiagnostic.Transition("local_api", "queue_client:" + ex.GetType().Name);
                    try { captured.Close(); } catch (Exception closeEx) { SafeDiagnostic.Transition("local_api", "queue_close:" + closeEx.GetType().Name); }
                }
            }
        }

        void HandleClient(TcpClient client) {
            bool keepOpenForSse = false;
            try {
                client.NoDelay = true;
                var stream = client.GetStream();
                stream.ReadTimeout = ReadTimeoutMs;
                stream.WriteTimeout = ReadTimeoutMs;

                string method, target;
                Dictionary<string, string> headers;
                byte[] body;
                string parseError;
                if (!ReadHttpRequest(stream, out method, out target, out headers, out body, out parseError)) {
                    if (parseError != "eof") {
                        int errCode = parseError == "body_too_large" ? 413 : parseError == "request_timeout" ? 408 : 400;
                        WriteHttpResponse(stream, errCode, "application/json; charset=utf-8", "{\"error\":\"" + (parseError ?? "bad_request") + "\"}");
                    }
                    return;
                }

                if (target.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) {
                    HandleCompanionApi(stream, method, target, headers, body);
                    return;
                }

                // Reject missing or non-loopback Host header (DNS rebinding defense).
                string hostHeader;
                int activePort;
                lock (stateGate) activePort = listeningPort;
                if (!headers.TryGetValue("host", out hostHeader) || !IsAllowedHost(hostHeader, activePort)) {
                    WriteHttpResponse(stream, 400, "application/json; charset=utf-8", "{\"error\":\"invalid_host\"}");
                    return;
                }

                // Reject any cross-origin browser request immediately.
                if (headers.ContainsKey("origin")) {
                    WriteHttpResponse(stream, 403, "application/json; charset=utf-8", "{\"error\":\"origin_forbidden\"}");
                    return;
                }

                // Reject query-string tokens to prevent leakage in logs/history.
                if (target.IndexOf('?') >= 0) {
                    string query = target.Substring(target.IndexOf('?') + 1).ToLowerInvariant();
                    if (query.Contains("token=") || query.Contains("auth=") || query.Contains("key=")) {
                        WriteHttpResponse(stream, 400, "application/json; charset=utf-8", "{\"error\":\"query_token_forbidden\"}");
                        return;
                    }
                }

                string pathOnly = target.IndexOf('?') >= 0 ? target.Substring(0, target.IndexOf('?')) : target;
                string expectedToken;
                lock (stateGate) expectedToken = sessionToken;

                string authHeader;
                if (!headers.TryGetValue("authorization", out authHeader) ||
                    !authHeader.StartsWith("Bearer ", StringComparison.Ordinal) ||
                    !ConstantTimeEquals(authHeader.Substring(7).Trim(), expectedToken)) {
                    WriteHttpResponse(stream, 401, "application/json; charset=utf-8", "{\"error\":\"unauthorized\"}");
                    return;
                }

                if (method == "POST" && pathOnly == "/rpc") {
                    string reply = HandleJsonRpc(body);
                    WriteHttpResponse(stream, 200, "application/json; charset=utf-8", reply);
                    return;
                }

                if (method == "GET" && pathOnly == "/events") {
                    keepOpenForSse = StartSseClient(client, stream);
                    return;
                }

                if (method == "GET" && pathOnly == "/v1/device-image") {
                    byte[] pngBytes = null;
                    string idParam = ExtractQueryParam(target, "id");
                    var provider = DeviceImageProvider;
                    if (provider != null && !String.IsNullOrEmpty(idParam) && idParam.Length <= 256) {
                        try { pngBytes = provider(idParam); }
                        catch (Exception ex) { SafeDiagnostic.Transition("local_api", "device_img_err:" + ex.GetType().Name); pngBytes = null; }
                    }
                    if (pngBytes == null || pngBytes.Length == 0 || pngBytes.Length > 262144) {
                        WriteHttpResponse(stream, 404, "application/json; charset=utf-8", "{\"error\":\"not_found\"}");
                    } else {
                        WriteHttpBinaryResponse(stream, 200, "image/png", pngBytes);
                    }
                    return;
                }

                WriteHttpResponse(stream, 404, "application/json; charset=utf-8", "{\"error\":\"not_found\"}");
            } catch (Exception ex) {
                // Never leak internal exceptions or stack traces over the socket.
                SafeDiagnostic.Transition("local_api", "client_error:" + ex.GetType().Name);
            } finally {
                if (!keepOpenForSse) {
                    try { client.Client.Shutdown(SocketShutdown.Send); } catch (Exception ex) { SafeDiagnostic.Transition("local_api", "socket_shutdown:" + ex.GetType().Name); }
                    try {
                        if (client.Available > 0) {
                            var ns = client.GetStream();
                            ns.ReadTimeout = 50;
                            byte[] drain = new byte[512];
                            ns.Read(drain, 0, Math.Min(drain.Length, client.Available));
                        }
                    } catch (Exception ex) { SafeDiagnostic.Transition("local_api", "handle_client:" + ex.GetType().Name); }
                    try { client.Close(); } catch (Exception ex) { SafeDiagnostic.Transition("local_api", "client_close:" + ex.GetType().Name); }
                }
                Interlocked.Decrement(ref activeConnections);
            }
        }

        static void WriteJsonError(NetworkStream stream, int status, string code) {
            WriteHttpResponse(stream, status, "application/json; charset=utf-8", "{\"error\":\"" + code + "\"}");
        }

        void HandleCompanionApi(NetworkStream stream, string method, string target, Dictionary<string, string> headers, byte[] body) {
            string expectedToken;
            string expectedAudioToken;
            bool audioEnabled;
            long audioEpoch;
            int activePort;
            lock (stateGate) {
                expectedToken = sessionToken;
                expectedAudioToken = audioControlToken;
                audioEnabled = audioControlEnabled;
                audioEpoch = audioPermissionEpoch;
                activePort = listeningPort;
            }
            string host, auth;
            if (!headers.TryGetValue("host", out host) || !IsStrictLoopbackHost(host, activePort)) { WriteJsonError(stream, 403, "invalid_host"); return; }
            if (headers.ContainsKey("origin") || headers.ContainsKey("referer")) { WriteJsonError(stream, 403, "browser_forbidden"); return; }
            if (!headers.TryGetValue("authorization", out auth) || !auth.StartsWith("Bearer ", StringComparison.Ordinal)) { WriteJsonError(stream, 401, "unauthorized"); return; }
            string bearer = auth.Substring(7).Trim();

            int q = target.IndexOf('?');
            string path = q >= 0 ? target.Substring(0, q) : target;

            if (path == AudioActionPath) {
                // Read-only session token is ALWAYS forbidden on state-changing audio actions, and disabled audio control returns 403.
                if (ConstantTimeEquals(bearer, expectedToken)) { WriteJsonError(stream, 403, "audio_control_forbidden"); return; }
                if (!audioEnabled || String.IsNullOrEmpty(expectedAudioToken)) { WriteJsonError(stream, 403, "audio_control_disabled"); return; }
                if (!ConstantTimeEquals(bearer, expectedAudioToken)) { WriteJsonError(stream, 401, "unauthorized"); return; }
                if (method != "POST") { WriteJsonError(stream, 405, "method_not_allowed"); return; }
                if (q >= 0) { WriteJsonError(stream, 400, "query_forbidden"); return; }
                string contentType;
                if (!headers.TryGetValue("content-type", out contentType)
                    || !String.Equals(contentType.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase)) { WriteJsonError(stream, 415, "content_type_required"); return; }
                if (body.Length > MaxAudioActionBodyBytes) { WriteJsonError(stream, 413, "body_too_large"); return; }

                string action, error;
                int? volume;
                if (!TryParseAudioAction(body, out action, out volume, out error)) { WriteJsonError(stream, 400, error); return; }
                var guarded = GuardedAudioActionHandler;
                var handler = AudioActionHandler;
                bool done = guarded != null
                    ? guarded(action, volume, delegate { return IsAudioPermissionCurrent(audioEpoch); })
                    : handler != null && IsAudioPermissionCurrent(audioEpoch) && handler(action, volume);
                if (!done) {
                    if (IsAudioPermissionCurrent(audioEpoch)) WriteJsonError(stream, 503, "audio_unavailable");
                    else WriteJsonError(stream, 403, "audio_control_disabled");
                    return;
                }
                WriteHttpResponse(stream, 200, "application/json; charset=utf-8", "{\"ok\":true,\"action\":\"" + action + "\"}");
                return;
            }

            if (!ConstantTimeEquals(bearer, expectedToken)) { WriteJsonError(stream, 401, "unauthorized"); return; }

            if (path == DeviceImagePathPath) {
                if (method != "GET") { WriteJsonError(stream, 405, "method_not_allowed"); return; }
                string id = ExtractQueryParam(target, "id");
                var provider = DeviceImagePathProvider;
                string file = provider != null && !String.IsNullOrEmpty(id) && id.Length <= 256 ? provider(id) : null;
                if (String.IsNullOrEmpty(file) || file.StartsWith(@"\\", StringComparison.Ordinal)) WriteJsonError(stream, 404, "not_found");
                else WriteHttpResponse(stream, 200, "application/json; charset=utf-8", "{\"path\":\"" + EscapeJson(file) + "\"}");
                return;
            }

            if (path == VerifyTicketPath) {
                if (method != "POST") { WriteJsonError(stream, 405, "method_not_allowed"); return; }
                if (q >= 0) { WriteJsonError(stream, 400, "query_forbidden"); return; }
                string contentType;
                if (!headers.TryGetValue("content-type", out contentType)
                    || !String.Equals(contentType.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase)) { WriteJsonError(stream, 415, "content_type_required"); return; }
                if (body.Length > MaxAudioActionBodyBytes) { WriteJsonError(stream, 413, "body_too_large"); return; }
                string tier, ticket, parseErr;
                long expiresAtUnix;
                DateTime expiresUtc;
                int pid;
                if (!TryParseVerifyTicket(body, out tier, out expiresAtUnix, out expiresUtc, out pid, out ticket, out parseErr)) {
                    WriteJsonError(stream, 400, parseErr);
                    return;
                }
                bool valid = pid > 0
                    && DateTime.UtcNow <= expiresUtc
                    && VerifyMemorySupporterTicket(tier, expiresAtUnix, pid, ticket);
                WriteHttpResponse(stream, 200, "application/json; charset=utf-8", valid ? "{\"valid\":true}" : "{\"valid\":false}");
                return;
            }

            WriteJsonError(stream, 404, "not_found");
        }

        static readonly DateTime UnixEpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        internal static bool TryParseVerifyTicket(byte[] body, out string tier, out long expiresAtUnix, out DateTime expiresUtc, out int pid, out string ticket, out string error) {
            tier = null;
            expiresAtUnix = 0;
            expiresUtc = DateTime.MinValue;
            pid = 0;
            ticket = null;
            error = "invalid_json";
            Dictionary<string, object> obj;
            try {
                obj = PackJson.Parse(body) as Dictionary<string, object>;
            } catch (Exception) {
                return false;
            }
            if (obj == null) return false;
            object rawTier, rawTicket, rawPid, rawExpUnix, rawExpUtc;
            tier = obj.TryGetValue("tier", out rawTier) ? rawTier as string : null;
            ticket = obj.TryGetValue("ticket", out rawTicket) ? rawTicket as string : null;
            if (String.IsNullOrWhiteSpace(tier) || String.IsNullOrWhiteSpace(ticket) || ticket.Length > 128) {
                error = "invalid_arguments";
                return false;
            }
            var pidNum = obj.TryGetValue("pid", out rawPid) ? rawPid as PackJson.Number : null;
            if (pidNum == null || !Int32.TryParse(pidNum.Text, NumberStyles.None, CultureInfo.InvariantCulture, out pid) || pid <= 0) {
                error = "invalid_pid";
                return false;
            }
            bool hasUnix = false;
            if (obj.TryGetValue("expiresAtUnix", out rawExpUnix) && rawExpUnix != null) {
                var unixNum = rawExpUnix as PackJson.Number;
                if (unixNum == null || !Int64.TryParse(unixNum.Text, NumberStyles.None, CultureInfo.InvariantCulture, out expiresAtUnix) || expiresAtUnix <= 0) {
                    error = "invalid_expiry";
                    return false;
                }
                hasUnix = true;
            }
            bool hasIso = false;
            string iso = obj.TryGetValue("expiresAtUtc", out rawExpUtc) ? rawExpUtc as string : null;
            if (!String.IsNullOrWhiteSpace(iso)) {
                if (!DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out expiresUtc)) {
                    error = "invalid_expiry";
                    return false;
                }
                hasIso = true;
            }
            if (!hasUnix && !hasIso) {
                error = "invalid_expiry";
                return false;
            }
            if (hasUnix && hasIso) {
                long isoUnix = (long)(expiresUtc - UnixEpochUtc).TotalSeconds;
                if (Math.Abs(isoUnix - expiresAtUnix) > 1) {
                    error = "expiry_mismatch";
                    return false;
                }
            } else if (hasUnix) {
                expiresUtc = UnixEpochUtc.AddSeconds(expiresAtUnix);
            } else {
                expiresAtUnix = (long)(expiresUtc - UnixEpochUtc).TotalSeconds;
            }
            error = null;
            return true;
        }

        internal static bool IsStrictLoopbackHost(string host, int port) {
            if (host == null || port <= 0) return false;
            string suffix = ":" + port.ToString(CultureInfo.InvariantCulture);
            return host == "127.0.0.1" + suffix || host == "[::1]" + suffix;
        }

        internal static bool TryParseAudioAction(byte[] body, out string action, out int? volume, out string error) {
            action = null;
            volume = null;
            error = "invalid_json";
            Dictionary<string, object> obj;
            try {
                obj = PackJson.Parse(body) as Dictionary<string, object>;
            } catch (Exception) {
                return false;
            }
            object raw;
            if (obj == null) return false;
            action = obj.TryGetValue("action", out raw) ? raw as string : null;
            bool isVolume = action == "set_volume";
            if (!isVolume && action != "mute_toggle" && action != "mic_mute_toggle" && action != "output_toggle") { error = "unknown_action"; return false; }
            if (obj.Count != (isVolume ? 2 : 1)) { error = "invalid_arguments"; return false; }
            if (isVolume) {
                object rawVolume;
                int parsed;
                var number = obj.TryGetValue("volume", out rawVolume) ? rawVolume as PackJson.Number : null;
                if (number == null || !Int32.TryParse(number.Text, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) || parsed > 100) { error = "invalid_volume"; return false; }
                volume = parsed;
            }
            error = null;
            return true;
        }

        bool StartSseClient(TcpClient tcp, NetworkStream stream) {
            SseClient sse = null;
            string initial = null;
            lock (stateGate) {
                if (running && sseClients.Count < MaxSseClients) {
                    sse = new SseClient(tcp, stream);
                    sseClients.Add(sse);
                    initial = currentSnapshotJson;
                }
            }
            if (sse == null) {
                WriteHttpResponse(stream, 503, "application/json; charset=utf-8", "{\"error\":\"too_many_subscribers\"}");
                return false;
            }
            // Dedicated lightweight background thread keeps long-lived SSE subscribers
            // off the .NET ThreadPool and isolated from RPC connection slots.
            try {
                var sseThread = new Thread(new ThreadStart(delegate { PumpSseClient(sse, stream, initial); })) {
                    IsBackground = true,
                    Name = "MyFinderLocalApiSse"
                };
                sseThread.Start();
                return true;
            } catch (Exception) {
                lock (stateGate) sseClients.Remove(sse);
                sse.Dispose();
                return false;
            }
        }

        void PumpSseClient(SseClient sse, NetworkStream stream, string initial) {
            try {
                byte[] headerBytes = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: text/event-stream; charset=utf-8\r\n" +
                    "Cache-Control: no-cache, no-store\r\n" +
                    "Connection: keep-alive\r\n" +
                    "X-Content-Type-Options: nosniff\r\n\r\n");
                stream.Write(headerBytes, 0, headerBytes.Length);
                byte[] first = Utf8NoBom.GetBytes(FormatSseFrame("snapshot", initial));
                stream.Write(first, 0, first.Length);
                stream.Flush();

                while (running && !sse.IsClosed) {
                    string next;
                    if (sse.TryTake(15000, out next)) {
                        byte[] bytes = Utf8NoBom.GetBytes(next);
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush();
                    } else if (running && !sse.IsClosed) {
                        byte[] ping = Encoding.ASCII.GetBytes(": keepalive\n\n");
                        stream.Write(ping, 0, ping.Length);
                        stream.Flush();
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("local_api", "sse_loop:" + ex.GetType().Name);
            } finally {
                lock (stateGate) sseClients.Remove(sse);
                sse.Dispose();
            }
        }

        string HandleJsonRpc(byte[] body) {
            if (body == null || body.Length == 0) return JsonRpcError("null", -32700, "Parse error");
            object parsed;
            try {
                parsed = PackJson.Parse(body);
            } catch (Exception) {
                return JsonRpcError("null", -32700, "Parse error");
            }
            var obj = parsed as Dictionary<string, object>;
            if (obj == null) return JsonRpcError("null", -32600, "Invalid Request");

            string idRaw = FormatJsonRpcId(obj);
            object verObj, methodObj;
            if (!obj.TryGetValue("jsonrpc", out verObj) || !(verObj is string) || (string)verObj != "2.0" ||
                !obj.TryGetValue("method", out methodObj) || !(methodObj is string)) {
                return JsonRpcError(idRaw, -32600, "Invalid Request");
            }

            string method = (string)methodObj;
            string snap, devs;
            lock (stateGate) {
                snap = currentSnapshotJson;
                devs = currentDevicesJson;
            }

            if (method == "getSnapshot") {
                return "{\"jsonrpc\":\"2.0\",\"id\":" + idRaw + ",\"result\":" + snap + "}";
            }
            if (method == "listDevices") {
                return "{\"jsonrpc\":\"2.0\",\"id\":" + idRaw + ",\"result\":{\"devices\":" + devs + "}}";
            }
            if (method == "ping") {
                return "{\"jsonrpc\":\"2.0\",\"id\":" + idRaw + ",\"result\":{\"ok\":true,\"schema\":1,\"appVersion\":\"" + EscapeJson(AppRuntime.Version) + "\"}}";
            }
            return JsonRpcError(idRaw, -32601, "Method not found");
        }

        internal static string FormatJsonRpcId(Dictionary<string, object> obj) {
            if (obj == null) return "null";
            object idObj;
            if (!obj.TryGetValue("id", out idObj) || idObj == null) return "null";
            var s = idObj as string;
            if (s != null) {
                string trimmed = s;
                if (s.Length > 64) {
                    int len = 64;
                    if (Char.IsHighSurrogate(s[len - 1])) len--;
                    trimmed = s.Substring(0, len);
                }
                return "\"" + EscapeJson(trimmed) + "\"";
            }
            var num = idObj as PackJson.Number;
            if (num != null && !String.IsNullOrEmpty(num.Text) && num.Text.Length <= 64) return num.Text;
            return "null";
        }

        static string JsonRpcError(string idRaw, int code, string message) {
            return "{\"jsonrpc\":\"2.0\",\"id\":" + idRaw + ",\"error\":{\"code\":" + code.ToString(CultureInfo.InvariantCulture) + ",\"message\":\"" + EscapeJson(message) + "\"}}";
        }

        internal static bool IsAllowedHost(string host, int port) {
            if (String.IsNullOrEmpty(host)) return false;
            string h = host.Trim().ToLowerInvariant();
            if (h == "127.0.0.1" || h == "localhost") return true;
            if (port > 0) {
                string suffix = ":" + port.ToString(CultureInfo.InvariantCulture);
                if (h == "127.0.0.1" + suffix || h == "localhost" + suffix) return true;
            }
            return false;
        }

        static bool IsValidHeaderName(string name) {
            if (String.IsNullOrEmpty(name)) return false;
            for (int i = 0; i < name.Length; i++) {
                char c = name[i];
                if (c <= 0x20 || c >= 0x7F || c == ':') return false;
            }
            return true;
        }

        static bool ReadHttpRequest(NetworkStream stream, out string method, out string target, out Dictionary<string, string> headers, out byte[] body, out string error) {
            method = null; target = null; headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); body = new byte[0]; error = null;
            var duplicates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Enforce an absolute total deadline across headers + body (prevents Slowloris)
            // and buffer header reads to avoid per-byte kernel recv() syscalls.
            var deadline = Stopwatch.StartNew();
            byte[] readBuf = new byte[4096];
            int bufPos = 0, bufLen = 0;
            Func<int> readNextByte = delegate {
                if (bufPos < bufLen) return readBuf[bufPos++];
                int remaining = ReadTimeoutMs - (int)deadline.ElapsedMilliseconds;
                if (remaining <= 0) return -2;
                stream.ReadTimeout = remaining;
                bufPos = 0;
                bufLen = stream.Read(readBuf, 0, readBuf.Length);
                if (bufLen <= 0) return -1;
                return readBuf[bufPos++];
            };
            using (var headerBuf = new MemoryStream()) {
                int matched = 0;
                while (headerBuf.Length < MaxHeaderBytes) {
                    int b = readNextByte();
                    if (b == -2) { error = "request_timeout"; return false; }
                    if (b < 0) { error = "eof"; return false; }
                    headerBuf.WriteByte((byte)b);
                    if ((matched == 0 || matched == 2) && b == '\r') matched++;
                    else if ((matched == 1 || matched == 3) && b == '\n') matched++;
                    else matched = b == '\r' ? 1 : 0;
                    if (matched == 4) break;
                }
                if (matched != 4) { error = "header_too_large"; return false; }
                string headerText = Encoding.ASCII.GetString(headerBuf.ToArray(), 0, (int)headerBuf.Length - 4);
                string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                if (lines.Length == 0) { error = "empty_request"; return false; }
                string[] req = lines[0].Split(' ');
                if (req.Length != 3 || !req[1].StartsWith("/", StringComparison.Ordinal)
                    || (req[2] != "HTTP/1.1" && req[2] != "HTTP/1.0")) { error = "bad_request_line"; return false; }
                for (int i = 0; i < req[1].Length; i++) {
                    char c = req[1][i];
                    if (c < 0x21 || c == 0x7F) { error = "bad_request_line"; return false; }
                }
                method = req[0];
                target = req[1];
                for (int i = 1; i < lines.Length; i++) {
                    string line = lines[i];
                    if (line.Length == 0) { error = "bad_header"; return false; }
                    if (line[0] == ' ' || line[0] == '\t') { error = "obs_fold_forbidden"; return false; }
                    int colon = line.IndexOf(':');
                    if (colon <= 0) { error = "bad_header"; return false; }
                    string k = line.Substring(0, colon);
                    if (!IsValidHeaderName(k)) { error = "bad_header"; return false; }
                    string v = line.Substring(colon + 1).Trim();
                    if (headers.ContainsKey(k)) duplicates.Add(k);
                    headers[k] = v;
                }
            }

            if (headers.ContainsKey("transfer-encoding")) { error = "transfer_encoding_forbidden"; return false; }
            if (duplicates.Contains("host")) { error = "duplicate_host"; return false; }
            if (duplicates.Contains("content-length")) { error = "duplicate_content_length"; return false; }
            if (duplicates.Contains("authorization")) { error = "duplicate_authorization"; return false; }

            int contentLength = 0;
            string cl;
            if (headers.TryGetValue("content-length", out cl)) {
                if (!Int32.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out contentLength) || contentLength < 0) {
                    error = "invalid_content_length";
                    return false;
                }
                if (contentLength > MaxBodyBytes) {
                    error = "body_too_large";
                    return false;
                }
            }

            if (contentLength > 0) {
                body = new byte[contentLength];
                int offset = 0;
                int buffered = bufLen - bufPos;
                if (buffered > 0) {
                    int take = Math.Min(buffered, contentLength);
                    Buffer.BlockCopy(readBuf, bufPos, body, 0, take);
                    bufPos += take;
                    offset += take;
                }
                while (offset < contentLength) {
                    int remaining = ReadTimeoutMs - (int)deadline.ElapsedMilliseconds;
                    if (remaining <= 0) { error = "request_timeout"; return false; }
                    stream.ReadTimeout = remaining;
                    int read = stream.Read(body, offset, contentLength - offset);
                    if (read <= 0) { error = "truncated_body"; return false; }
                    offset += read;
                }
            }
            return true;
        }

        static string ExtractQueryParam(string target, string key) {
            if (String.IsNullOrEmpty(target) || String.IsNullOrEmpty(key)) return null;
            int q = target.IndexOf('?');
            if (q < 0 || q + 1 >= target.Length) return null;
            string[] pairs = target.Substring(q + 1).Split('&');
            for (int i = 0; i < pairs.Length; i++) {
                string p = pairs[i];
                int eq = p.IndexOf('=');
                if (eq <= 0) continue;
                if (String.Equals(p.Substring(0, eq), key, StringComparison.Ordinal)) {
                    try { return Uri.UnescapeDataString(p.Substring(eq + 1).Replace('+', ' ')); }
                    catch (UriFormatException) { return null; }
                }
            }
            return null;
        }

        static void WriteHttpBinaryResponse(NetworkStream stream, int statusCode, string contentType, byte[] body) {
            string reason = statusCode == 200 ? "OK" : "Not Found";
            int len = body != null ? body.Length : 0;
            string head = "HTTP/1.1 " + statusCode.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\n"
                + "Content-Type: " + contentType + "\r\n"
                + "Content-Length: " + len.ToString(CultureInfo.InvariantCulture) + "\r\n"
                + "Cache-Control: private, max-age=30\r\n"
                + "X-Content-Type-Options: nosniff\r\n"
                + "Connection: close\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            stream.Write(headBytes, 0, headBytes.Length);
            if (len > 0) stream.Write(body, 0, len);
            stream.Flush();
        }

        static void WriteHttpResponse(NetworkStream stream, int statusCode, string contentType, string bodyText) {
            string reason = statusCode == 200 ? "OK" : statusCode == 400 ? "Bad Request" : statusCode == 401 ? "Unauthorized" : statusCode == 403 ? "Forbidden" : statusCode == 404 ? "Not Found" : statusCode == 405 ? "Method Not Allowed" : statusCode == 408 ? "Request Timeout" : statusCode == 413 ? "Payload Too Large" : statusCode == 415 ? "Unsupported Media Type" : "Service Unavailable";
            byte[] body = Utf8NoBom.GetBytes(bodyText ?? "");
            string head = "HTTP/1.1 " + statusCode.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\n"
                + "Content-Type: " + contentType + "\r\n"
                + "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n"
                + "Cache-Control: no-store\r\n"
                + "X-Content-Type-Options: nosniff\r\n"
                + "Connection: close\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            stream.Write(headBytes, 0, headBytes.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        internal static string EscapeJson(string value) {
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
                else if (Char.IsHighSurrogate(c)) {
                    if (i + 1 < value.Length && Char.IsLowSurrogate(value[i + 1])) {
                        sb.Append(c);
                        sb.Append(value[++i]);
                    } else {
                        sb.Append('\uFFFD');
                    }
                } else if (Char.IsLowSurrogate(c)) {
                    sb.Append('\uFFFD');
                } else sb.Append(c);
            }
            return sb.ToString();
        }
    }

    internal sealed class LocalApiController : IDisposable {
        struct DeviceEventState {
            public bool Online;
            public bool Charging;
            public int? Percent;
            public string Name;
            public string Kind;
        }

        readonly TrayContext owner;
        readonly string sessionFilePath;
        readonly Dictionary<string, DeviceEventState> prevDeviceStates = new Dictionary<string, DeviceEventState>(StringComparer.Ordinal);
        bool hasDeviceStateBaseline;
        LocalApiServer server;
        int startedPort;
        string lastError;
        volatile bool disposed;

        // UI-thread anchor for audio actions that arrive on socket threads.
        readonly Control uiThread = new Control();
        readonly object snapshotDevicesGate = new object();
        readonly HashSet<string> activeSnapshotDeviceIds = new HashSet<string>(StringComparer.Ordinal);
        const int UiWaitMs = 1500;
        const int MuteReadWaitMs = 1500;
        internal static Func<string, bool?> EndpointMuteReaderOverride;
        internal static int MuteReadWaitMsOverride;
        int endpointMuteReadInFlight;
        int muteFollowUpWanted;
        // Everything below is touched on the UI thread only.
        AudioReading seenAudio;
        bool? outputMuted;
        string outputMutedEndpoint;
        long muteReadGeneration;
        bool? requestedOutputMute;
        // Each accepted action gets its own number. The published revision is the number of the last action whose outcome is known,
        // so an older read that finishes late cannot be mistaken for a receipt.
        sealed class AudioOperation {
            internal long Sequence;
            internal string Action;
            internal int? Volume;
            internal bool? Mute;
            internal string Output;
            internal DateTime RequestedUtc;
        }
        const int AudioReceiptTimeoutMs = 2500;
        AudioOperation pendingOperation;
        long audioOperationSequence;
        long audioRevision;
        readonly System.Windows.Forms.Timer audioReceiptTimer = new System.Windows.Forms.Timer { Interval = AudioReceiptTimeoutMs };

        internal LocalApiController(TrayContext owner, string dataDirectory = null) {
            this.owner = owner;
            uiThread.CreateControl();
            GC.KeepAlive(uiThread.Handle);
            sessionFilePath = Path.Combine(dataDirectory ?? DeviceSettings.DataDirectory, "api-session.json");
            audioReceiptTimer.Tick += delegate {
                CompleteAudioOperation();
                NotifyDataChanged();
            };
        }

        internal bool IsRunning { get { return !disposed && server != null && server.IsRunning; } }
        internal int ListeningPort { get { return IsRunning ? server.Port : 0; } }
        internal string SessionFilePath { get { return sessionFilePath; } }
        internal string LastError { get { return lastError; } }

        internal void ApplySettings() {
            if (disposed) return;
            var current = DeviceSettings.Current;
            var cfg = current != null ? current.LocalApi : null;
            if (cfg == null || !cfg.Enabled) {
                StopServer();
                return;
            }
            if (server != null && server.IsRunning && cfg.Port == startedPort) {
                try {
                    server.SetAudioControlEnabled(current.AllowCompanionAudioControl);
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("local_api", "audio_ctrl_toggle:" + ex.GetType().Name);
                    lastError = ex.Message;
                }
                NotifyDataChanged();
                return;
            }
            StopServer();
            LocalApiServer next = null;
            try {
                next = new LocalApiServer(sessionFilePath);
                next.DeviceImageProvider = ResolveDeviceImagePngBytes;
                next.DeviceImagePathProvider = ResolveDeviceImagePath;
                next.GuardedAudioActionHandler = ExecuteAudioAction;
                next.Start(cfg.Port, current.AllowCompanionAudioControl);
                TrackAudioReading();
                string snap, devs, visualPrefs;
                BuildSanitizedSnapshot(next, out snap, out devs, out visualPrefs, null);
                next.UpdateSnapshot(snap, devs, visualPrefs);
                server = next;
                next = null;
                startedPort = cfg.Port;
                lastError = null;
            } catch (Exception ex) {
                if (next != null) {
                    try { next.Dispose(); } catch (Exception disposeEx) { SafeDiagnostic.Transition("local_api", "apply_dispose:" + disposeEx.GetType().Name); }
                }
                lastError = ex.Message;
            }
        }

        internal void NotifyDataChanged() {
            if (disposed || server == null || !server.IsRunning) return;
            TrackAudioReading();
            string snap, devs, visualPrefs;
            var events = new List<string>();
            BuildSanitizedSnapshot(server, out snap, out devs, out visualPrefs, events);
            server.UpdateSnapshot(snap, devs, visualPrefs);
            for (int i = 0; i < events.Count; i++) {
                server.BroadcastMicroEvent(events[i]);
            }
        }

        // The main app reads mute only for capture endpoints, so each new audio reading is followed by one background mute read.
        void TrackAudioReading() {
            var audio = owner.Audio;
            if (ReferenceEquals(audio, seenAudio)) return;
            seenAudio = audio;
            if (ConfirmsPendingOperation(audio)) CompleteAudioOperation();
            string endpoint = audio == null ? null : audio.ConsoleOutputId;
            muteReadGeneration++;
            if (String.IsNullOrEmpty(endpoint) || !AudioControl.SameId(endpoint, outputMutedEndpoint)) {
                // The cached value belongs to the previous output; it is unknown until the new one has been read.
                outputMuted = null;
                requestedOutputMute = null;
                outputMutedEndpoint = String.IsNullOrEmpty(endpoint) ? null : endpoint;
            }
            QueueMuteRead();
        }

        void QueueMuteRead() {
            string endpoint = outputMutedEndpoint;
            long generation = muteReadGeneration;
            if (disposed || String.IsNullOrEmpty(endpoint)) return;
            ThreadPool.QueueUserWorkItem(delegate {
                bool throttled;
                DateTime startedUtc = DateTime.UtcNow;
                bool? muted = ReadEndpointMuteCore(endpoint, out throttled);
                if (throttled) {
                    // One follow-up is remembered however many readings arrive meanwhile; the probe in flight starts it when it ends.
                    Interlocked.Exchange(ref muteFollowUpWanted, 1);
                    if (Thread.VolatileRead(ref endpointMuteReadInFlight) == 0) StartMuteFollowUp();
                    return;
                }
                try {
                    uiThread.BeginInvoke((MethodInvoker)delegate {
                        if (disposed || generation != muteReadGeneration || !AudioControl.SameId(endpoint, outputMutedEndpoint)) return;
                        bool changed = outputMuted != muted;
                        outputMuted = muted;
                        if (muted.HasValue && requestedOutputMute == muted) requestedOutputMute = null;
                        var operation = pendingOperation;
                        if (operation != null && operation.Mute.HasValue && operation.Action == "mute_toggle"
                            && muted == operation.Mute && startedUtc >= operation.RequestedUtc) {
                            CompleteAudioOperation();
                            changed = true;
                        }
                        if (changed) NotifyDataChanged();
                    });
                } catch (InvalidOperationException ex) {
                    SafeDiagnostic.Transition("local_api", "mute_dispatch:" + ex.GetType().Name);
                }
            });
        }

        void StartMuteFollowUp() {
            if (Interlocked.Exchange(ref muteFollowUpWanted, 0) == 0 || disposed) return;
            try {
                uiThread.BeginInvoke((MethodInvoker)QueueMuteRead);
            } catch (InvalidOperationException ex) {
                SafeDiagnostic.Transition("local_api", "mute_followup:" + ex.GetType().Name);
            }
        }

        void BeginAudioOperation(string action, int? volume, bool? mute) {
            pendingOperation = new AudioOperation {
                Sequence = ++audioOperationSequence, Action = action, Volume = volume, Mute = mute, RequestedUtc = DateTime.UtcNow
            };
            audioReceiptTimer.Stop();
            audioReceiptTimer.Start();
        }

        // A reading counts only if it began after the request, and then only if it shows the requested value or reports a failure.
        // Output mute is not part of the reading, so its receipt comes from the mute probe instead.
        bool ConfirmsPendingOperation(AudioReading audio) {
            var operation = pendingOperation;
            if (operation == null || audio == null || audio.TimestampUtc < operation.RequestedUtc) return false;
            if (!audio.OperationSucceeded || audio.OutcomeUnknown) return true;
            if (operation.Output != null) return audio.ActiveOutput == operation.Output;
            if (operation.Volume.HasValue) return audio.OutputVolumePercent == operation.Volume;
            return operation.Action == "mic_mute_toggle" && operation.Mute.HasValue && audio.MicrophoneMuted == operation.Mute;
        }

        void CompleteAudioOperation() {
            audioReceiptTimer.Stop();
            var operation = pendingOperation;
            if (operation == null) return;
            pendingOperation = null;
            audioRevision = operation.Sequence;
            requestedOutputMute = null;
        }

        bool? ReadEndpointMute(string endpoint) {
            bool throttled;
            return ReadEndpointMuteCore(endpoint, out throttled);
        }

        bool? ReadEndpointMuteCore(string endpoint, out bool throttled) {
            // Single-flight guard: refuse piling up background audio probes while a prior read is still in flight.
            throttled = Interlocked.CompareExchange(ref endpointMuteReadInFlight, 1, 0) != 0;
            if (throttled) {
                SafeDiagnostic.Transition("local_api", "mute_read_throttled");
                return null;
            }
            var reader = EndpointMuteReaderOverride ?? AudioControl.TryReadEndpointMute;
            int waitMs = MuteReadWaitMsOverride > 0 ? MuteReadWaitMsOverride : MuteReadWaitMs;
            Task<bool?> task;
            try {
                task = Task.Factory.StartNew(delegate {
                    try {
                        return reader(endpoint);
                    } finally {
                        Interlocked.Exchange(ref endpointMuteReadInFlight, 0);
                        StartMuteFollowUp();
                    }
                });
            } catch (Exception ex) {
                Interlocked.Exchange(ref endpointMuteReadInFlight, 0);
                SafeDiagnostic.Transition("local_api", "mute_start:" + ex.GetType().Name);
                return null;
            }
            try {
                return task.Wait(waitMs) ? task.Result : null;
            } catch (AggregateException ex) {
                SafeDiagnostic.Transition("local_api", "mute_read:" + ex.GetBaseException().GetType().Name);
                return null;
            }
        }

        // Runs work on the UI thread; a timed-out request is cancelled rather than executed late.
        // Uses a ref-counted ManualResetEvent instead of IAsyncResult.AsyncWaitHandle so every OS WaitHandle is closed deterministically.
        bool TryRunOnUi(Func<bool> work) {
            if (disposed) return false;
            int claimed = 0;
            bool result = false;
            int refs = 2;
            var done = new ManualResetEvent(false);
            Action releaseDone = delegate {
                if (Interlocked.Decrement(ref refs) == 0) done.Close();
            };
            try {
                uiThread.BeginInvoke((MethodInvoker)delegate {
                    try {
                        if (Interlocked.CompareExchange(ref claimed, 1, 0) == 0 && !disposed) result = work();
                    } finally {
                        try { done.Set(); } catch (ObjectDisposedException) { SafeDiagnostic.Transition("local_api", "ui_done_disposed"); }
                        releaseDone();
                    }
                });
            } catch (InvalidOperationException ex) {
                SafeDiagnostic.Transition("local_api", "audio_dispatch:" + ex.GetType().Name);
                done.Close();
                return false;
            }
            try {
                if (!done.WaitOne(UiWaitMs) && Interlocked.CompareExchange(ref claimed, 2, 0) == 0) return false;
                return done.WaitOne(UiWaitMs) && result;
            } finally {
                releaseDone();
            }
        }

        // Called on a socket thread. Every change goes through the tray's existing audio queue and its verified broker.
        // Permission is checked again inside each UI callback: revoking it also happens on the UI thread, so nothing can slip in between.
        bool ExecuteAudioAction(string action, int? volume, Func<bool> stillPermitted) {
            string endpoint = null;
            if (!TryRunOnUi(delegate {
                if (!stillPermitted()) return false;
                var audio = owner.Audio;
                if (audio == null || !owner.AudioControlsAvailable) return false;
                if (SwitchPending) return false;
                if (action == "output_toggle") {
                    // Use the tray queue and broker (AudioControl.SwitchOutput with expected endpoint).
                    string next = audio.ActiveOutput == "headset" ? "speaker" :
                        audio.ActiveOutput == "speaker" || (audio.HeadsetAvailable && !String.IsNullOrEmpty(audio.HeadsetId)) ? "headset" : "speaker";
                    if (!owner.ToggleAudioOutput()) return false;
                    BeginAudioOperation(action, null, null);
                    pendingOperation.Output = next;
                    NotifyDataChanged();
                    return true;
                }
                if (action == "mute_toggle") {
                    endpoint = audio.ConsoleOutputId;
                    return !String.IsNullOrEmpty(endpoint);
                }
                if (action == "mic_mute_toggle") {
                    if (!audio.MicrophoneAvailable || String.IsNullOrEmpty(audio.MicrophoneId) || !audio.MicrophoneMuted.HasValue) return false;
                    BeginAudioOperation(action, null, !audio.MicrophoneMuted.Value);
                    owner.ToggleMicrophoneMute();
                    return true;
                }
                if (!volume.HasValue || String.IsNullOrEmpty(audio.VolumeEndpointId)) return false;
                BeginAudioOperation(action, volume, null);
                owner.SelectOutputVolume(audio.VolumeEndpointId, volume.Value);
                return true;
            })) return false;
            if (action != "mute_toggle") return true;

            bool? current = ReadEndpointMute(endpoint);
            return current.HasValue && TryRunOnUi(delegate {
                if (!stillPermitted()) return false;
                var audio = owner.Audio;
                if (audio == null || !owner.AudioControlsAvailable || !AudioControl.SameId(audio.ConsoleOutputId, endpoint)) return false;
                bool next = !(requestedOutputMute ?? current.Value);
                requestedOutputMute = next;
                BeginAudioOperation(action, null, next);
                owner.ToggleAudioEndpointMute(endpoint, next);
                return true;
            });
        }

        bool SwitchPending {
            get { return (pendingOperation != null && pendingOperation.Output != null)
                || !String.IsNullOrEmpty(owner.GetFeedback().PendingOutput); }
        }

        static int SafeTopInsetPx() {
            // The companion can be on another display. This is a host hint for the primary desktop.
            var screen = Screen.PrimaryScreen;
            return screen == null ? 0 : Math.Max(0, screen.WorkingArea.Top - screen.Bounds.Top);
        }

        string BuildAudioJson() {
            var audio = owner.Audio;
            bool ready = audio != null && owner.AudioControlsAvailable;
            string active = audio != null && (audio.ActiveOutput == "speaker" || audio.ActiveOutput == "headset")
                ? audio.ActiveOutput : "other";
            Func<bool?, string> flag = delegate(bool? value) { return !value.HasValue ? "null" : value.Value ? "true" : "false"; };
            return "{\"available\":" + (ready && !String.IsNullOrEmpty(audio.ConsoleOutputId) ? "true" : "false")
                + ",\"activeOutput\":\"" + active + "\""
                + ",\"speakerAvailable\":" + flag(ready && audio.SpeakerAvailable && !String.IsNullOrEmpty(audio.SpeakerId))
                + ",\"headsetAvailable\":" + flag(ready && audio.HeadsetAvailable && !String.IsNullOrEmpty(audio.HeadsetId))
                + ",\"switchPending\":" + flag(SwitchPending)
                + ",\"outputMuted\":" + flag(audio != null && AudioControl.SameId(audio.ConsoleOutputId, outputMutedEndpoint) ? outputMuted : null)
                + ",\"volumePercent\":" + (audio != null && audio.OutputVolumePercent.HasValue ? audio.OutputVolumePercent.Value.ToString(CultureInfo.InvariantCulture) : "null")
                + ",\"micAvailable\":" + (ready && audio.MicrophoneAvailable && audio.MicrophoneMuted.HasValue ? "true" : "false")
                + ",\"micMuted\":" + flag(audio == null ? null : audio.MicrophoneMuted)
                + ",\"revision\":" + audioRevision.ToString(CultureInfo.InvariantCulture) + "}";
        }

        internal static bool HasSupportedImageMagic(byte[] header, int length) {
            if (header == null || length < 12) return false;
            // PNG: 89 50 4E 47 0D 0A 1A 0A
            if (header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
                && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A) return true;
            // JPEG: FF D8 FF
            if (header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF) return true;
            // WEBP: RIFF....WEBP
            if (header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F'
                && header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P') return true;
            return false;
        }

        internal static bool IsSafeLocalImageFile(string path) {
            if (String.IsNullOrWhiteSpace(path) || path.Length > 1024) return false;
            string trimmed = path.Trim();
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal)) return false;
            bool drive = trimmed.Length > 3 && trimmed[1] == ':' && trimmed[2] == '\\'
                && ((trimmed[0] >= 'A' && trimmed[0] <= 'Z') || (trimmed[0] >= 'a' && trimmed[0] <= 'z'));
            if (!drive || trimmed.IndexOf(':', 2) >= 0) return false;
            string full;
            try {
                full = Path.GetFullPath(trimmed);
                if (full.StartsWith(@"\\", StringComparison.Ordinal)) return false;
                DriveType driveType = new DriveInfo(full.Substring(0, 1)).DriveType;
                if (driveType == DriveType.Network || driveType == DriveType.NoRootDirectory || driveType == DriveType.Unknown) return false;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("local_api", "img_path_check:" + ex.GetType().Name);
                return false;
            }
            if (!File.Exists(full) || SkinPluginLauncher.HasReparsePointInPath(full)) return false;
            try {
                using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                    if (fs.Length < 12 || fs.Length > 8L * 1024L * 1024L) return false;
                    byte[] header = new byte[12];
                    int read = 0;
                    while (read < header.Length) {
                        int n = fs.Read(header, read, header.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    return HasSupportedImageMagic(header, read);
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("local_api", "img_magic_err:" + ex.GetType().Name);
                return false;
            }
        }

        // Changes whenever the user's card image for this device changes. It carries no path, and stays 0 while photos are not shared.
        static int ResolveImageRevision(AudioBindings pref, string deviceId) {
            if (pref == null || !pref.SkinPluginShowDevicePhotos || String.IsNullOrEmpty(deviceId)) return 0;
            string path = CustomDeviceCardImageStore.ResolveCardImagePath(pref, deviceId);
            if (String.IsNullOrEmpty(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return 0;
            try {
                var file = new FileInfo(path);
                if (!file.Exists) return 0;
                uint h = 2166136261u;
                string seed = path.ToUpperInvariant() + "|" + file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "|" + file.Length.ToString(CultureInfo.InvariantCulture);
                for (int i = 0; i < seed.Length; i++) {
                    h ^= seed[i];
                    h *= 16777619u;
                }
                int revision = (int)(h & 0x7FFFFFFF);
                return revision == 0 ? 1 : revision;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("local_api", "img_revision:" + ex.GetType().Name);
                return 0;
            }
        }

        string ResolveDeviceImagePath(string deviceId) {
            if (String.IsNullOrWhiteSpace(deviceId)) return null;
            lock (snapshotDevicesGate) {
                if (!activeSnapshotDeviceIds.Contains(deviceId)) return null;
            }
            var pref = DeviceSettings.Current;
            if (pref == null || !pref.SkinPluginShowDevicePhotos) return null;
            string path = CustomDeviceCardImageStore.ResolveCardImagePath(pref, deviceId);
            if (!IsSafeLocalImageFile(path)) return null;
            return Path.GetFullPath(path);
        }

        byte[] ResolveDeviceImagePngBytes(string deviceId) {
            string path = ResolveDeviceImagePath(deviceId);
            if (path == null) return null;
            try {
                var fi = new FileInfo(path);
                if (fi.Length <= 0 || fi.Length > 8L * 1024L * 1024L) return null;
                byte[] rawBytes = File.ReadAllBytes(path);
                if (rawBytes == null || rawBytes.Length == 0 || rawBytes.Length > 8 * 1024 * 1024) return null;
                using (var srcMs = new MemoryStream(rawBytes, false))
                using (var raw = System.Drawing.Image.FromStream(srcMs, false, true)) {
                    const int maxSide = 128;
                    int sw = raw.Width, sh = raw.Height;
                    if (sw <= 0 || sh <= 0) return null;
                    double scale = Math.Min(1.0, Math.Min((double)maxSide / sw, (double)maxSide / sh));
                    int dw = Math.Max(1, (int)Math.Round(sw * scale));
                    int dh = Math.Max(1, (int)Math.Round(sh * scale));
                    using (var thumb = new System.Drawing.Bitmap(dw, dh, System.Drawing.Imaging.PixelFormat.Format32bppArgb)) {
                        using (var g = System.Drawing.Graphics.FromImage(thumb)) {
                            g.Clear(System.Drawing.Color.Transparent);
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                            g.DrawImage(raw, new System.Drawing.Rectangle(0, 0, dw, dh));
                        }
                        using (var ms = new MemoryStream()) {
                            thumb.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                            byte[] bytes = ms.ToArray();
                            return bytes.Length <= 262144 ? bytes : null;
                        }
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("local_api", "img_scale_err:" + ex.GetType().Name);
                return null;
            }
        }

        internal void NotifyFirstAdapted(string deviceId, string name, string kind, int? percent) {
            if (disposed || server == null || !server.IsRunning || String.IsNullOrEmpty(deviceId)) return;
            server.BroadcastMicroEvent(FormatMicroEventJson("first_adapted", deviceId, name, kind, percent, false));
        }

        internal static string FormatMicroEventJson(string eventType, string deviceId, string name, string kind, int? percent, bool charging) {
            return "{"
                + "\"schema\":1,"
                + "\"type\":\"" + LocalApiServer.EscapeJson(eventType ?? "") + "\","
                + "\"deviceId\":\"" + LocalApiServer.EscapeJson(deviceId ?? "") + "\","
                + "\"name\":\"" + LocalApiServer.EscapeJson(name ?? "") + "\","
                + "\"kind\":\"" + LocalApiServer.EscapeJson(kind ?? "device") + "\","
                + "\"percent\":" + (percent.HasValue ? percent.Value.ToString(CultureInfo.InvariantCulture) : "null") + ","
                + "\"charging\":" + (charging ? "true" : "false") + ","
                + "\"timestampUtc\":\"" + DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) + "\""
                + "}";
        }

        void StopServer() {
            var s = server;
            server = null;
            startedPort = 0;
            prevDeviceStates.Clear();
            hasDeviceStateBaseline = false;
            lock (snapshotDevicesGate) activeSnapshotDeviceIds.Clear();
            if (s != null) s.Dispose();
        }

        static string FormatConfirmedUtc(DateTime value) {
            if (value == DateTime.MinValue) return "null";
            DateTime utc;
            if (value.Kind == DateTimeKind.Utc) utc = value;
            else if (value > DateTime.MinValue.AddDays(1) && value < DateTime.MaxValue.AddDays(-1)) utc = value.ToUniversalTime();
            else utc = DateTime.SpecifyKind(value, DateTimeKind.Utc);
            return "\"" + utc.ToString("o", CultureInfo.InvariantCulture) + "\"";
        }

        internal static string FormatSupporterMemberNo(SupporterBadgeInfo badge) {
            if (badge == null) return "";
            string tokenId = badge.TokenId ?? "";
            var digits = new StringBuilder(8);
            for (int i = 0; i < tokenId.Length; i++) {
                if (Char.IsDigit(tokenId[i])) digits.Append(tokenId[i]);
            }
            if (digits.Length > 0) {
                string num = digits.ToString();
                if (num.Length > 4) num = num.Substring(num.Length - 4);
                int parsed;
                if (Int32.TryParse(num, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) && parsed > 0) {
                    return "NO." + parsed.ToString("000", CultureInfo.InvariantCulture);
                }
            }
            string seed = !String.IsNullOrEmpty(tokenId) ? tokenId : (badge.Nickname ?? "MF");
            uint h = 2166136261u;
            for (int i = 0; i < seed.Length; i++) {
                h ^= seed[i];
                h *= 16777619u;
            }
            int code = (int)(h % 999u) + 1;
            return "NO." + code.ToString("000", CultureInfo.InvariantCulture);
        }

        internal static string ResolveSupporterTier(SupporterBadgeInfo badge) {
            if (badge == null) return "free";
            if (badge.IsFounder) return "founder";
            if (String.Equals(badge.TierCode, "coffee", StringComparison.OrdinalIgnoreCase)) return "coffee";
            return "supporter";
        }

        internal static string BuildSupporterSessionJson(LocalApiServer activeServer, AudioBindings pref, out string stateKey) {
            string tier = "free";
            int tierRank = 0;
            int remainingSeconds = 0;
            string badgeText = "";
            string memberNo = "";
            string style = "";
            long expiresAtUnix = 0;
            string expiresAtUtc = "";
            int pid = Process.GetCurrentProcess().Id;
            DateTime nowUtc = DateTime.UtcNow;

            var badge = SupporterBadgeVerifier.ResolveActive(pref);
            string permanentTier = ResolveSupporterTier(badge);
            int permanentRank = LocalApiServer.TierRank(permanentTier);
            // An active trial temporarily replaces any tier below founder, so paid users can preview higher tiers too.
            // The session is signed as "trial" and expires with it; the permanent badge is never elevated.
            int trialRemaining = permanentRank < SupporterEntitlements.RankFounder && SupporterTrialManager.IsTrialActive
                ? SupporterTrialManager.RemainingSeconds
                : 0;
            if (badge != null) memberNo = FormatSupporterMemberNo(badge);
            if (trialRemaining > 0) {
                tier = "trial";
                remainingSeconds = trialRemaining;
                badgeText = SupporterTrialManager.FormatTrialBadgeText(trialRemaining);
                style = SupporterTrialManager.ActiveTrialStyle ?? "gold";
                DateTime exp = nowUtc.AddSeconds(trialRemaining);
                expiresAtUnix = (long)(exp - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                expiresAtUtc = exp.ToString("o", CultureInfo.InvariantCulture);
            } else if (badge != null) {
                tier = permanentTier;
                tierRank = permanentRank;
                style = badge.BadgeStyle ?? "gold";
                DateTime exp = nowUtc.AddHours(12);
                expiresAtUnix = (long)(exp - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                expiresAtUtc = exp.ToString("o", CultureInfo.InvariantCulture);
            }

            string ticket = (activeServer != null && tier != "free")
                ? activeServer.IssueMemorySupporterTicket(tier, expiresAtUnix, pid)
                : "";
            long renewalBucket = nowUtc.Ticks / TimeSpan.TicksPerHour;
            stateKey = tier + ":" + tierRank.ToString(CultureInfo.InvariantCulture) + ":" + memberNo + ":" + style + ":" + renewalBucket.ToString(CultureInfo.InvariantCulture) + ":" + (tier == "trial" ? (remainingSeconds / 5).ToString(CultureInfo.InvariantCulture) : "0") + ":" + (ticket.Length > 0 ? "1" : "0");

            return "{"
                + "\"tier\":\"" + LocalApiServer.EscapeJson(tier) + "\","
                + "\"tierRank\":" + tierRank.ToString(CultureInfo.InvariantCulture) + ","
                + "\"ticket\":\"" + LocalApiServer.EscapeJson(ticket) + "\","
                + "\"remainingSeconds\":" + remainingSeconds.ToString(CultureInfo.InvariantCulture) + ","
                + "\"expiresAtUnix\":" + expiresAtUnix.ToString(CultureInfo.InvariantCulture) + ","
                + "\"expiresAtUtc\":\"" + LocalApiServer.EscapeJson(expiresAtUtc) + "\","
                + "\"badgeText\":\"" + LocalApiServer.EscapeJson(badgeText) + "\","
                + "\"memberNo\":\"" + LocalApiServer.EscapeJson(memberNo) + "\","
                + "\"style\":\"" + LocalApiServer.EscapeJson(style) + "\","
                + "\"pid\":" + pid.ToString(CultureInfo.InvariantCulture)
                + "}";
        }

        void BuildSanitizedSnapshot(LocalApiServer activeServer, out string snapshotJson, out string devicesJson, out string visualPrefsJson, List<string> pendingEvents) {
            var pref = DeviceSettings.Current ?? new AudioBindings();
            var layout = WirelessLayout.Build(owner, 0, 100000, false);
            var devSb = new StringBuilder("[");
            var currentStates = new Dictionary<string, DeviceEventState>(StringComparer.Ordinal);
            var snapshotIds = new HashSet<string>(StringComparer.Ordinal);
            int count = 0;
            foreach (var card in layout.All) {
                if (card == null || card.Id == "empty" || card.ShowcaseAudio || AudioBindings.IsShowcaseDeviceKey(card.Id)) continue;
                if (!String.IsNullOrEmpty(card.Id)) snapshotIds.Add(card.Id);
                if (count > 0) devSb.Append(',');
                count++;
                var bv = card.Battery;
                bool hasBattery = !card.AudioOnly;
                bool low = hasBattery && ThemePalette.IsLow(bv, pref.EffectiveWarningThreshold(card.Id));
                string transport = card.AudioOnly ? "audio" : card.NativeMouse || card.NativeHeadset ? "2.4 GHz" : (card.Device != null && !String.IsNullOrEmpty(card.Device.Transport) ? card.Device.Transport : "wireless");
                string connState = card.AudioOnly ? "connected" : card.Device != null && !String.IsNullOrEmpty(card.Device.ConnectionState) ? card.Device.ConnectionState : (bv != null && bv.Fresh ? "connected" : "unknown");
                bool online = card.AudioOnly ? true : card.Device != null ? card.Device.Online : (bv != null && bv.Fresh);
                bool charging = hasBattery && bv != null && (bv.Charging || bv.ExternalChargeSpike);
                int? pct = hasBattery && bv != null && bv.Percent.HasValue ? bv.Percent : (int?)null;

                if (hasBattery && !String.IsNullOrEmpty(card.Id)) {
                    var state = new DeviceEventState {
                        Online = online,
                        Charging = charging,
                        Percent = pct,
                        Name = card.Name ?? "",
                        Kind = card.Kind ?? "device"
                    };
                    currentStates[card.Id] = state;

                    if (pendingEvents != null && hasDeviceStateBaseline) {
                        DeviceEventState prev;
                        bool hadPrev = prevDeviceStates.TryGetValue(card.Id, out prev);
                        if ((!hadPrev && online) || (hadPrev && !prev.Online && online)) {
                            pendingEvents.Add(FormatMicroEventJson("device_connected", card.Id, state.Name, state.Kind, pct, charging));
                        } else if (hadPrev && prev.Online && !online) {
                            pendingEvents.Add(FormatMicroEventJson("device_disconnected", card.Id, state.Name, state.Kind, pct, false));
                        }
                        if (online && charging && (!hadPrev || !prev.Charging)) {
                            pendingEvents.Add(FormatMicroEventJson("charging_started", card.Id, state.Name, state.Kind, pct, true));
                        }
                        if (online && !(bv != null && bv.ExternalChargeSpike) && pct.HasValue && pct.Value >= 100 && (!hadPrev || !prev.Percent.HasValue || prev.Percent.Value < 100)) {
                            pendingEvents.Add(FormatMicroEventJson("battery_full", card.Id, state.Name, state.Kind, pct, charging));
                        }
                    }
                }

                devSb.Append("{");
                devSb.Append("\"id\":\"").Append(LocalApiServer.EscapeJson(card.Id)).Append("\",");
                devSb.Append("\"name\":\"").Append(LocalApiServer.EscapeJson(card.Name)).Append("\",");
                devSb.Append("\"kind\":\"").Append(LocalApiServer.EscapeJson(card.Kind ?? "device")).Append("\",");
                devSb.Append("\"transport\":\"").Append(LocalApiServer.EscapeJson(transport)).Append("\",");
                devSb.Append("\"capability\":\"").Append(hasBattery ? "battery" : "none").Append("\",");
                devSb.Append("\"percent\":").Append(pct.HasValue ? pct.Value.ToString(CultureInfo.InvariantCulture) : "null").Append(",");
                devSb.Append("\"fresh\":").Append(hasBattery && bv != null && bv.Fresh ? "true" : "false").Append(",");
                devSb.Append("\"charging\":").Append(charging ? "true" : "false").Append(",");
                devSb.Append("\"approximate\":").Append(hasBattery && bv != null && bv.Approximate ? "true" : "false").Append(",");
                devSb.Append("\"low\":").Append(low ? "true" : "false").Append(",");
                devSb.Append("\"online\":").Append(online ? "true" : "false").Append(",");
                devSb.Append("\"connectionState\":\"").Append(LocalApiServer.EscapeJson(connState)).Append("\",");
                devSb.Append("\"confirmedAtUtc\":").Append(hasBattery && bv != null ? FormatConfirmedUtc(bv.ConfirmedAt) : "null").Append(",");
                devSb.Append("\"imageRevision\":").Append(ResolveImageRevision(pref, card.Id).ToString(CultureInfo.InvariantCulture));
                // Contract B: expose read-only buds triple battery for TWS earbuds.
                var buds = card.Buds ?? (card.Device != null ? card.Device.Buds : null);
                if (buds != null && buds.HasAnyReading) {
                    devSb.Append(",\"buds\":{");
                    devSb.Append("\"left\":").Append(buds.Left.HasValue ? buds.Left.Value.ToString(CultureInfo.InvariantCulture) : "null").Append(",");
                    devSb.Append("\"right\":").Append(buds.Right.HasValue ? buds.Right.Value.ToString(CultureInfo.InvariantCulture) : "null").Append(",");
                    devSb.Append("\"case\":").Append(buds.Case.HasValue ? buds.Case.Value.ToString(CultureInfo.InvariantCulture) : "null").Append(",");
                    devSb.Append("\"leftCharging\":").Append(buds.LeftCharging ? "true" : "false").Append(",");
                    devSb.Append("\"rightCharging\":").Append(buds.RightCharging ? "true" : "false").Append(",");
                    devSb.Append("\"caseCharging\":").Append(buds.CaseCharging ? "true" : "false").Append(",");
                    devSb.Append("\"leftInCase\":").Append(buds.LeftInCase ? "true" : "false").Append(",");
                    devSb.Append("\"rightInCase\":").Append(buds.RightInCase ? "true" : "false");
                    devSb.Append("}");
                }
                // Contract A/B: expose strictly read-only dpi.current (NEVER expose targetToken or write methods).
                // It is left out while the reading is stale or failed, using the same rules as the main app's own DPI controls.
                if (pref.DpiControlEnabled) {
                    int? curDpi = null;
                    if (card.NativeMouse && owner.NativeDpiVerified && card.Dpi != null && card.Dpi.Stages != null && card.Dpi.ActiveStage >= 0 && card.Dpi.ActiveStage < card.Dpi.Stages.Count) {
                        curDpi = card.Dpi.Stages[card.Dpi.ActiveStage].XDpi;
                    } else if (!card.NativeMouse && WirelessLayout.DpiFresh(card.Device)) {
                        curDpi = card.Device.Dpi.Current.Value;
                    }
                    if (curDpi.HasValue && WirelessDpi.ValidValue(curDpi.Value)) {
                        devSb.Append(",\"dpi\":{\"current\":").Append(curDpi.Value.ToString(CultureInfo.InvariantCulture)).Append("}");
                    }
                }
                devSb.Append("}");
            }
            devSb.Append("]");

            if (pendingEvents != null && hasDeviceStateBaseline) {
                foreach (var kv in prevDeviceStates) {
                    if (kv.Value.Online && !currentStates.ContainsKey(kv.Key)) {
                        pendingEvents.Add(FormatMicroEventJson("device_disconnected", kv.Key, kv.Value.Name, kv.Value.Kind, kv.Value.Percent, false));
                    }
                }
            }
            prevDeviceStates.Clear();
            foreach (var kv in currentStates) prevDeviceStates[kv.Key] = kv.Value;
            hasDeviceStateBaseline = true;
            lock (snapshotDevicesGate) {
                activeSnapshotDeviceIds.Clear();
                foreach (string sid in snapshotIds) activeSnapshotDeviceIds.Add(sid);
            }

            string style = MicroAnimationEngine.NormalizeStyle(pref.TaskbarOverlayStyle);
            string semanticMode = MicroAnimationEngine.NormalizeSemanticMode(pref.BatterySemanticColorMode);
            string tbSurface = BackdropColorSampler.NormalizeSurfaceMode(pref.TaskbarOverlay != null ? pref.TaskbarOverlay.SurfaceMode : null);
            string dwSurface = BackdropColorSampler.NormalizeSurfaceMode(pref.DesktopWidget != null ? pref.DesktopWidget.SurfaceMode : null);
            bool hideOffline = pref.TaskbarOverlay == null || pref.TaskbarOverlay.HideOfflineDevices;
            string tbScale = TaskbarOverlaySettings.NormalizeScaleMode(pref.TaskbarOverlay != null ? pref.TaskbarOverlay.ScaleMode : null);
            string supporterKey;
            string supporterSessionJson = BuildSupporterSessionJson(activeServer, pref, out supporterKey);
            visualPrefsJson = "{"
                + "\"language\":\"" + (Localization.CurrentLanguage == "en-US" ? "en-US" : "zh-CN") + "\","
                + "\"style\":\"" + LocalApiServer.EscapeJson(style) + "\","
                + "\"semanticColorMode\":\"" + LocalApiServer.EscapeJson(semanticMode) + "\","
                + "\"enableMicroAnimations\":" + (VisualTactilePolicy.AreMicroAnimationsEnabled(pref) ? "true" : "false") + ","
                + "\"taskbarSurfaceMode\":\"" + LocalApiServer.EscapeJson(tbSurface) + "\","
                + "\"widgetSurfaceMode\":\"" + LocalApiServer.EscapeJson(dwSurface) + "\","
                + "\"hideOfflineDevices\":" + (hideOffline ? "true" : "false") + ","
                + "\"taskbarScaleMode\":\"" + LocalApiServer.EscapeJson(tbScale) + "\","
                + "\"showDevicePhotos\":" + (pref.SkinPluginShowDevicePhotos ? "true" : "false") + ","
                // resolvedTheme is what this process draws with right now, so plugins never have to work out "auto" themselves.
                + "\"themeMode\":\"" + (pref.Theme == "dark" || pref.Theme == "light" ? pref.Theme : "auto") + "\","
                + "\"resolvedTheme\":\"" + (Style.Dark ? "dark" : "light") + "\","
                + "\"themeStyle\":\"" + LocalApiServer.EscapeJson(ThemePalette.Normalize(pref.ThemeStyle)) + "\","
                + "\"highContrast\":" + (VisualDesign.HighContrast ? "true" : "false") + ","
                + "\"reducedMotion\":" + (PopupPages.Reduced ? "true" : "false")
                + "}";
            string audioAuthJson = "\"audioControlAuthorized\":" + (activeServer != null && activeServer.AudioControlEnabled ? "true" : "false")
                + ",\"audioAuthEpoch\":" + (activeServer != null ? activeServer.AudioPermissionEpoch : 0L).ToString(CultureInfo.InvariantCulture);

            string audioJson = BuildAudioJson();
            string contract = "\"contractVersion\":6,\"capabilities\":[\"output_toggle\",\"mute_toggle\",\"mic_mute_toggle\",\"set_volume\"],"
                + "\"safeTopInsetPx\":" + SafeTopInsetPx().ToString(CultureInfo.InvariantCulture);
            devicesJson = devSb.ToString();
            snapshotJson = "{"
                + "\"schema\":1," + contract + ","
                + "\"generatedAtUtc\":\"" + DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) + "\","
                + "\"appVersion\":\"" + LocalApiServer.EscapeJson(AppRuntime.Version) + "\","
                + "\"deviceCount\":" + count.ToString(CultureInfo.InvariantCulture) + ","
                + "\"visualPreferences\":" + visualPrefsJson + ","
                + "\"supporterSession\":" + supporterSessionJson + ","
                + audioAuthJson + ","
                + "\"audio\":" + audioJson + ","
                + "\"devices\":" + devicesJson
                + "}";
            visualPrefsJson = visualPrefsJson + "|" + supporterKey + "|" + audioAuthJson + "|" + audioJson + "|" + contract;
        }

        public void Dispose() {
            if (disposed) return;
            disposed = true;
            audioReceiptTimer.Dispose();
            StopServer();
            uiThread.Dispose();
        }
    }
}

namespace AtkBattery {
    public static partial class AudioControl {
        // Read-only mute probe for the default output, which AudioReading does not report. Null when unknown.
        internal static bool? TryReadEndpointMute(string endpointId) {
            bool? result = null;
            OnAudioThread(delegate {
                using (var session = new AudioSession()) {
                    IMMDevice device = null;
                    object native = null;
                    try {
                        Guid iid = VolumeInterfaceId;
                        bool muted;
                        if (session.Enumerator.GetDevice(endpointId, out device) >= 0 && device != null
                            && device.Activate(ref iid, 23, IntPtr.Zero, out native) >= 0 && native != null
                            && ((IAudioEndpointVolume)native).GetMute(out muted) >= 0) result = muted;
                    } finally {
                        ReleaseCom(native);
                        ReleaseCom(device);
                    }
                }
                return null;
            });
            return result;
        }
    }
}
